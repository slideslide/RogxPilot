using System.Text.Json;

internal static class PipeProtocol
{
    public static async Task WriteMessageAsync(Stream pipe, object message, CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(message);
        byte[] frame = new byte[json.Length + 1];
        Buffer.BlockCopy(json, 0, frame, 0, json.Length);
        frame[^1] = (byte)'\n';
        await pipe.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
    }
}
