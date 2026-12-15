using System.IO.Pipes;
using System.Runtime.Versioning;

namespace WorkCtlNext.Ipc;

public interface IWorkCtlLiveCommandHost
{
    string InstanceId { get; }
    long CurrentStateRevision { get; }
    bool MutationsEnabled { get; }
    Task<IpcResponseEnvelope> ExecuteAsync(IpcRequestEnvelope request, IpcClientIdentity client, CancellationToken cancellationToken);
}

/// <summary>
/// Local Windows Named Pipe IPC server for WorkCtl live command control.
/// Enforces explicit current-user ACL, same-session/SID/IL client verification,
/// bounded concurrency, strict framing/depth limits, and lock-free UI dispatch.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WorkCtlIpcServer : IDisposable
{
    private readonly IWorkCtlLiveCommandHost _host;
    private readonly WorkCtlInstanceRegistry _registry;
    private readonly string? _settingsDirectory;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly SemaphoreSlim _concurrencyGate = new(IpcProtocol.MaxConcurrentConnections, IpcProtocol.MaxConcurrentConnections);
    private Task? _acceptLoopTask;
    private int _disposed;
    private volatile bool _isRunning;

    public string InstanceId => _host.InstanceId;
    public string PipeName { get; }
    public bool IsRunning => _isRunning;
    public WorkCtlInstanceDescriptor? ActiveDescriptor { get; private set; }

    public WorkCtlIpcServer(
        IWorkCtlLiveCommandHost host,
        WorkCtlInstanceRegistry registry,
        string? settingsDirectory = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _settingsDirectory = settingsDirectory;
        PipeName = WorkCtlInstanceRegistry.BuildPipeName(host.InstanceId);
    }

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(WorkCtlIpcServer));
        if (_isRunning)
            return;

        // Create the first listening pipe synchronously BEFORE publishing the discovery descriptor
        // so immediate client connections after Start() never race pipe creation under CPU load.
        // Allow MaxConcurrentConnections + 1 OS pipe instances so the (N+1)th caller receives a structured ServerBusy error.
        NamedPipeServerStream initialPipe = IpcSecurity.CreateSecureServerPipe(PipeName, IpcProtocol.MaxConcurrentConnections + 1);
        ActiveDescriptor = _registry.RegisterCurrentProcess(_host.InstanceId, _settingsDirectory);
        _isRunning = true;
        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(initialPipe, _shutdownCts.Token));
    }

    private async Task AcceptLoopAsync(NamedPipeServerStream? initialPipe, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = initialPipe;
            initialPipe = null;
            try
            {
                pipe ??= IpcSecurity.CreateSecureServerPipe(PipeName, IpcProtocol.MaxConcurrentConnections + 1);
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);

                if (ct.IsCancellationRequested)
                {
                    await TryWriteErrorAndCloseAsync(pipe, string.Empty, string.Empty, IpcErrorCodes.ServerShuttingDown, "WorkCtl instance is shutting down.").ConfigureAwait(false);
                    break;
                }

                if (!_concurrencyGate.Wait(0))
                {
                    await TryWriteErrorAndCloseAsync(pipe, string.Empty, string.Empty, IpcErrorCodes.ServerBusy, "IPC server connection limit reached; retry shortly.").ConfigureAwait(false);
                    continue;
                }

                NamedPipeServerStream acceptedPipe = pipe;
                pipe = null; // Ownership transferred to connection worker
                _ = Task.Run(() => HandleConnectionAsync(acceptedPipe, ct));
            }
            catch (OperationCanceledException)
            {
                try { pipe?.Dispose(); } catch { }
                break;
            }
            catch (ObjectDisposedException)
            {
                try { pipe?.Dispose(); } catch { }
                break;
            }
            catch
            {
                try { pipe?.Dispose(); } catch { }
                if (!ct.IsCancellationRequested)
                {
                    try { await Task.Delay(50, ct).ConfigureAwait(false); } catch { break; }
                }
            }
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream pipe, CancellationToken serverCt)
    {
        string requestId = string.Empty;
        string command = string.Empty;
        try
        {
            if (serverCt.IsCancellationRequested)
            {
                await TryWriteErrorAsync(pipe, requestId, command, IpcErrorCodes.ServerShuttingDown, "WorkCtl instance is shutting down.").ConfigureAwait(false);
                return;
            }

            if (!IpcSecurity.TryVerifyConnectedClient(pipe, out IpcClientIdentity? client, out string? authErr) || client is null)
            {
                await TryWriteErrorAsync(pipe, requestId, command, IpcErrorCodes.UnauthorizedClient, authErr ?? "Unauthorized IPC client.").ConfigureAwait(false);
                return;
            }

            using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
            deadlineCts.CancelAfter(IpcProtocol.TotalRequestDeadlineMs);

            byte[] frameBytes = await IpcProtocol.ReadFrameBytesAsync(pipe, IpcProtocol.MaxRequestBytes, deadlineCts.Token).ConfigureAwait(false);
            IpcRequestEnvelope req = IpcProtocol.DeserializeChecked<IpcRequestEnvelope>(frameBytes);

            requestId = req.RequestId ?? string.Empty;
            command = req.Command ?? string.Empty;

            if (req.ProtocolVersion != IpcProtocol.ProtocolVersion)
            {
                await TryWriteErrorAsync(pipe, requestId, command, IpcErrorCodes.UnsupportedProtocolVersion,
                    $"Unsupported IPC protocolVersion {req.ProtocolVersion}; expected {IpcProtocol.ProtocolVersion}.").ConfigureAwait(false);
                return;
            }

            if (!IpcProtocol.IsValidIdentifier(req.RequestId))
            {
                await TryWriteErrorAsync(pipe, requestId, command, IpcErrorCodes.InvalidRequest, "Missing or invalid requestId.").ConfigureAwait(false);
                return;
            }

            if (!string.IsNullOrWhiteSpace(req.TargetInstanceId) &&
                !string.Equals(req.TargetInstanceId.Trim(), _host.InstanceId, StringComparison.OrdinalIgnoreCase))
            {
                await TryWriteErrorAsync(pipe, requestId, command, IpcErrorCodes.StaleTarget,
                    $"Target instance '{req.TargetInstanceId}' does not match connected instance '{_host.InstanceId}'.").ConfigureAwait(false);
                return;
            }

            IpcCommandKind kind = IpcProtocol.ClassifyCommand(req.Command);
            if (kind == IpcCommandKind.Unknown)
            {
                await TryWriteErrorAsync(pipe, requestId, command, IpcErrorCodes.UnknownCommand,
                    $"Unknown or disallowed live IPC command '{req.Command}'.").ConfigureAwait(false);
                return;
            }

            if (kind == IpcCommandKind.Mutating && !_host.MutationsEnabled)
            {
                await TryWriteErrorAsync(pipe, requestId, command, IpcErrorCodes.MutationDisabled,
                    $"Live mutating command '{req.Command}' is disabled.").ConfigureAwait(false);
                return;
            }

            // No transport lock held across host execution (e.g. WPF Dispatcher.InvokeAsync).
            IpcResponseEnvelope response = await _host.ExecuteAsync(req, client, deadlineCts.Token).ConfigureAwait(false);
            await IpcProtocol.WriteFrameAsync(pipe, response, IpcProtocol.MaxResponseBytes, deadlineCts.Token).ConfigureAwait(false);
        }
        catch (IpcProtocolException pex)
        {
            await TryWriteErrorAsync(pipe, requestId, command, pex.ErrorCode, pex.Message).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            string code = serverCt.IsCancellationRequested ? IpcErrorCodes.ServerShuttingDown : IpcErrorCodes.InternalError;
            string msg = serverCt.IsCancellationRequested ? "WorkCtl instance is shutting down." : "IPC request timed out.";
            await TryWriteErrorAsync(pipe, requestId, command, code, msg).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await TryWriteErrorAsync(pipe, requestId, command, IpcErrorCodes.InternalError, $"IPC execution error: {ex.Message}").ConfigureAwait(false);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            try { _concurrencyGate.Release(); } catch (ObjectDisposedException) { } catch (SemaphoreFullException) { }
        }
    }

    private async Task TryWriteErrorAndCloseAsync(NamedPipeServerStream pipe, string requestId, string command, string code, string message)
    {
        try
        {
            await TryWriteErrorAsync(pipe, requestId, command, code, message).ConfigureAwait(false);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
        }
    }

    private async Task TryWriteErrorAsync(NamedPipeServerStream pipe, string requestId, string command, string code, string message)
    {
        try
        {
            if (!pipe.IsConnected)
                return;
            var err = new IpcResponseEnvelope(
                ProtocolVersion: IpcProtocol.ProtocolVersion,
                RequestId: requestId,
                Ok: false,
                Command: command,
                InstanceId: _host.InstanceId,
                StateRevision: _host.CurrentStateRevision,
                ErrorCode: code,
                ErrorMessage: message);
            await IpcProtocol.WriteFrameAsync(pipe, err, IpcProtocol.MaxResponseBytes, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Client already disconnected or pipe broken
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _isRunning = false;
        _registry.Unregister(_host.InstanceId);

        try { _shutdownCts.Cancel(); } catch { }
        try { _acceptLoopTask?.Wait(500); } catch { }
        try { _shutdownCts.Dispose(); } catch { }
        try { _concurrencyGate.Dispose(); } catch { }
    }
}
