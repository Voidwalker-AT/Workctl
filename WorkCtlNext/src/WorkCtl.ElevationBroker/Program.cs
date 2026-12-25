using System.IO.Pipes;
using System.Text.Json;
using WorkCtlNext.Core;
using WorkCtlNext.Ipc;
using WorkCtlNext.Providers;

namespace WorkCtl.ElevationBroker;

/// <summary>
/// Minimal, single-operation SC.4 scoped elevation broker (Sec 8, 9, 10, 11).
/// - Executes at most one explicitly authorized typed service operation per launch, then exits.
/// - Not a shell, not a terminal, not a persistent Windows service, never LocalSystem, no SeDebugPrivilege.
/// - Never accepts raw commands, scripts, or credentials via CLI arguments or environment variables.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--version", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine("WorkCtl.ElevationBroker 1.0.0-sc4 (single-operation scoped broker)");
            return 0;
        }

        if (args.Contains("--self-check", StringComparer.OrdinalIgnoreCase))
        {
            var tok = Win32ElevationAndServiceInterop.InspectCurrentTokenReadOnly();
            var trust = BrokerTrustValidator.AssessBrokerExecutable(Environment.ProcessPath);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                broker = "WorkCtl.ElevationBroker",
                protocolVersion = BrokerProtocolConstants.ProtocolVersion,
                elevated = tok.IsElevated,
                integrity = tok.IntegrityLevel,
                trustStatus = trust.StatusCode,
                realElevationAllowed = trust.IsTrustedForRealElevation,
                allowedCapabilities = BrokerProtocolConstants.AllowedCapabilities
            }));
            return 0;
        }

        // Parse strictly --pipe <name> (no command strings, no tokens on CLI!)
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

        // Enforce protected deployment before opening any live elevated execution channel.
        BrokerTrustAssessment deployment = BrokerTrustValidator.AssessBrokerExecutable(Environment.ProcessPath);
        if (!deployment.IsTrustedForRealElevation)
        {
            Console.Error.WriteLine($"{ServiceMutationOutcomeStatus.BrokerRealElevationBlocked}: {deployment.UntrustedLocationReason ?? "Protected deployment required."}");
            return 3;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(BrokerProtocolConstants.MaxRequestLifetimeSeconds));
        var callerTok = Win32ElevationAndServiceInterop.InspectCurrentTokenReadOnly();
        using NamedPipeServerStream pipe = BrokerIpcFraming.CreateSingleUseBrokerPipe(pipeName);
        await pipe.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);

        string? failReason = null;
        if (!OperatingSystem.IsWindows() || !IpcSecurity.TryVerifyConnectedClient(pipe, out var clientId, out failReason) || clientId is null)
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

        // Fail-closed confirmation provider by default until explicit interactive elevated-side confirmation UI is invoked.
        var engine = new ScopedElevationBrokerEngine(
            new Win32NativeServiceControlBackend(),
            new FailClosedDenyingConfirmationProvider(),
            expectedCallerSid: callerTok.UserSid ?? string.Empty,
            expectedCallerSessionId: callerTok.SessionId);

        BrokerResponse resp = await engine.ExecuteSingleOperationAsync(req, cts.Token).ConfigureAwait(false);
        byte[] respBytes = JsonSerializer.SerializeToUtf8Bytes(resp);
        await BrokerIpcFraming.WriteFramedMessageAsync(pipe, respBytes, cts.Token).ConfigureAwait(false);
        return resp.Status == ServiceMutationOutcomeStatus.VerifiedDesiredState ? 0 : 1;
    }
}