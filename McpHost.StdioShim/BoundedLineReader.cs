namespace McpHost.StdioShim;

// Byte limits apply before decoding or allocating a JSON document. Streams remain caller-owned.
internal sealed class BoundedLineReader(Stream stream, int maximum)
{
    private readonly byte[] _buffer = new byte[8192];
    private int _position;
    private int _length;
    private bool _skipLf;

    public async ValueTask<byte[]?> ReadAsync(CancellationToken token)
    {
        using var line = new MemoryStream();
        while (true)
        {
            if (_position == _length)
            {
                _length = await stream.ReadAsync(_buffer, token);
                _position = 0;
                if (_length == 0) return line.Length == 0 ? null : line.ToArray();
            }
            byte value = _buffer[_position++];
            if (_skipLf)
            {
                _skipLf = false;
                if (value == 10) continue;
            }
            if (value is 10 or 13)
            {
                _skipLf = value == 13;
                return line.ToArray();
            }
            if (line.Length == maximum) throw new BridgeException("Message size limit exceeded.", -32600);
            line.WriteByte(value);
        }
    }
}

internal sealed class BridgeException(string safeMessage, int code = -32000) : Exception(safeMessage)
{
    public int Code { get; } = code;
}
