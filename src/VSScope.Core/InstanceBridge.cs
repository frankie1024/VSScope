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
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);
            var payload = JsonSerializer.Serialize(request, BridgeJsonContext.Default.CliRequest);
            using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            await writer.WriteLineAsync(payload.AsMemory(), ct).ConfigureAwait(false);
            var ack = await reader.ReadLineAsync(ct).ConfigureAwait(false);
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

    public event Action<CliRequest>? RequestReceived;

    public InstanceBridgeServer(string pipeName = InstanceBridge.DefaultPipeName)
    {
        _pipeName = pipeName;
    }

    public void Start()
    {
        if (_loop is not null) return;
        _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 4,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(line))
                {
                    var req = JsonSerializer.Deserialize(line, BridgeJsonContext.Default.CliRequest);
                    if (req is not null)
                    {
                        RequestReceived?.Invoke(req);
                    }
                }
                await writer.WriteLineAsync("ok".AsMemory(), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Transient pipe error; wait briefly before accepting again unless cancelled.
                try { await Task.Delay(100, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); } catch { }
            _loop = null;
        }
        _cts.Dispose();
    }
}
