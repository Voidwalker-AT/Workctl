using System.IO.Pipes;
using System.Runtime.Versioning;

namespace WorkCtlNext.Ipc;

/// <summary>
/// Local-only Windows Named Pipe client for WorkCtl live command control.
/// Strictly connects to local "." server with PipeOptions.CurrentUserOnly.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WorkCtlIpcClient
{
    public const int DefaultConnectTimeoutMs = 2000;

    public async Task<IpcResponseEnvelope> SendAsync(
        string pipeName,
        IpcRequestEnvelope request,
        int connectTimeoutMs = DefaultConnectTimeoutMs,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pipeName) || pipeName.Contains('\\') || pipeName.Contains('/'))
            throw new IpcProtocolException(IpcErrorCodes.InvalidRequest, "Invalid local IPC pipe name.");

        using var client = new NamedPipeClientStream(
            serverName: ".",
            pipeName: pipeName,
            direction: PipeDirection.InOut,
            options: PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectCts.CancelAfter(connectTimeoutMs);
        await client.ConnectAsync(connectCts.Token).ConfigureAwait(false);

        using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        totalCts.CancelAfter(IpcProtocol.TotalRequestDeadlineMs);

        await IpcProtocol.WriteFrameAsync(client, request, IpcProtocol.MaxRequestBytes, totalCts.Token).ConfigureAwait(false);
        byte[] respBytes = await IpcProtocol.ReadFrameBytesAsync(client, IpcProtocol.MaxResponseBytes, totalCts.Token).ConfigureAwait(false);
        return IpcProtocol.DeserializeChecked<IpcResponseEnvelope>(respBytes);
    }

    public async Task<IpcResponseEnvelope> SendRawFrameAsync(
        string pipeName,
        byte[] rawFrameWithLengthPrefix,
        int connectTimeoutMs = DefaultConnectTimeoutMs,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pipeName) || pipeName.Contains('\\') || pipeName.Contains('/'))
            throw new IpcProtocolException(IpcErrorCodes.InvalidRequest, "Invalid local IPC pipe name.");

        using var client = new NamedPipeClientStream(
            serverName: ".",
            pipeName: pipeName,
            direction: PipeDirection.InOut,
            options: PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectCts.CancelAfter(connectTimeoutMs);
        await client.ConnectAsync(connectCts.Token).ConfigureAwait(false);

        using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        totalCts.CancelAfter(IpcProtocol.TotalRequestDeadlineMs);

        await client.WriteAsync(rawFrameWithLengthPrefix, totalCts.Token).ConfigureAwait(false);
        await client.FlushAsync(totalCts.Token).ConfigureAwait(false);

        byte[] respBytes = await IpcProtocol.ReadFrameBytesAsync(client, IpcProtocol.MaxResponseBytes, totalCts.Token).ConfigureAwait(false);
        return IpcProtocol.DeserializeChecked<IpcResponseEnvelope>(respBytes);
    }
}
