using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace McpHost.Tests;

// SDK surface checks only. These do not start the host or implement the gateway.
public sealed class McpSdkSmokeTests
{
    [Fact]
    public void Initialize_uses_the_selected_protocol_profile()
    {
        const string json = """
            {"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"p1a-smoke","version":"1.0"}}
            """;
        var request = JsonSerializer.Deserialize<InitializeRequestParams>(json);
        Assert.NotNull(request);
        Assert.Equal("2025-11-25", request.ProtocolVersion);
        using var roundTrip = JsonDocument.Parse(JsonSerializer.Serialize(request));
        Assert.Equal("2025-11-25", roundTrip.RootElement.GetProperty("protocolVersion").GetString());
    }

    [Fact]
    public void Streamable_http_explicitly_selects_stateful_mode()
    {
        var options = new HttpServerTransportOptions
        {
            SessionMode = HttpServerSessionMode.Stateful
        };
        Assert.False(options.Stateless);
        var clientOptions = new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://127.0.0.1:17841/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        };
        Assert.Equal(HttpTransportMode.StreamableHttp, clientOptions.TransportMode);
        var services = new ServiceCollection();
        services.AddMcpServer().WithHttpTransport(o => o.SessionMode = options.SessionMode);
        Assert.NotEmpty(services);
        // This SDK transport implements the SSE response stream within Streamable HTTP.
        Assert.NotNull(typeof(StreamableHttpServerTransport).GetMethod("HandleGetRequestAsync"));
    }

    [Fact]
    public void Stdio_transport_types_and_registration_are_available()
    {
        var services = new ServiceCollection();
        services.AddMcpServer().WithStdioServerTransport();
        Assert.NotEmpty(services);
        Assert.True(typeof(StdioServerTransport).IsClass);
        Assert.True(typeof(StdioClientTransport).IsClass);
    }
}
