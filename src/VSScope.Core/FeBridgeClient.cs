using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace VSScope.Core;

public static class FeBridgeClient
{
    public const string DefaultPipeName = "FlowEncode.VSBridge.v1";

    public static async Task<(bool Sent, string? Reply)> TrySendAsync(
        FeBridgeMessage message,
        string pipeName = DefaultPipeName,
        int timeoutMs = 600,
        CancellationToken ct = default)
    {
        try
        {
            using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ioCts.CancelAfter(Math.Max(timeoutMs * 4, 2500));
            using var client = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);
            var payload = JsonSerializer.Serialize(message, BridgeJsonContext.Default.FeBridgeMessage);
            using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            await writer.WriteLineAsync(payload.AsMemory(), ioCts.Token).ConfigureAwait(false);
            var reply = await reader.ReadLineAsync(ioCts.Token).ConfigureAwait(false);
            return (true, reply);
        }
        catch
        {
            return (false, null);
        }
    }
}
