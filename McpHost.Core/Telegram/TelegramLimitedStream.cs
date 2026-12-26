namespace McpHost.Core.Telegram;

public sealed class TelegramMediaUnavailableException : Exception;
public sealed class TelegramMediaTooLargeException : Exception;

// WTelegram writes each downloaded chunk to this stream. Refuse a chunk before it
// can make the temporary file exceed the configured limit.
internal sealed class TelegramLimitedStream(Stream destination, long maxBytes, CancellationToken cancellationToken) : Stream
{
    public long BytesWritten { get; private set; }
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => BytesWritten;
    public override long Position { get => BytesWritten; set => throw new NotSupportedException(); }
    public override void Flush() => destination.Flush();
    public override Task FlushAsync(CancellationToken token) => destination.FlushAsync(token);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Check(count);
        destination.Write(buffer, offset, count);
        BytesWritten += count;
    }
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Check(buffer.Length);
        destination.Write(buffer);
        BytesWritten += buffer.Length;
    }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        token.ThrowIfCancellationRequested();
        Check(buffer.Length);
        await destination.WriteAsync(buffer, token).ConfigureAwait(false);
        BytesWritten += buffer.Length;
    }
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token)
        => WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
    private void Check(int count)
    {
        if (count > maxBytes - BytesWritten) throw new TelegramMediaTooLargeException();
    }
    protected override void Dispose(bool disposing) { /* The caller owns the destination stream. */ }
}
