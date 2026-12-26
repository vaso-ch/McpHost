using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace McpHost;

// A separate process mode, never mounted on the MCP/admin listener.
public static class TelegramLocalAdapter
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length is not (3 or 5) || args.Length == 5 && args[3] != "--config-path" ||
            !Console.IsInputRedirected || !Console.IsOutputRedirected)
        {
            Console.Error.WriteLine("Usage with redirected stdin/stdout: McpHost --telegram-adapter CLIENT AGENT [--config-path DIRECTORY]");
            return 2;
        }
        try
        {
            var store = new SettingsStore(args.Length == 5 ? args[4] : null);
            var root = store.DirectoryPath!;
            var settings = store.Load().Settings!;
            var target = settings.Configuration.TelegramWatchReceivers.Single(r => !r.IsGrok && r.ClientId == args[1] && r.AgentId == args[2]);
            using var certificate = TelegramAdapterInbox.Certificate(root, target.ClientId, target.AgentId, false);
            if (!string.Equals(target.CertificateSha256, certificate.GetCertHashString(HashAlgorithmName.SHA256),
                StringComparison.OrdinalIgnoreCase)) return 2;
            using var inbox = new TelegramAdapterInbox(root, target.ClientId, target.AgentId);
            var secret = target.OpenSecret(settings.Keys);
            await using var app = Build(target.Port, certificate, inbox, () =>
            {
                var current = store.Load().Settings;
                return current is not null && current.Configuration.TelegramWatchReceivers.Any(r =>
                    r.ClientId == target.ClientId && r.AgentId == target.AgentId && r.Port == target.Port &&
                    r.CertificateSha256 == target.CertificateSha256 && r.ProtectedSecret == target.ProtectedSecret) &&
                    !current.Keys.Any(k => k.Secret.Matches(secret.Reveal())) ? secret : null;
            });
            await app.StartAsync().ConfigureAwait(false);
            try
            {
                using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
                await using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
                await inbox.ForwardAsync(input, output, app.Lifetime.ApplicationStopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (app.Lifetime.ApplicationStopping.IsCancellationRequested) { }
            finally { await app.StopAsync().ConfigureAwait(false); }
            return 0;
        }
        catch (Exception)
        {
            Console.Error.WriteLine("Telegram adapter unavailable. Check the profile, local certificate, port and bot acknowledgement.");
            return 1;
        }
    }

    public static WebApplication Build(int port, X509Certificate2 certificate, TelegramAdapterInbox inbox,
        Func<SecretValue?> credential)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.Services.AddRouting();
        builder.WebHost.UseKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = 8192;
            options.Listen(IPAddress.Loopback, port, listen => listen.UseHttps(certificate));
        });
        var app = builder.Build();
        app.MapPost("/v1/telegram/events", async (HttpContext http) =>
        {
            var key = credential();
            if (key is null) return Results.StatusCode(503);
            var auth = http.Request.Headers.Authorization.ToString();
            if (!auth.StartsWith("Bearer ", StringComparison.Ordinal) || !key.Matches(auth[7..]))
                return Results.Unauthorized();
            if (!http.Request.HasJsonContentType()) return Results.BadRequest();
            try
            {
                var data = await http.Request.ReadFromJsonAsync<TelegramWatchEvent>(TelegramWatchEvent.Json, http.RequestAborted);
                if (data is null || !inbox.Accept(data, http.Request.Headers["Idempotency-Key"].ToString()))
                    return Results.BadRequest();
                return Results.Json(new TelegramWatchAck(data.EventId, true), TelegramWatchEvent.Json);
            }
            catch (JsonException) { return Results.BadRequest(); }
            catch (IOException) { return Results.StatusCode(503); }
        });
        return app;
    }
}
