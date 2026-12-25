using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace VSScope.Core;

public static class InstanceBridge
{
    public const string DefaultPipeName = "VSScope.Instance.v1";

    public static async Task<bool> TryForwardToExistingInstanceAsync(
        CliRequest request,
        string pipeName = DefaultPipeName,
        int timeoutMs = 150,
        CancellationToken ct = default)
    {
        try
        {
            using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ioCts.CancelAfter(Math.Max(timeoutMs * 4, 1500));
            using var client = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);
            var payload = JsonSerializer.Serialize(request, BridgeJsonContext.Default.CliRequest);
            using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            await writer.WriteLineAsync(payload.AsMemory(), ioCts.Token).ConfigureAwait(false);
            var ack = await reader.ReadLineAsync(ioCts.Token).ConfigureAwait(false);
            return string.Equals(ack, "ok", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }
}

public sealed class InstanceBridgeServer : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private int _disposed;

    public event Action<CliRequest>? RequestReceived;
    public Func<CliRequest, Task>? RequestHandler { get; set; }

    public InstanceBridgeServer(string pipeName = InstanceBridge.DefaultPipeName)
    {
        _pipeName = pipeName;
    }

    public void Start()
    {
        if (_loop is not null || Volatile.Read(ref _disposed) != 0) return;
        _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        var consecutiveErrors = 0;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 4,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                consecutiveErrors = 0;

                var connected = server;
                server = null;
                _ = HandleClientAsync(connected, ct);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch
            {
                server?.Dispose();
                if (++consecutiveErrors >= 10)
                {
                    break;
                }
                try { await Task.Delay(100, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        using (server)
        {
            try
            {
                using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                ioCts.CancelAfter(TimeSpan.FromSeconds(5));
                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                var line = await reader.ReadLineAsync(ioCts.Token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(line))
                {
                    var req = JsonSerializer.Deserialize(line, BridgeJsonContext.Default.CliRequest);
                    if (req is not null)
                    {
                        if (RequestHandler is { } handler)
                        {
                            try
                            {
                                await handler(req).WaitAsync(TimeSpan.FromMilliseconds(800), ioCts.Token).ConfigureAwait(false);
                            }
                            catch { }
                        }
                        try { RequestReceived?.Invoke(req); } catch { }
                    }
                }
                await writer.WriteLineAsync("ok".AsMemory(), ioCts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); } catch { }
            _loop = null;
        }
        _cts.Dispose();
    }
}
