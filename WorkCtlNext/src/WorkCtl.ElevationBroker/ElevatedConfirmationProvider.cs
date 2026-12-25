using System.Runtime.InteropServices;
using System.Text;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;

namespace WorkCtl.ElevationBroker;

/// <summary>
/// Builds broker-authoritative confirmation text exclusively from verified live SCM metadata
/// and broker-validated request parameters (never trusting unverified client-supplied preview text).
/// </summary>
public static class AuthoritativeConfirmationPromptBuilder
{
    public static (string Caption, string Body) Build(
        BrokerRequest request,
        Win32ElevationAndServiceInterop.RawExtendedServiceRecord liveService,
        IReadOnlyList<string> consequences)
    {
        string modeLabel = request.QualificationMode ? "RESTRICTED QUALIFICATION" : "SCOPED ELEVATION";
        string caption = $"WorkCtl Elevation Broker — {modeLabel} Confirmation";

        var sb = new StringBuilder();
        sb.AppendLine("Authorize single native Windows service control operation?");
        sb.AppendLine();
        sb.AppendLine($"Operation:       {request.CapabilityId}");
        sb.AppendLine($"Service Name:    {liveService.CanonicalServiceName}");
        sb.AppendLine($"Display Name:    {liveService.DisplayName}");
        sb.AppendLine($"Current State:   {liveService.CurrentState}");
        sb.AppendLine($"Start Type:      {liveService.StartupType ?? "UNKNOWN"}");
        sb.AppendLine($"Service Type:    {liveService.ServiceType}");
        sb.AppendLine($"Binary Path:     {liveService.BinaryPath ?? "<unknown>"}");
        sb.AppendLine($"Service Account: {liveService.ServiceAccount ?? "<unknown>"}");
        sb.AppendLine($"Launch Protect:  {liveService.LaunchProtectionStatus ?? "NONE"}");
        sb.AppendLine($"Request ID:      {request.RequestId}");
        sb.AppendLine($"Expires (UTC):   {request.ExpiresAtUtc:O}");
        if (consequences.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Expected Consequences:");
            foreach (string c in consequences)
                sb.AppendLine($"  - {c}");
        }
        sb.AppendLine();
        sb.AppendLine("Select YES only if you explicitly authorize this single operation. Default is NO.");
        return (caption, sb.ToString());
    }
}

/// <summary>
/// Native Win32 elevated-side interactive confirmation provider (GATE-02).
/// Displays a topmost warning MessageBoxW with default button = NO (MB_DEFBUTTON2),
/// enforces request expiry both before and after user interaction, and fails closed on any non-IDYES result.
/// </summary>
public sealed class Win32TrustedElevatedConfirmationProvider : IElevatedConfirmationProvider
{
    private const uint MB_YESNO = 0x00000004;
    private const uint MB_ICONWARNING = 0x00000030;
    private const uint MB_DEFBUTTON2 = 0x00000100;
    private const uint MB_TOPMOST = 0x00040000;
    private const uint MB_SETFOREGROUND = 0x00010000;
    private const int IDYES = 6;
    private const int IDNO = 7;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxW(nint hWnd, string lpText, string lpCaption, uint uType);

    private readonly Func<string, string, int>? _dialogInvoker;

    public Win32TrustedElevatedConfirmationProvider(Func<string, string, int>? dialogInvoker = null)
    {
        _dialogInvoker = dialogInvoker;
    }

    public async Task<ElevatedConfirmationDecision> ConfirmAsync(
        BrokerRequest request,
        Win32ElevationAndServiceInterop.RawExtendedServiceRecord liveService,
        IReadOnlyList<string> consequences,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_CANCELLED", "Confirmation cancelled before display.");

        if (DateTimeOffset.UtcNow > request.ExpiresAtUtc)
            return new ElevatedConfirmationDecision(false, "REQUEST_EXPIRED", "Broker request expired before elevated confirmation.");

        if (!OperatingSystem.IsWindows() && _dialogInvoker is null)
            return new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_UNAVAILABLE", "Native Win32 confirmation requires Windows.");

        var (caption, body) = AuthoritativeConfirmationPromptBuilder.Build(request, liveService, consequences);

        int result = await Task.Run(() =>
        {
            if (_dialogInvoker is not null)
                return _dialogInvoker(caption, body);
            return MessageBoxW(nint.Zero, body, caption, MB_YESNO | MB_ICONWARNING | MB_DEFBUTTON2 | MB_TOPMOST | MB_SETFOREGROUND);
        }, CancellationToken.None).ConfigureAwait(false);

        if (ct.IsCancellationRequested)
            return new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_CANCELLED", "Confirmation cancelled during operator prompt.");

        if (DateTimeOffset.UtcNow > request.ExpiresAtUtc)
            return new ElevatedConfirmationDecision(false, "REQUEST_EXPIRED", "Broker request expired while waiting for elevated confirmation.");

        if (result == IDYES)
            return new ElevatedConfirmationDecision(true, "ELEVATED_CONFIRMATION_APPROVED", "Operator explicitly confirmed operation in elevated broker dialog.");

        if (result == IDNO)
            return new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_DENIED", "Operator denied operation in elevated broker dialog.");

        return new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_CANCELLED", $"Elevated confirmation failed closed (dialog result {result}).");
    }
}

/// <summary>
/// Controlled non-elevated test confirmation provider used ONLY in --controlled-test-pipe mode.
/// Enforces request expiry and deterministic approve/deny/cancel outcomes without spawning UI dialogs.
/// </summary>
public sealed class ControlledNonElevatedTestConfirmationProvider : IElevatedConfirmationProvider
{
    private readonly string _decision;

    public ControlledNonElevatedTestConfirmationProvider(string decision)
    {
        _decision = (decision ?? "deny").Trim().ToLowerInvariant();
    }

    public Task<ElevatedConfirmationDecision> ConfirmAsync(
        BrokerRequest request,
        Win32ElevationAndServiceInterop.RawExtendedServiceRecord liveService,
        IReadOnlyList<string> consequences,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return Task.FromResult(new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_CANCELLED", "Controlled confirmation cancelled."));

        if (DateTimeOffset.UtcNow > request.ExpiresAtUtc)
            return Task.FromResult(new ElevatedConfirmationDecision(false, "REQUEST_EXPIRED", "Broker request expired before confirmation."));

        // Always construct authoritative prompt to verify prompt builder execution on real live metadata.
        _ = AuthoritativeConfirmationPromptBuilder.Build(request, liveService, consequences);

        return _decision switch
        {
            "approve" => Task.FromResult(new ElevatedConfirmationDecision(true, "CONTROLLED_CONFIRMATION_APPROVED", "Controlled non-elevated test confirmation approved.")),
            "cancel" => Task.FromResult(new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_CANCELLED", "Controlled non-elevated test confirmation cancelled.")),
            _ => Task.FromResult(new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_DENIED", "Controlled non-elevated test confirmation denied."))
        };
    }
}