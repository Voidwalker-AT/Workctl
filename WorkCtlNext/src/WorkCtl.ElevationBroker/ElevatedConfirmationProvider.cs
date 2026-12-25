using System.Runtime.InteropServices;
using System.Text;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;

namespace WorkCtl.ElevationBroker;

public static class AuthoritativeConfirmationPromptBuilder
{
    public static (string Caption, string Body) Build(
        BrokerRequest request,
        Win32ElevationAndServiceInterop.RawExtendedServiceRecord liveService,
        IReadOnlyList<string> consequences)
    {
        string modeLabel = request.QualificationMode ? "RESTRICTED QUALIFICATION" : "SCOPED ELEVATION";
        string caption = $"WorkCtl Elevation Broker - {modeLabel} Confirmation";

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
/// Bounded, broker-owned Win32 elevated confirmation provider (OG-06).
/// Actively closes ONLY the broker's own confirmation dialog thread window upon expiry or cancellation
/// (never interacting with UAC or Windows security dialogs), defaults to NO, and fails closed.
/// </summary>
public sealed class Win32TrustedElevatedConfirmationProvider : IElevatedConfirmationProvider
{
    private const uint MB_YESNO = 0x00000004;
    private const uint MB_ICONWARNING = 0x00000030;
    private const uint MB_DEFBUTTON2 = 0x00000100;
    private const uint MB_TOPMOST = 0x00040000;
    private const uint MB_SETFOREGROUND = 0x00010000;
    private const uint WM_CLOSE = 0x0010;
    private const int IDYES = 6;
    private const int IDNO = 7;

    public static readonly TimeSpan DefaultMaxConfirmationLifetime = TimeSpan.FromSeconds(45);

    private delegate bool EnumThreadWndProc(nint hwnd, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxW(nint hWnd, string lpText, string lpCaption, uint uType);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumThreadWindows(uint dwThreadId, EnumThreadWndProc lpfn, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

    private readonly Func<string, string, int>? _dialogInvoker;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _maxConfirmationLifetime;

    public Win32TrustedElevatedConfirmationProvider(
        Func<string, string, int>? dialogInvoker = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? maxConfirmationLifetime = null)
    {
        _dialogInvoker = dialogInvoker;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _maxConfirmationLifetime = maxConfirmationLifetime ?? DefaultMaxConfirmationLifetime;
    }

    public async Task<ElevatedConfirmationDecision> ConfirmAsync(
        BrokerRequest request,
        Win32ElevationAndServiceInterop.RawExtendedServiceRecord liveService,
        IReadOnlyList<string> consequences,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_CANCELLED", "Confirmation cancelled before display.");

        DateTimeOffset now = _clock();
        if (now >= request.ExpiresAtUtc)
            return new ElevatedConfirmationDecision(false, "REQUEST_EXPIRED", "Broker request expired before elevated confirmation.");

        if (!OperatingSystem.IsWindows() && _dialogInvoker is null)
            return new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_UNAVAILABLE", "Native Win32 confirmation requires Windows.");

        TimeSpan remaining = request.ExpiresAtUtc - now;
        TimeSpan effectiveTimeout = remaining < _maxConfirmationLifetime ? remaining : _maxConfirmationLifetime;
        if (effectiveTimeout <= TimeSpan.Zero)
            return new ElevatedConfirmationDecision(false, "REQUEST_EXPIRED", "Broker request expired before elevated confirmation.");

        var (caption, body) = AuthoritativeConfirmationPromptBuilder.Build(request, liveService, consequences);

        uint dialogThreadId = 0;
        var dialogTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            Volatile.Write(ref dialogThreadId, OperatingSystem.IsWindows() ? GetCurrentThreadId() : 0u);
            try
            {
                int r = _dialogInvoker is not null
                    ? _dialogInvoker(caption, body)
                    : MessageBoxW(nint.Zero, body, caption, MB_YESNO | MB_ICONWARNING | MB_DEFBUTTON2 | MB_TOPMOST | MB_SETFOREGROUND);
                dialogTcs.TrySetResult(r);
            }
            catch (Exception ex)
            {
                dialogTcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "WorkCtlBrokerConfirmationDialog"
        };
        thread.Start();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(effectiveTimeout);

        bool timedOutOrCancelled = false;
        try
        {
            var delayTask = Task.Delay(Timeout.InfiniteTimeSpan, timeoutCts.Token);
            Task completed = await Task.WhenAny(dialogTcs.Task, delayTask).ConfigureAwait(false);
            if (completed != dialogTcs.Task)
            {
                timedOutOrCancelled = true;
                uint tid = Volatile.Read(ref dialogThreadId);
                if (OperatingSystem.IsWindows() && tid != 0)
                    CloseOwnDialogThreadWindows(tid);
            }
        }
        catch (OperationCanceledException)
        {
            timedOutOrCancelled = true;
            uint tid = Volatile.Read(ref dialogThreadId);
            if (OperatingSystem.IsWindows() && tid != 0)
                CloseOwnDialogThreadWindows(tid);
        }

        if (timedOutOrCancelled)
        {
            if (ct.IsCancellationRequested)
                return new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_CANCELLED", "Broker-owned confirmation was cancelled before approval.");
            return new ElevatedConfirmationDecision(false, "REQUEST_EXPIRED", "Broker-owned confirmation timed out or request expired before approval.");
        }

        int result = await dialogTcs.Task.ConfigureAwait(false);
        if (ct.IsCancellationRequested)
            return new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_CANCELLED", "Confirmation cancelled during operator prompt.");
        if (_clock() >= request.ExpiresAtUtc)
            return new ElevatedConfirmationDecision(false, "REQUEST_EXPIRED", "Broker request expired while waiting for elevated confirmation.");
        if (result == IDYES)
            return new ElevatedConfirmationDecision(true, "ELEVATED_CONFIRMATION_APPROVED", "Operator explicitly confirmed operation in elevated broker dialog.");
        if (result == IDNO)
            return new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_DENIED", "Operator denied operation in elevated broker dialog.");
        return new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_CANCELLED", $"Elevated confirmation failed closed (dialog result {result}).");
    }

    private static void CloseOwnDialogThreadWindows(uint threadId)
    {
        try
        {
            EnumThreadWindows(threadId, static (hwnd, _) =>
            {
                PostMessageW(hwnd, WM_CLOSE, nint.Zero, nint.Zero);
                return true;
            }, nint.Zero);
        }
        catch { }
    }
}

public sealed class ControlledNonElevatedTestConfirmationProvider : IElevatedConfirmationProvider
{
    private readonly string _decision;
    private readonly int _delayMs;

    public ControlledNonElevatedTestConfirmationProvider(string decision, int delayMs = 0)
    {
        _decision = (decision ?? "deny").Trim().ToLowerInvariant();
        _delayMs = Math.Clamp(delayMs, 0, 15000);
    }

    public async Task<ElevatedConfirmationDecision> ConfirmAsync(
        BrokerRequest request,
        Win32ElevationAndServiceInterop.RawExtendedServiceRecord liveService,
        IReadOnlyList<string> consequences,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_CANCELLED", "Controlled confirmation cancelled.");
        if (DateTimeOffset.UtcNow >= request.ExpiresAtUtc)
            return new ElevatedConfirmationDecision(false, "REQUEST_EXPIRED", "Broker request expired before confirmation.");

        _ = AuthoritativeConfirmationPromptBuilder.Build(request, liveService, consequences);

        if (_delayMs > 0)
        {
            try { await Task.Delay(_delayMs, ct).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                return new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_CANCELLED", "Controlled confirmation cancelled during wait.");
            }
        }

        if (ct.IsCancellationRequested)
            return new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_CANCELLED", "Controlled confirmation cancelled.");
        if (DateTimeOffset.UtcNow >= request.ExpiresAtUtc)
            return new ElevatedConfirmationDecision(false, "REQUEST_EXPIRED", "Broker request expired during controlled confirmation.");

        return _decision switch
        {
            "approve" => new ElevatedConfirmationDecision(true, "CONTROLLED_CONFIRMATION_APPROVED", "Controlled non-elevated test confirmation approved."),
            "cancel" => new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_CANCELLED", "Controlled non-elevated test confirmation cancelled."),
            _ => new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_DENIED", "Controlled non-elevated test confirmation denied.")
        };
    }
}
