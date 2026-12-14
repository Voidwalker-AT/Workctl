using WorkCtlNext.Core;

namespace WorkCtlNext.Providers;

public sealed record UtavoStatusResult(
    ProviderStatus Status,
    string? ExecutablePath,
    string? Version,
    string? SummaryText,
    string? ErrorMessage);

/// <summary>
/// Read-only adapter for UTAVO (Universal Test and Verification Orchestrator).
/// Discovers installed utavo.exe via Scoop shims or PATH and exposes bounded status/doctor probes.
/// </summary>
public sealed class UtavoProvider
{
    private readonly IProcessRunner _runner;

    public UtavoProvider(IProcessRunner runner)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
    }

    public static string? ResolveUtavoExecutable()
    {
        string? onPath = ProcessRunner.FindExecutableOnPath("utavo.exe");
        if (onPath is not null) return onPath;

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string shim = Path.Combine(userProfile, "scoop", "shims", "utavo.exe");
            if (File.Exists(shim)) return shim;
            string app = Path.Combine(userProfile, "scoop", "apps", "utavo", "current", "utavo.exe");
            if (File.Exists(app)) return app;
        }
        return null;
    }

    public async Task<UtavoStatusResult> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        string? exe = ResolveUtavoExecutable();
        if (exe is null)
            return new UtavoStatusResult(ProviderStatus.Unavailable, null, null, null, "utavo.exe not found on PATH or Scoop shims.");

        SubprocessResult verRes = await _runner.RunAsync(
            exe,
            ["--version"],
            workingDirectory: null,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (verRes.TimedOut)
            return new UtavoStatusResult(ProviderStatus.Timeout, exe, null, null, $"utavo --version timed out after 10s.{(string.IsNullOrWhiteSpace(verRes.Stderr) ? "" : " " + verRes.Stderr.Trim())}");
        if (verRes.StartFailed || verRes.ExitCode != 0)
            return new UtavoStatusResult(ProviderStatus.Error, exe, null, null, $"utavo --version failed (exit {verRes.ExitCode}).{(string.IsNullOrWhiteSpace(verRes.Stderr) ? "" : " " + verRes.Stderr.Trim())}");

        string version = verRes.Stdout.Trim();

        SubprocessResult infoRes = await _runner.RunAsync(
            exe,
            ["info"],
            workingDirectory: null,
            timeout: TimeSpan.FromSeconds(12),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (infoRes.TimedOut)
        {
            return new UtavoStatusResult(
                ProviderStatus.Available,
                exe,
                version,
                $"{version} (utavo info timed out)",
                "utavo info timed out; version verified.");
        }

        string summary = !infoRes.StartFailed && infoRes.ExitCode == 0
            ? infoRes.Stdout.Trim()
            : version;

        return new UtavoStatusResult(ProviderStatus.Available, exe, version, summary, null);
    }
}
