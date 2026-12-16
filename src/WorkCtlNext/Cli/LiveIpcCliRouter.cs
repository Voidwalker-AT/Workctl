using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using WorkCtlNext.Core;
using WorkCtlNext.Ipc;

namespace WorkCtlNext.Cli;

/// <summary>
/// Routes live WorkCtl CLI commands (B1 read-only and B2 controlled non-destructive mutations)
/// over the local-only Windows Named Pipe IPC client, emitting standard CapabilityEnvelope JSON.
/// </summary>
public static class LiveIpcCliRouter
{
    public static bool TryMatchLiveCommand(string[] args, out string ipcCommand, out Dictionary<string, string> positionalArgs, out string[] flagArgs)
    {
        ipcCommand = string.Empty;
        positionalArgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        flagArgs = Array.Empty<string>();

        if (args.Length == 0)
            return false;

        string c0 = args[0].Trim().ToLowerInvariant();
        string c1 = args.Length > 1 ? args[1].Trim().ToLowerInvariant() : string.Empty;

        switch (c0)
        {
            case "status":
                ipcCommand = "status";
                flagArgs = args[1..];
                return true;

            case "window" when c1 is "list" or "new":
                ipcCommand = $"window.{c1}";
                flagArgs = args[2..];
                return true;

            case "workspace" when c1 is "list" or "new" or "switch" or "save" or "restore":
                ipcCommand = $"workspace.{c1}";
                flagArgs = args[2..];
                return true;

            case "pane" when c1 is "list" or "maximize" or "restore":
                ipcCommand = $"pane.{c1}";
                flagArgs = args[2..];
                return true;

            case "session" when c1 is "list" or "inspect":
                ipcCommand = $"session.{c1}";
                flagArgs = args[2..];
                return true;

            case "split" when c1 is "right" or "down":
                ipcCommand = "pane.split";
                positionalArgs["direction"] = c1;
                flagArgs = args[2..];
                return true;

            case "focus" when c1 is "left" or "right" or "up" or "down":
                ipcCommand = "pane.focus";
                positionalArgs["direction"] = c1;
                flagArgs = args[2..];
                return true;

            case "open" when c1 is "files" or "projects" or "tasks" or "assistant" or "guide" or "settings":
                ipcCommand = "open.surface";
                positionalArgs["surface"] = c1;
                flagArgs = args[2..];
                return true;

            case "open" when c1 is "editor":
                ipcCommand = "open.editor";
                if (args.Length > 2 && !args[2].StartsWith("--", StringComparison.Ordinal))
                {
                    positionalArgs["file"] = args[2];
                    flagArgs = args[3..];
                }
                else
                {
                    flagArgs = args[2..];
                }
                return true;

            case "open" when c1 is "preview":
                ipcCommand = "open.preview";
                if (args.Length > 2 && !args[2].StartsWith("--", StringComparison.Ordinal))
                {
                    positionalArgs["file"] = args[2];
                    flagArgs = args[3..];
                }
                else
                {
                    flagArgs = args[2..];
                }
                return true;

            default:
                return false;
        }
    }

    public static async Task<int> ExecuteLiveAsync(
        string ipcCommand,
        Dictionary<string, string> arguments,
        string[] flagArgs,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        string capabilityId = $"live.{ipcCommand}";

        string? explicitInstance = null;
        string? targetWindow = null;
        string? targetWorkspace = null;
        string? targetPane = null;
        string? targetSession = null;
        string? requestId = null;
        long? expectedRevision = null;
        bool confirmed = false;
        bool compact = false;
        bool pretty = false;

        for (int i = 0; i < flagArgs.Length; i++)
        {
            string arg = flagArgs[i];
            switch (arg)
            {
                case "--json":
                    break;
                case "--compact":
                    compact = true;
                    break;
                case "--pretty":
                    pretty = true;
                    break;
                case "--confirm":
                    return EmitEnvelopeError(stdout, stderr, 2, capabilityId, "INVALID_ARGUMENTS",
                        "Option '--confirm' is obsolete on live WorkCtl commands. Use '--expected-revision <n>' for optimistic concurrency.", pretty, sw.ElapsedMilliseconds);
                case "--force":
                case "-f":
                    return EmitEnvelopeError(stdout, stderr, 2, capabilityId, "POLICY_BLOCKED",
                        "Unrestricted '--force' is prohibited on live WorkCtl mutations. Use '--expected-revision <n>'.", pretty, sw.ElapsedMilliseconds);
                case "--instance":
                    if (i + 1 >= flagArgs.Length) return EmitEnvelopeError(stdout, stderr, 2, capabilityId, "INVALID_ARGUMENTS", "Missing value for '--instance'.", pretty, sw.ElapsedMilliseconds);
                    explicitInstance = flagArgs[++i];
                    break;
                case "--window":
                    if (i + 1 >= flagArgs.Length) return EmitEnvelopeError(stdout, stderr, 2, capabilityId, "INVALID_ARGUMENTS", "Missing value for '--window'.", pretty, sw.ElapsedMilliseconds);
                    targetWindow = flagArgs[++i];
                    break;
                case "--workspace":
                    if (i + 1 >= flagArgs.Length) return EmitEnvelopeError(stdout, stderr, 2, capabilityId, "INVALID_ARGUMENTS", "Missing value for '--workspace'.", pretty, sw.ElapsedMilliseconds);
                    targetWorkspace = flagArgs[++i];
                    break;
                case "--pane":
                    if (i + 1 >= flagArgs.Length) return EmitEnvelopeError(stdout, stderr, 2, capabilityId, "INVALID_ARGUMENTS", "Missing value for '--pane'.", pretty, sw.ElapsedMilliseconds);
                    targetPane = flagArgs[++i];
                    break;
                case "--session":
                    if (i + 1 >= flagArgs.Length) return EmitEnvelopeError(stdout, stderr, 2, capabilityId, "INVALID_ARGUMENTS", "Missing value for '--session'.", pretty, sw.ElapsedMilliseconds);
                    targetSession = flagArgs[++i];
                    break;
                case "--request-id":
                    if (i + 1 >= flagArgs.Length) return EmitEnvelopeError(stdout, stderr, 2, capabilityId, "INVALID_ARGUMENTS", "Missing value for '--request-id'.", pretty, sw.ElapsedMilliseconds);
                    requestId = flagArgs[++i];
                    break;
                case "--expected-revision":
                case "--revision":
                    if (i + 1 >= flagArgs.Length || !long.TryParse(flagArgs[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out long rev) || rev <= 0)
                        return EmitEnvelopeError(stdout, stderr, 2, capabilityId, "INVALID_ARGUMENTS", "'--expected-revision' requires a positive integer.", pretty, sw.ElapsedMilliseconds);
                    expectedRevision = rev;
                    break;
                case "--name":
                    if (i + 1 >= flagArgs.Length) return EmitEnvelopeError(stdout, stderr, 2, capabilityId, "INVALID_ARGUMENTS", "Missing value for '--name'.", pretty, sw.ElapsedMilliseconds);
                    arguments["name"] = flagArgs[++i];
                    break;
                case "--cwd":
                    if (i + 1 >= flagArgs.Length) return EmitEnvelopeError(stdout, stderr, 2, capabilityId, "INVALID_ARGUMENTS", "Missing value for '--cwd'.", pretty, sw.ElapsedMilliseconds);
                    arguments["cwd"] = flagArgs[++i];
                    break;
                case "--preset":
                    if (i + 1 >= flagArgs.Length) return EmitEnvelopeError(stdout, stderr, 2, capabilityId, "INVALID_ARGUMENTS", "Missing value for '--preset'.", pretty, sw.ElapsedMilliseconds);
                    arguments["preset"] = flagArgs[++i];
                    break;
                case "--file":
                    if (i + 1 >= flagArgs.Length) return EmitEnvelopeError(stdout, stderr, 2, capabilityId, "INVALID_ARGUMENTS", "Missing value for '--file'.", pretty, sw.ElapsedMilliseconds);
                    arguments["file"] = flagArgs[++i];
                    break;
                default:
                    if (!arg.StartsWith('-') && ipcCommand is "workspace.new" or "workspace.switch" or "workspace.save" or "workspace.restore" && !arguments.ContainsKey("name"))
                    {
                        arguments["name"] = arg;
                        break;
                    }
                    if (!arg.StartsWith('-') && ipcCommand == "session.inspect" && targetSession is null)
                    {
                        targetSession = arg;
                        break;
                    }
                    return EmitEnvelopeError(stdout, stderr, 2, capabilityId, "INVALID_ARGUMENTS", $"Unknown option '{arg}' for '{ipcCommand}'.", pretty, sw.ElapsedMilliseconds);
            }
        }

        if (!OperatingSystem.IsWindows())
            return EmitEnvelopeError(stdout, stderr, 4, capabilityId, "UNSUPPORTED_PLATFORM", "Live WorkCtl IPC is only supported on Windows.", pretty, sw.ElapsedMilliseconds);

        // Apply session-scoped env hints only when explicit CLI flags were omitted (routing hints only; never auth).
        string? envInstance = Environment.GetEnvironmentVariable(WorkCtlInstanceRegistry.InstanceIdEnvVar);
        if (string.IsNullOrWhiteSpace(targetWindow) && string.IsNullOrWhiteSpace(explicitInstance))
            targetWindow = Environment.GetEnvironmentVariable(WorkCtlInstanceRegistry.WindowIdEnvVar);

        var registry = new WorkCtlInstanceRegistry();
        InstanceResolutionResult resolved = registry.ResolveTargetInstance(explicitInstance, envInstance);
        if (!resolved.Resolved || resolved.Selected is null)
        {
            int code = resolved.ErrorCode == IpcErrorCodes.AmbiguousInstance ? 3 : 4;
            return EmitEnvelopeError(stdout, stderr, code, capabilityId,
                resolved.ErrorCode ?? IpcErrorCodes.InstanceNotFound,
                resolved.ErrorMessage ?? "No live WorkCtl instance found.",
                pretty, sw.ElapsedMilliseconds);
        }

        var req = new IpcRequestEnvelope(
            ProtocolVersion: IpcProtocol.ProtocolVersion,
            RequestId: string.IsNullOrWhiteSpace(requestId) ? $"cli-{Guid.NewGuid():N}"[..20] : requestId.Trim(),
            Command: ipcCommand,
            TargetInstanceId: resolved.Selected.InstanceId,
            TargetWindowId: targetWindow,
            TargetWorkspaceId: targetWorkspace,
            TargetPaneId: targetPane,
            TargetSessionId: targetSession,
            ExpectedStateRevision: expectedRevision,
            Arguments: arguments.Count > 0 ? arguments : null,
            Confirmed: confirmed,
            Compact: compact);

        try
        {
            var client = new WorkCtlIpcClient();
            IpcResponseEnvelope resp = await client.SendAsync(resolved.Selected.PipeName, req, cancellationToken: cancellationToken).ConfigureAwait(false);
            sw.Stop();

            if (!resp.Ok)
            {
                int exitCode = resp.ErrorCode switch
                {
                    IpcErrorCodes.InvalidRequest or IpcErrorCodes.UnknownCommand or IpcErrorCodes.MissingStateRevision or IpcErrorCodes.MutationDisabled or IpcErrorCodes.ConfirmationRequired => 2,
                    IpcErrorCodes.StaleTarget or IpcErrorCodes.StaleStateRevision or IpcErrorCodes.DuplicateRequestId or IpcErrorCodes.AmbiguousInstance or IpcErrorCodes.InstanceNotFound => 3,
                    IpcErrorCodes.ServerShuttingDown or IpcErrorCodes.ServerBusy => 4,
                    _ => 1
                };
                return EmitEnvelopeError(stdout, stderr, exitCode, capabilityId, resp.ErrorCode ?? IpcErrorCodes.InternalError,
                    resp.ErrorMessage ?? "Live IPC command failed.", pretty, sw.ElapsedMilliseconds, resp.StateRevision);
            }

            var env = new CapabilityEnvelope<object?>(
                SchemaVersion: 1,
                Ok: true,
                Capability: capabilityId,
                CapturedAtUtc: DateTimeOffset.UtcNow,
                Freshness: "live",
                DurationMs: sw.ElapsedMilliseconds,
                Data: new
                {
                    instanceId = resp.InstanceId,
                    stateRevision = resp.StateRevision,
                    protocolVersion = resp.ProtocolVersion,
                    result = resp.Data
                },
                Error: null);

            stdout.WriteLine(JsonSerializer.Serialize(env, pretty ? JsonDefaults.Readable : JsonDefaults.Compact));
            return 0;
        }
        catch (TimeoutException ex)
        {
            return EmitEnvelopeError(stdout, stderr, 5, capabilityId, "TIMEOUT", $"Timed out connecting to live WorkCtl instance: {ex.Message}", pretty, sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            return EmitEnvelopeError(stdout, stderr, 5, capabilityId, "TIMEOUT", "Live WorkCtl IPC request timed out or was cancelled.", pretty, sw.ElapsedMilliseconds);
        }
        catch (IpcProtocolException pex)
        {
            return EmitEnvelopeError(stdout, stderr, 2, capabilityId, pex.ErrorCode, pex.Message, pretty, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return EmitEnvelopeError(stdout, stderr, 4, capabilityId, IpcErrorCodes.InstanceNotFound, $"Failed to communicate with live WorkCtl instance: {ex.Message}", pretty, sw.ElapsedMilliseconds);
        }
    }

    private static int EmitEnvelopeError(
        TextWriter stdout,
        TextWriter stderr,
        int exitCode,
        string capabilityId,
        string code,
        string message,
        bool pretty,
        long elapsedMs,
        long? stateRevision = null)
    {
        var env = new CapabilityEnvelope<object?>(
            SchemaVersion: 1,
            Ok: false,
            Capability: capabilityId,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            Freshness: "live",
            DurationMs: elapsedMs,
            Data: stateRevision.HasValue ? new { stateRevision = stateRevision.Value } : null,
            Error: new ErrorDetail(code, message, "ipc"));

        stdout.WriteLine(JsonSerializer.Serialize(env, pretty ? JsonDefaults.Readable : JsonDefaults.Compact));
        stderr.WriteLine($"[ipc] {code}: {message}");
        return exitCode;
    }
}
