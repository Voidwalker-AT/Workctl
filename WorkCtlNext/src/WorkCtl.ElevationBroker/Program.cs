using System.IO.Pipes;
using System.Text.Json;
using WorkCtlNext.Core;
using WorkCtlNext.Ipc;
using WorkCtlNext.Providers;

namespace WorkCtl.ElevationBroker;

/// <summary>
/// Minimal, single-operation SC.4 / SC.4.1 scoped elevation broker.
/// - Executes at most one explicitly authorized typed service operation per launch, then exits.
/// - Enforces strict protected deployment trust, verified client identity binding, cross-launch nonce replay store,
///   and fail-closed elevated confirmation by default.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--version", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine("WorkCtl.ElevationBroker 1.0.0-sc4.1 (single-operation scoped broker)");
            return 0;
        }

        if (args.Contains("--self-check", StringComparer.OrdinalIgnoreCase))
        {
            var tok = Win32ElevationAndServiceInterop.InspectCurrentTokenReadOnly();
            var trust = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(Environment.ProcessPath);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                broker = "WorkCtl.ElevationBroker",
                protocolVersion = BrokerProtocolConstants.ProtocolVersion,
                elevated = tok.IsElevated,
                verifiedElevated = tok.VerifiedIsElevated,
                integrity = tok.IntegrityLevel,
                tokenVerificationStatus = tok.VerificationStatus,
                trustState = trust.TrustTier,
                trustStatus = trust.StatusCode,
                canonicalSha256 = trust.CanonicalExecutableSha256,
                realElevationAllowed = trust.IsTrustedForRealElevation,
                allowedCapabilities = BrokerProtocolConstants.AllowedCapabilities
            }));
            return 0;
        }

        string? pipeName = null;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--pipe", StringComparison.OrdinalIgnoreCase))
                pipeName = args[i + 1];
        }

        if (string.IsNullOrWhiteSpace(pipeName) || !pipeName.StartsWith("workctl_sc4_broker_", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("BROKER_INVALID_INVOCATION: Expected '--pipe workctl_sc4_broker_<id>' or '--self-check'.");
            return 2;
        }

        // SC41-01: Strict protected deployment assessment before opening any elevated IPC channel.
        BrokerTrustAssessment deployment = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(Environment.ProcessPath);
        if (!deployment.IsTrustedForRealElevation)
        {
            Console.Error.WriteLine($"{ServiceMutationOutcomeStatus.BrokerRealElevationBlocked}: {deployment.UntrustedLocationReason ?? "Protected deployment required."}");
            return 3;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(BrokerProtocolConstants.MaxRequestLifetimeSeconds));
        var callerTok = Win32ElevationAndServiceInterop.InspectCurrentTokenReadOnly();
        using NamedPipeServerStream pipe = BrokerIpcFraming.CreateSingleUseBrokerPipe(pipeName);
        await pipe.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);

        // SC41-02: Verify connected client PID, creation ticks, SID, session, and integrity level.
        string? failReason = null;
        if (!OperatingSystem.IsWindows() || !IpcSecurity.TryVerifyBrokerClient(pipe, out BrokerClientIdentity? clientId, out failReason) || clientId is null)
        {
            Console.Error.WriteLine($"IPC_CLIENT_VERIFICATION_FAILED: {failReason}");
            return 4;
        }

        var (frame, frameErr, frameMsg) = await BrokerIpcFraming.ReadFramedMessageAsync(pipe, cts.Token).ConfigureAwait(false);
        if (frame is null || frameErr is not null)
        {
            Console.Error.WriteLine($"IPC_FRAME_REJECTED: {frameErr}: {frameMsg}");
            return 5;
        }

        var (req, parseErr, parseMsg) = BrokerIpcFraming.TryParseStrictRequest(frame);
        if (req is null || parseErr is not null)
        {
            Console.Error.WriteLine($"IPC_PARSE_REJECTED: {parseErr}: {parseMsg}");
            return 6;
        }

        string noncePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkCtl", "broker_nonces.json");
        var nonceStore = new BrokerNonceStore(noncePath);
        var engine = new ScopedElevationBrokerEngine(
            new Win32NativeServiceControlBackend(),
            new FailClosedDenyingConfirmationProvider(),
            expectedCallerSid: callerTok.UserSid ?? string.Empty,
            expectedCallerSessionId: callerTok.SessionId,
            persistentNonceStore: nonceStore,
            liveCallerVerifier: static (pid, ticks) =>
            {
                bool ok = IpcSecurity.TryVerifyLiveProcessIdentity(pid, ticks, out string? err);
                return (ok, err);
            });

        BrokerResponse resp = await engine.ExecuteSingleOperationAsync(req, cts.Token, verifiedClient: clientId).ConfigureAwait(false);
        byte[] respBytes = JsonSerializer.SerializeToUtf8Bytes(resp);
        await BrokerIpcFraming.WriteFramedMessageAsync(pipe, respBytes, cts.Token).ConfigureAwait(false);
        return resp.Status == ServiceMutationOutcomeStatus.VerifiedDesiredState ? 0 : 1;
    }
}
