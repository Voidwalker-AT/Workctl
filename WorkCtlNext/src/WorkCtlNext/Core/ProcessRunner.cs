using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace WorkCtlNext.Core;

public sealed record SubprocessResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    long DurationMs,
    bool TimedOut,
    bool Cancelled,
    bool StartFailed,
    string? StartError = null,
    bool OutputTruncated = false,
    int? ProcessId = null,
    DateTimeOffset? ProcessStartTimeUtc = null,
    bool TerminationAttempted = false,
    bool TerminationConfirmed = false);

public interface IProcessRunner
{
    Task<SubprocessResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken);
}

/// <summary>
/// Safe read-only subprocess runner: explicit executable + ArgumentList (no shell interpolation),
/// concurrent stdout/stderr draining, bounded timeout, and deterministic process-tree cleanup on timeout/cancel.
/// </summary>
public sealed class ProcessRunner : IProcessRunner
{
    private readonly ConcurrentDictionary<int, Process> _activeProcesses = new();

    /// <summary>
    /// Synchronously terminates any in-flight subprocess trees started by this runner
    /// (e.g., background provider probes during graceful application shutdown).
    /// </summary>
    public void TerminateActiveSubprocesses()
    {
        foreach (KeyValuePair<int, Process> kv in _activeProcesses.ToArray())
        {
            if (_activeProcesses.TryRemove(kv.Key, out Process? proc))
            {
                TryKillProcessTree(proc);
            }
        }
    }

    public async Task<SubprocessResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(executable))
        {
            return new SubprocessResult(-1, string.Empty, string.Empty, 0, false, false, true, "Executable path cannot be empty.");
        }

        var sw = Stopwatch.StartNew();
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory)
                ? Environment.CurrentDirectory
                : workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (string arg in arguments)
        {
            process.StartInfo.ArgumentList.Add(arg);
        }

        try
        {
            if (!process.Start())
            {
                return new SubprocessResult(-1, string.Empty, string.Empty, sw.ElapsedMilliseconds, false, false, true, $"Failed to start '{executable}'.");
            }
        }
        catch (Exception ex)
        {
            return new SubprocessResult(-1, string.Empty, string.Empty, sw.ElapsedMilliseconds, false, false, true, ex.Message);
        }

        int pid = 0;
        DateTimeOffset? startTimeUtc = null;
        try { pid = process.Id; } catch { }
        try { startTimeUtc = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero); } catch { }
        if (pid > 0) _activeProcesses[pid] = process;

        try
        {
            try
            {
                process.StandardInput.Close();
            }
            catch
            {
                // Ignore if child closed stdin immediately.
            }

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            bool timedOut = false;
            bool cancelled = false;
            bool terminationAttempted = false;
            bool terminationConfirmed = false;

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                terminationConfirmed = true;
            }
            catch (OperationCanceledException)
            {
                timedOut = !cancellationToken.IsCancellationRequested;
                cancelled = cancellationToken.IsCancellationRequested;
                terminationAttempted = true;
                terminationConfirmed = TryKillProcessTree(process);
            }

            (string stdout, string stderr, bool outputTruncated) = await DrainOutputsBoundedAsync(
                stdoutTask,
                stderrTask,
                timedOut || cancelled).ConfigureAwait(false);
            int exitCode = timedOut || cancelled ? -1 : SafeExitCode(process);
            sw.Stop();

            return new SubprocessResult(
                exitCode,
                stdout,
                stderr,
                sw.ElapsedMilliseconds,
                timedOut,
                cancelled,
                false,
                null,
                outputTruncated,
                ProcessId: pid > 0 ? pid : null,
                ProcessStartTimeUtc: startTimeUtc,
                TerminationAttempted: terminationAttempted,
                TerminationConfirmed: terminationConfirmed);
        }
        finally
        {
            if (pid > 0) _activeProcesses.TryRemove(pid, out _);
        }
    }

    public static string? FindExecutableOnPath(string commandName, IEnumerable<string>? fallbackFullPaths = null)
    {
        if (fallbackFullPaths is not null)
        {
            foreach (string candidate in fallbackFullPaths)
            {
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                    return candidate;
            }
        }

        if (Path.IsPathRooted(commandName) && File.Exists(commandName))
            return commandName;

        string pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        string pathExt = Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD";
        string[] exts = pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        bool hasExt = !string.IsNullOrEmpty(Path.GetExtension(commandName));

        foreach (string dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (hasExt)
            {
                string direct = Path.Combine(dir, commandName);
                if (File.Exists(direct))
                    return direct;
                continue;
            }

            foreach (string ext in exts)
            {
                string candidate = Path.Combine(dir, commandName + ext.ToLowerInvariant());
                if (File.Exists(candidate))
                    return candidate;
                string upper = Path.Combine(dir, commandName + ext.ToUpperInvariant());
                if (File.Exists(upper))
                    return upper;
            }
        }

        return null;
    }

    private static bool TryKillProcessTree(Process process)
    {
        try
        {
            if (process.HasExited)
                return true;
            process.Kill(entireProcessTree: true);
            return process.WaitForExit(1500) || process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
        catch
        {
            try { return process.HasExited; } catch { return false; }
        }
    }

    private static async Task<(string Stdout, string Stderr, bool Truncated)> DrainOutputsBoundedAsync(
        Task<string> stdoutTask,
        Task<string> stderrTask,
        bool aborted)
    {
        TimeSpan sharedDeadline = aborted ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(5);
        bool truncated = false;

        if (!stdoutTask.IsCompleted || !stderrTask.IsCompleted)
        {
            try
            {
                await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(sharedDeadline).ConfigureAwait(false);
            }
            catch
            {
                truncated = true;
            }
        }

        string stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
        string stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;

        if (!stdoutTask.IsCompletedSuccessfully || !stderrTask.IsCompletedSuccessfully)
        {
            truncated = true;
            // Observe any late exceptions so they never surface as unobserved task exceptions.
            _ = stdoutTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _ = stderrTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        return (stdout, stderr, truncated);
    }

    private static int SafeExitCode(Process process)
    {
        try { return process.ExitCode; }
        catch { return -1; }
    }
}