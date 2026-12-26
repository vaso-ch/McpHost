using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Element;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using Xunit;

namespace McpHost.Tests;

public sealed class ElementTests
{
    [Fact]
    public void Room_permissions_require_exact_unique_matrix_ids()
    {
        var valid = new AppSettings { Configuration = new AppConfiguration
        {
            ElementIdentity = "https://matrix.example.org|@alice:example.org",
            ElementReadAllowlist = [new("!one:example.org")],
            ElementWriteAllowlist = [new("!one:example.org")]
        } };
        Assert.Equal(SettingsError.None, SettingsValidation.Validate(valid));
        Assert.Equal(SettingsError.InvalidConfiguration, SettingsValidation.Validate(valid with
        { Configuration = valid.Configuration with
            { ElementReadAllowlist = [new("!one:example.org"), new("!one:example.org")] } }));
        Assert.Equal(SettingsError.InvalidConfiguration, SettingsValidation.Validate(valid with
        { Configuration = valid.Configuration with { ElementReadAllowlist = [new("#alias:example.org")] } }));
    }

    [Fact]
    public async Task Sso_login_token_is_exchanged_and_protected_locally()
    {
        var directory = Path.Combine(Path.GetTempPath(), "mcp-element-sso-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ElementCredentialStore(directory, new XorProtector());
            using var client = new ElementClient(store, new MatrixHandler());
            Assert.Equal("https://matrix.example.org",
                await client.DiscoverHomeserverAsync("https://corp.example.org"));
            Assert.True(await client.SupportsSsoAsync("https://matrix.example.org"));
            var account = await client.LoginWithTokenAsync("https://matrix.example.org", "one-time-login-token");
            Assert.Equal("@alice:example.org", account.UserId);
            Assert.Equal(account.Identity, store.Load()!.Identity);
            Assert.DoesNotContain("new-access-token",
                Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(directory, "session.dpapi"))));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task Sso_callback_receives_browser_token_on_reserved_loopback_port()
    {
        using var callback = new ElementSsoCallback();
        using var client = new HttpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var receiving = callback.WaitForTokenAsync(timeout.Token);
        using var wrong = await client.GetAsync(
            new Uri($"http://127.0.0.1:{callback.RedirectUri.Port}/element-callback/?state=wrong&loginToken=bad"),
            timeout.Token);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        var valid = new Uri(callback.RedirectUri + "&loginToken=one-time-login-token");
        using var accepted = await client.GetAsync(valid, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.DoesNotContain("one-time-login-token", await accepted.Content.ReadAsStringAsync(timeout.Token));
        Assert.Equal("one-time-login-token", await receiving);
        await Assert.ThrowsAsync<InvalidOperationException>(() => callback.WaitForTokenAsync(timeout.Token));
    }

    [Fact]
    public async Task Selected_room_reads_are_scoped_and_encrypted_room_fails_closed()
    {
        var directory = Path.Combine(Path.GetTempPath(), "mcp-element-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ElementCredentialStore(directory, new XorProtector());
            var credentials = new ElementCredentials("https://matrix.example.org", "@alice:example.org",
                "DEVICE1", "synthetic-secret-token", null);
            store.Save(credentials);
            Assert.DoesNotContain(credentials.AccessToken,
                Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(directory, "session.dpapi"))));
            var policy = new AppConfiguration
            {
                ElementIdentity = credentials.Identity,
                ElementReadAllowlist = [new("!clear:example.org"), new("!encrypted:example.org")]
            };
            var client = new ElementClient(store, new MatrixHandler());
            await using var module = new ElementUserModule(client, () => policy);
            foreach (var tool in module.Tools)
            {
                using var inputSchema = JsonDocument.Parse(tool.InputSchema);
                using var outputSchema = JsonDocument.Parse(tool.OutputSchema);
                Assert.Equal("object", inputSchema.RootElement.GetProperty("type").GetString());
                Assert.Equal("object", outputSchema.RootElement.GetProperty("type").GetString());
            }
            using (var historySchema = JsonDocument.Parse(module.Tools.Single(tool =>
                tool.Name == ElementUserModule.HistoryTool).OutputSchema))
                Assert.True(historySchema.RootElement.GetProperty("properties").GetProperty("messages")
                    .GetProperty("items").GetProperty("properties").TryGetProperty("msgtype", out _));
            await module.StartAsync(CancellationToken.None);
            var context = new ModuleExecutionContext("reader", "call", DateTimeOffset.UtcNow.AddMinutes(1),
                CancellationToken.None, 1, CallerRole.Client,
                [new(ElementUserModule.ModuleId, ToolAccess.Read)], new(10, 100, 65536));
            var rooms = await module.ExecuteAsync(ElementUserModule.ListRoomsTool, Parse("{}"), context);
            Assert.Null(rooms.Error);
            Assert.Equal(2, rooms.Data!.Value.GetProperty("rooms").GetArrayLength());
            var history = await module.ExecuteAsync(ElementUserModule.HistoryTool,
                Parse("""{"room_id":"!clear:example.org","limit":1}"""), context);
            Assert.Null(history.Error);
            Assert.Equal("Hello", history.Data!.Value.GetProperty("messages")[0].GetProperty("text").GetString());
            Assert.Equal("m.text", history.Data.Value.GetProperty("messages")[0].GetProperty("msgtype").GetString());
            var cursor = history.Data.Value.GetProperty("next_cursor").GetString();
            Assert.NotNull(cursor);
            var otherCaller = context with { ClientId = "other-reader" };
            Assert.Equal(ToolErrorCode.FORBIDDEN, (await module.ExecuteAsync(ElementUserModule.HistoryTool,
                JsonSerializer.SerializeToElement(new { room_id = "!clear:example.org", cursor }), otherCaller)).Error!.Code);
            var redacted = await module.ExecuteAsync(ElementUserModule.GetEventTool,
                Parse("""{"room_id":"!clear:example.org","event_id":"$redacted"}"""), context);
            Assert.Null(redacted.Error);
            Assert.True(redacted.Data!.Value.GetProperty("redacted").GetBoolean());
            Assert.Equal("", redacted.Data.Value.GetProperty("text").GetString());
            var edited = await module.ExecuteAsync(ElementUserModule.GetEventTool,
                Parse("""{"room_id":"!clear:example.org","event_id":"$edited"}"""), context);
            Assert.Null(edited.Error);
            Assert.True(edited.Data!.Value.GetProperty("edited").GetBoolean());
            Assert.Equal("Updated", edited.Data.Value.GetProperty("text").GetString());
            Assert.Equal(ToolErrorCode.FORBIDDEN, (await module.ExecuteAsync(ElementUserModule.HistoryTool,
                Parse("""{"room_id":"!hidden:example.org"}"""), context)).Error!.Code);
            Assert.Equal(ToolErrorCode.ENCRYPTED_UNAVAILABLE,
                (await module.ExecuteAsync(ElementUserModule.HistoryTool,
                    Parse("""{"room_id":"!encrypted:example.org"}"""), context)).Error!.Code);
            policy = policy with { ElementReadAllowlist = [] };
            Assert.Equal(ToolErrorCode.FORBIDDEN, (await module.ExecuteAsync(ElementUserModule.HistoryTool,
                Parse("""{"room_id":"!clear:example.org"}"""), context)).Error!.Code);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    private static JsonElement Parse(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private sealed class XorProtector : ISecretProtector
    {
        public byte[] Protect(byte[] plaintext) => plaintext.Select(value => (byte)(value ^ 0xA5)).ToArray();
        public byte[] Unprotect(byte[] ciphertext) => Protect(ciphertext);
    }

    private sealed class MatrixHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            var response = path switch
            {
                "/_matrix/client/versions" => Json("""{"versions":["v1.1"]}"""),
                "/.well-known/matrix/client" =>
                    Json("""{"m.homeserver":{"base_url":"https://matrix.example.org"}}"""),
                "/_matrix/client/v3/login" when request.Method == HttpMethod.Get =>
                    Json("""{"flows":[{"type":"m.login.sso"}]}"""),
                "/_matrix/client/v3/login" when request.Method == HttpMethod.Post =>
                    Json("""{"user_id":"@alice:example.org","device_id":"DEVICE1","access_token":"new-access-token","refresh_token":"refresh-token"}"""),
                "/_matrix/client/v3/joined_rooms" => Json("""{"joined_rooms":["!clear:example.org","!encrypted:example.org","!hidden:example.org"]}"""),
                var value when value.EndsWith("/state/m.room.name/", StringComparison.Ordinal) => Json("""{"name":"Room"}"""),
                var value when value.Contains("!encrypted", StringComparison.Ordinal) &&
                    value.EndsWith("/state/m.room.encryption/", StringComparison.Ordinal) => Json("""{"algorithm":"m.megolm.v1.aes-sha2"}"""),
                var value when value.EndsWith("/state/m.room.encryption/", StringComparison.Ordinal) => new(HttpStatusCode.NotFound),
                var value when value.EndsWith("/messages", StringComparison.Ordinal) => Json("""{"chunk":[{"event_id":"$one","room_id":"!clear:example.org","sender":"@bob:example.org","origin_server_ts":1790000000000,"type":"m.room.message","content":{"msgtype":"m.text","body":"Hello"}}],"end":"token-1"}"""),
                var value when value.EndsWith("/event/$redacted", StringComparison.Ordinal) =>
                    Json("""{"event_id":"$redacted","room_id":"!clear:example.org","sender":"@bob:example.org","origin_server_ts":1790000000000,"type":"m.room.message","content":{"msgtype":"m.text","body":"Should be hidden"},"unsigned":{"redacted_because":{"type":"m.room.redaction"}}}"""),
                var value when value.EndsWith("/event/$edited", StringComparison.Ordinal) =>
                    Json("""{"event_id":"$edited","room_id":"!clear:example.org","sender":"@bob:example.org","origin_server_ts":1790000000000,"type":"m.room.message","content":{"msgtype":"m.text","body":"Stale"},"unsigned":{"m.relations":{"m.replace":{"room_id":"!clear:example.org","sender":"@bob:example.org","content":{"m.relates_to":{"rel_type":"m.replace","event_id":"$edited"},"m.new_content":{"msgtype":"m.text","body":"Updated"}}}}}}"""),
                _ => new(HttpStatusCode.NotFound)
            };
            return Task.FromResult(response);
        }
        private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK)
        { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    }
}
