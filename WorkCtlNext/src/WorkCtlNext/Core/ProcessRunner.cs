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

    /// <summary>
    /// Bounded, isolated read-only subprocess execution with explicit environment sanitization
    /// (null value removes inherited variable) and hard stdout/stderr byte caps (R8.2A.2 Phase 1).
    /// Default implementation delegates to RunAsync for backward compatibility with test doubles.
    /// </summary>
    Task<SubprocessResult> RunBoundedAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        TimeSpan timeout,
        IReadOnlyDictionary<string, string?>? environmentOverrides,
        int maxOutputBytes,
        CancellationToken cancellationToken)
        => RunAsync(executable, arguments, workingDirectory, timeout, cancellationToken);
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

    public Task<SubprocessResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken)
        => RunBoundedAsync(executable, arguments, workingDirectory, timeout, environmentOverrides: null, maxOutputBytes: 0, cancellationToken);

    public async Task<SubprocessResult> RunBoundedAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        TimeSpan timeout,
        IReadOnlyDictionary<string, string?>? environmentOverrides,
        int maxOutputBytes,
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

        if (environmentOverrides is not null)
        {
            foreach (KeyValuePair<string, string?> kv in environmentOverrides)
            {
                if (kv.Value is null)
                    process.StartInfo.Environment.Remove(kv.Key);
                else
                    process.StartInfo.Environment[kv.Key] = kv.Value;
            }
        }

        foreach (string arg in arguments)
        {
            process.StartInfo.ArgumentList.Add(arg);
        }

        using ManagedProcessLifecycle.DisposableProcessJob? processJob = ManagedProcessLifecycle.DisposableProcessJob.TryCreate();
        try
        {
            using (ManagedProcessLifecycle.EnterChildErrorModeScope())
            {
                if (!process.Start())
                {
                    return new SubprocessResult(-1, string.Empty, string.Empty, sw.ElapsedMilliseconds, false, false, true, $"Failed to start '{executable}'.");
                }
            }
            try { processJob?.TryAssignProcess(process.Handle); } catch { }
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

            Task<(string Text, bool Truncated)> stdoutTask = maxOutputBytes > 0
                ? ReadStreamBoundedAsync(process.StandardOutput, maxOutputBytes)
                : ReadStreamUnboundedAsync(process.StandardOutput);
            Task<(string Text, bool Truncated)> stderrTask = maxOutputBytes > 0
                ? ReadStreamBoundedAsync(process.StandardError, maxOutputBytes)
                : ReadStreamUnboundedAsync(process.StandardError);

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

            (string stdout, string stderr, bool outputTruncated) = await DrainBoundedStreamsAsync(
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

    private static async Task<(string Text, bool Truncated)> ReadStreamUnboundedAsync(StreamReader reader)
    {
        string text = await reader.ReadToEndAsync(CancellationToken.None).ConfigureAwait(false);
        return (text, false);
    }

    private static async Task<(string Text, bool Truncated)> ReadStreamBoundedAsync(StreamReader reader, int maxBytes)
    {
        if (maxBytes <= 0)
        {
            char[] drainBuf = new char[4096];
            bool sawAny = false;
            while (true)
            {
                int r = await reader.ReadAsync(drainBuf, 0, drainBuf.Length).ConfigureAwait(false);
                if (r <= 0) break;
                sawAny = true;
            }
            return (string.Empty, sawAny);
        }

        var sb = new StringBuilder(Math.Min(maxBytes, 4096));
        char[] buf = new char[4096];
        int capturedUtf8Bytes = 0;
        bool truncated = false;
        while (true)
        {
            int read = await reader.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false);
            if (read <= 0)
                break;
            if (!truncated)
            {
                int chunkBytes = Encoding.UTF8.GetByteCount(buf, 0, read);
                if (capturedUtf8Bytes + chunkBytes <= maxBytes)
                {
                    sb.Append(buf, 0, read);
                    capturedUtf8Bytes += chunkBytes;
                }
                else
                {
                    // Append character-by-character (keeping surrogate pairs intact) up to the literal UTF-8 byte bound,
                    // then continue draining to EOF so the child process never deadlocks on a full OS pipe buffer.
                    int i = 0;
                    while (i < read)
                    {
                        int charLen = char.IsHighSurrogate(buf[i]) && i + 1 < read && char.IsLowSurrogate(buf[i + 1]) ? 2 : 1;
                        int stepBytes = Encoding.UTF8.GetByteCount(buf, i, charLen);
                        if (capturedUtf8Bytes + stepBytes > maxBytes)
                        {
                            truncated = true;
                            break;
                        }
                        sb.Append(buf, i, charLen);
                        capturedUtf8Bytes += stepBytes;
                        i += charLen;
                    }
                    truncated = true;
                }
            }
        }
        return (sb.ToString(), truncated);
    }

    private static async Task<(string Stdout, string Stderr, bool Truncated)> DrainBoundedStreamsAsync(
        Task<(string Text, bool Truncated)> stdoutTask,
        Task<(string Text, bool Truncated)> stderrTask,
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

        string stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result.Text : string.Empty;
        string stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result.Text : string.Empty;
        if (stdoutTask.IsCompletedSuccessfully && stdoutTask.Result.Truncated) truncated = true;
        if (stderrTask.IsCompletedSuccessfully && stderrTask.Result.Truncated) truncated = true;

        if (!stdoutTask.IsCompletedSuccessfully || !stderrTask.IsCompletedSuccessfully)
        {
            truncated = true;
            _ = stdoutTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _ = stderrTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        return (stdout, stderr, truncated);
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

    private static int SafeExitCode(Process process)
    {
        try { return process.ExitCode; }
        catch { return -1; }
    }
}