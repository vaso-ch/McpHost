using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace McpHost.Core.Element;

/// <summary>One-use loopback receiver for Matrix SSO login tokens.</summary>
public sealed class ElementSsoCallback : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly string _state = RandomNumberGenerator.GetHexString(32);
    private bool _used;

    public Uri RedirectUri { get; }

    public ElementSsoCallback()
    {
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        RedirectUri = new($"http://127.0.0.1:{port}/element-callback/?state={_state}");
    }

    public async Task<string> WaitForTokenAsync(CancellationToken cancellationToken)
    {
        if (_used) throw new InvalidOperationException("SSO callback already consumed.");
        _used = true;
        for (var attempt = 0; attempt < 16; attempt++)
        {
            using var socket = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            await using var stream = socket.GetStream();
            var header = await ReadHeaderAsync(stream, cancellationToken).ConfigureAwait(false);
            var token = ParseToken(header, _state, RedirectUri.Port);
            try { await ReplyAsync(stream, token is null ? 400 : 200, cancellationToken).ConfigureAwait(false); }
            catch (IOException) { } // Browser may close after sending the callback.
            if (token is not null) return token;
        }
        throw new InvalidOperationException("SSO callback was not accepted.");
    }

    private static async Task<string?> ReadHeaderAsync(NetworkStream stream, CancellationToken token)
    {
        var bytes = new byte[12288];
        var length = 0;
        while (length < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(length, bytes.Length - length), token)
                .ConfigureAwait(false);
            if (read == 0) return null;
            length += read;
            if (length >= 4 && bytes.AsSpan(0, length).IndexOf("\r\n\r\n"u8) >= 0)
                return Encoding.ASCII.GetString(bytes, 0, length);
        }
        return null;
    }

    private static string? ParseToken(string? header, string state, int port)
    {
        if (header is null) return null;
        var firstLine = header.Split("\r\n", 2, StringSplitOptions.None)[0];
        if (!firstLine.StartsWith("GET /element-callback/?", StringComparison.Ordinal) ||
            !firstLine.EndsWith(" HTTP/1.1", StringComparison.Ordinal)) return null;
        var target = firstLine[4..^9];
        if (!Uri.TryCreate($"http://127.0.0.1:{port}{target}", UriKind.Absolute, out var uri) ||
            uri.AbsolutePath != "/element-callback/") return null;
        string? receivedState = null, loginToken = null;
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            var key = Uri.UnescapeDataString(parts[0]);
            var value = parts.Length == 2 ? Uri.UnescapeDataString(parts[1].Replace('+', ' ')) : "";
            if (key == "state")
            {
                if (receivedState is not null) return null;
                receivedState = value;
            }
            else if (key == "loginToken")
            {
                if (loginToken is not null) return null;
                loginToken = value;
            }
        }
        if (receivedState is null || receivedState.Length != state.Length ||
            loginToken is null || loginToken.Length is < 1 or > 8192)
            return null;
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(state),
            Encoding.ASCII.GetBytes(receivedState)) ? loginToken : null;
    }

    private static async Task ReplyAsync(NetworkStream stream, int code, CancellationToken token)
    {
        var body = code == 200 ? "Matrix login received. Return to McpHost." : "Matrix login callback rejected.";
        var payload = Encoding.UTF8.GetBytes(body);
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {(code == 200 ? "OK" : "Bad Request")}\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\nCache-Control: no-store\r\n" +
            "Referrer-Policy: no-referrer\r\nContent-Security-Policy: default-src 'none'\r\n" +
            $"Content-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(payload, token).ConfigureAwait(false);
    }

    public void Dispose() => _listener.Stop();
}
