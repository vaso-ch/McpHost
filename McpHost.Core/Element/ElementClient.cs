using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace McpHost.Core.Element;

public sealed class ElementApiException(HttpStatusCode status) : Exception("Element request failed.")
{
    public HttpStatusCode Status { get; } = status;
}

public sealed record ElementRoom(string RoomId, string Name, bool Encrypted);

public sealed class ElementClient : IDisposable
{
    private readonly ElementCredentialStore _store;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _refresh = new(1, 1);

    public ElementClient(ElementCredentialStore? store = null, HttpMessageHandler? handler = null)
    {
        _store = store ?? new ElementCredentialStore();
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false },
            disposeHandler: true) { Timeout = TimeSpan.FromSeconds(25) };
    }

    public static bool ValidHomeserver(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        uri.AbsolutePath is "/" or "" && uri.Host.Length > 0;

    public ElementCredentials? Credentials => _store.Load();

    public async Task ProbeAsync(string homeserver, CancellationToken token = default)
    {
        if (!ValidHomeserver(homeserver)) throw new ArgumentException("HTTPS homeserver required.");
        using var response = await _http.GetAsync(Endpoint(homeserver, "/_matrix/client/versions"), token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new ElementApiException(response.StatusCode);
    }

    public async Task<string?> DiscoverHomeserverAsync(string serverName, CancellationToken token = default)
    {
        if (!ValidHomeserver(serverName)) throw new ArgumentException("HTTPS server name required.");
        using var response = await _http.GetAsync(Endpoint(serverName, "/.well-known/matrix/client"), token)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) throw new ElementApiException(response.StatusCode);
        using var json = await ReadJsonAsync(response, token).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("m.homeserver", out var server) ||
            !server.TryGetProperty("base_url", out var url) ||
            url.ValueKind != JsonValueKind.String || !ValidHomeserver(url.GetString()))
            throw new InvalidDataException("Invalid Matrix homeserver discovery response.");
        var discovered = url.GetString()!.TrimEnd('/');
        await ProbeAsync(discovered, token).ConfigureAwait(false);
        return discovered;
    }

    public async Task<bool> SupportsSsoAsync(string homeserver, CancellationToken token = default)
    {
        await ProbeAsync(homeserver, token).ConfigureAwait(false);
        using var response = await _http.GetAsync(Endpoint(homeserver, "/_matrix/client/v3/login"), token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new ElementApiException(response.StatusCode);
        using var json = await ReadJsonAsync(response, token).ConfigureAwait(false);
        return json.RootElement.TryGetProperty("flows", out var flows) &&
            flows.ValueKind == JsonValueKind.Array && flows.EnumerateArray().Any(flow =>
                flow.TryGetProperty("type", out var type) && type.GetString() == "m.login.sso");
    }

    public static Uri SsoRedirect(string homeserver, Uri callback)
    {
        if (!ValidHomeserver(homeserver) || callback.Scheme != Uri.UriSchemeHttp ||
            callback.Host != "127.0.0.1") throw new ArgumentException("Invalid SSO redirect.");
        return Endpoint(homeserver,
            "/_matrix/client/v3/login/sso/redirect?redirectUrl=" + Uri.EscapeDataString(callback.ToString()));
    }

    public async Task<ElementCredentials> LoginWithTokenAsync(string homeserver, string loginToken,
        CancellationToken token = default)
    {
        if (!ValidHomeserver(homeserver) || string.IsNullOrWhiteSpace(loginToken) || loginToken.Length > 8192)
            throw new ArgumentException("Invalid Element login.");
        var body = JsonSerializer.Serialize(new { type = "m.login.token", token = loginToken,
            refresh_token = true, initial_device_display_name = "McpHost" });
        using var response = await _http.PostAsync(Endpoint(homeserver, "/_matrix/client/v3/login"),
            new StringContent(body, Encoding.UTF8, "application/json"), token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new ElementApiException(response.StatusCode);
        using var json = await ReadJsonAsync(response, token).ConfigureAwait(false);
        var root = json.RootElement;
        var result = new ElementCredentials(homeserver.TrimEnd('/'),
            root.GetProperty("user_id").GetString() ?? "",
            root.GetProperty("device_id").GetString() ?? "",
            root.GetProperty("access_token").GetString() ?? "",
            root.TryGetProperty("refresh_token", out var refresh) ? refresh.GetString() : null);
        _store.Save(result);
        return result;
    }

    public async Task<ElementCredentials> ImportTokenAsync(string homeserver, string accessToken,
        CancellationToken token = default)
    {
        if (!ValidHomeserver(homeserver) || string.IsNullOrWhiteSpace(accessToken) || accessToken.Length > 8192)
            throw new ArgumentException("Invalid Element token.");
        using var response = await SendAsync(homeserver, accessToken, HttpMethod.Get,
            "/_matrix/client/v3/account/whoami", null, token).ConfigureAwait(false);
        using var json = await ReadJsonAsync(response, token).ConfigureAwait(false);
        var root = json.RootElement;
        var result = new ElementCredentials(homeserver.TrimEnd('/'),
            root.GetProperty("user_id").GetString() ?? "",
            root.TryGetProperty("device_id", out var device) ? device.GetString() ?? "" : "",
            accessToken, null);
        _store.Save(result);
        return result;
    }

    public async Task<IReadOnlyList<ElementRoom>> ListRoomsAsync(CancellationToken token = default)
    {
        using var response = await SendAuthenticatedAsync(HttpMethod.Get,
            "/_matrix/client/v3/joined_rooms", token).ConfigureAwait(false);
        using var json = await ReadJsonAsync(response, token).ConfigureAwait(false);
        var ids = json.RootElement.GetProperty("joined_rooms").EnumerateArray()
            .Select(item => item.GetString() ?? "").Where(id => id.StartsWith('!')).ToArray();
        var result = new List<ElementRoom>(ids.Length);
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            var name = id;
            var encrypted = false;
            try
            {
                using var nameResponse = await SendAuthenticatedAsync(HttpMethod.Get,
                    "/_matrix/client/v3/rooms/" + Uri.EscapeDataString(id) + "/state/m.room.name/", token)
                    .ConfigureAwait(false);
                using var nameJson = await ReadJsonAsync(nameResponse, token).ConfigureAwait(false);
                if (nameJson.RootElement.TryGetProperty("name", out var title)) name = title.GetString() ?? id;
            }
            catch (ElementApiException ex) when (ex.Status == HttpStatusCode.NotFound) { }
            try
            {
                using var encryptionResponse = await SendAuthenticatedAsync(HttpMethod.Get,
                    "/_matrix/client/v3/rooms/" + Uri.EscapeDataString(id) + "/state/m.room.encryption/", token)
                    .ConfigureAwait(false);
                encrypted = encryptionResponse.IsSuccessStatusCode;
            }
            catch (ElementApiException ex) when (ex.Status == HttpStatusCode.NotFound) { }
            result.Add(new(id, name, encrypted));
        }
        return result;
    }

    public async Task<bool> VerifyAsync(CancellationToken token = default)
    {
        var expected = _store.Load() ?? throw new ElementApiException(HttpStatusCode.Unauthorized);
        using var response = await SendAuthenticatedAsync(HttpMethod.Get,
            "/_matrix/client/v3/account/whoami", token).ConfigureAwait(false);
        using var json = await ReadJsonAsync(response, token).ConfigureAwait(false);
        return json.RootElement.TryGetProperty("user_id", out var user) &&
            user.GetString() == expected.UserId;
    }

    public async Task<JsonElement> GetHistoryAsync(string roomId, string? from, int limit,
        CancellationToken token = default)
    {
        var path = "/_matrix/client/v3/rooms/" + Uri.EscapeDataString(roomId) +
            "/messages?dir=b&limit=" + limit.ToString(System.Globalization.CultureInfo.InvariantCulture) +
            (from is null ? "" : "&from=" + Uri.EscapeDataString(from));
        using var response = await SendAuthenticatedAsync(HttpMethod.Get, path, token).ConfigureAwait(false);
        using var json = await ReadJsonAsync(response, token).ConfigureAwait(false);
        return json.RootElement.Clone();
    }

    public async Task<JsonElement> GetEventAsync(string roomId, string eventId,
        CancellationToken token = default)
    {
        var path = "/_matrix/client/v3/rooms/" + Uri.EscapeDataString(roomId) +
            "/event/" + Uri.EscapeDataString(eventId);
        using var response = await SendAuthenticatedAsync(HttpMethod.Get, path, token).ConfigureAwait(false);
        using var json = await ReadJsonAsync(response, token).ConfigureAwait(false);
        return json.RootElement.Clone();
    }

    public async Task LogoutAsync(CancellationToken token = default)
    {
        if (_store.Load() is not null)
            using (await SendAuthenticatedAsync(HttpMethod.Post, "/_matrix/client/v3/logout", token,
                "{}").ConfigureAwait(false)) { }
        _store.Clear();
    }

    private async Task<HttpResponseMessage> SendAuthenticatedAsync(HttpMethod method, string path,
        CancellationToken token, string? body = null)
    {
        var credential = _store.Load() ?? throw new ElementApiException(HttpStatusCode.Unauthorized);
        var previousAccessToken = credential.AccessToken;
        try
        {
            return await SendAsync(credential.Homeserver, credential.AccessToken, method, path, body, token)
                .ConfigureAwait(false);
        }
        catch (ElementApiException ex) when (ex.Status == HttpStatusCode.Unauthorized &&
            credential.RefreshToken is not null) { }
        await _refresh.WaitAsync(token).ConfigureAwait(false);
        try
        {
            credential = _store.Load() ?? throw new ElementApiException(HttpStatusCode.Unauthorized);
            if (credential.AccessToken != previousAccessToken)
                return await SendAsync(credential.Homeserver, credential.AccessToken, method, path, body, token)
                    .ConfigureAwait(false);
            if (credential.RefreshToken is null) throw new ElementApiException(HttpStatusCode.Unauthorized);
            var refreshBody = JsonSerializer.Serialize(new { refresh_token = credential.RefreshToken });
            using var refreshed = await _http.PostAsync(Endpoint(credential.Homeserver,
                "/_matrix/client/v3/refresh"), new StringContent(refreshBody, Encoding.UTF8, "application/json"),
                token).ConfigureAwait(false);
            if (!refreshed.IsSuccessStatusCode) throw new ElementApiException(refreshed.StatusCode);
            using var json = await ReadJsonAsync(refreshed, token).ConfigureAwait(false);
            credential = credential with
            {
                AccessToken = json.RootElement.GetProperty("access_token").GetString() ?? "",
                RefreshToken = json.RootElement.TryGetProperty("refresh_token", out var next)
                    ? next.GetString() : credential.RefreshToken
            };
            _store.Save(credential);
        }
        finally { _refresh.Release(); }
        return await SendAsync(credential.Homeserver, credential.AccessToken, method, path, body, token)
            .ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(string homeserver, string accessToken,
        HttpMethod method, string path, string? body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, Endpoint(homeserver, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;
        var status = response.StatusCode;
        response.Dispose();
        throw new ElementApiException(status);
    }

    private static Uri Endpoint(string homeserver, string path) => new(homeserver.TrimEnd('/') + path);
    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken token)
    {
        const int maximum = 4 * 1024 * 1024;
        if (response.Content.Headers.ContentLength > maximum) throw new IOException("Element response exceeds limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var block = new byte[32 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(block, token).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > maximum) throw new IOException("Element response exceeds limit.");
            buffer.Write(block, 0, read);
        }
        buffer.Position = 0;
        return await JsonDocument.ParseAsync(buffer, new JsonDocumentOptions { MaxDepth = 32 }, token)
            .ConfigureAwait(false);
    }
    public void Dispose() { _http.Dispose(); _refresh.Dispose(); }
}
