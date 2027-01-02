using McpHost.Core.Diagnostics;
using McpHost;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;
using McpHost.Core.Element;

if (args.FirstOrDefault() == "--telegram-adapter") return await TelegramLocalAdapter.RunAsync(args);

// Only a settings directory can be supplied in host mode. Never echo untrusted CLI arguments.
string? configPath = null;
DiagnosticsHub diagnostics = new(null);
if (args.Length != 0)
{
    if (args.Length != 2 || args[0] != "--config-path" || string.IsNullOrWhiteSpace(args[1]) || args[1].StartsWith("--", StringComparison.Ordinal))
    {
        WriteDiagnostic("Usage: McpHost [--config-path <settings-directory>]. Secret arguments are not accepted.");
        return 2;
    }
    configPath = args[1];
}

var store = new SettingsStore(configPath);
diagnostics = store.Diagnostics;
var settings = new SettingsService(store);
var result = settings.Reload();
if (!result.Success)
{
    WriteDiagnostic($"Settings could not be loaded: {result.Error}. Reconfigure through local app settings.");
    return 1;
}
if (!settings.CanStartListener)
{
    WriteDiagnostic("An application API key is required. Listener startup is disabled.");
    return 1;
}
ConfigurationInstance? instance;
try { instance = ConfigurationInstance.TryAcquire(store.DirectoryPath!); }
catch (Exception)
{
    WriteDiagnostic("The configuration instance lock could not be acquired.");
    return 1;
}
if (instance is null)
{
    WriteDiagnostic("Another host instance already owns this settings configuration.");
    return 1;
}
using var ownership = instance;
await using var telegram = new TelegramSessionManager(new TelegramStore());
var bot = new TelegramBotManager(new TelegramBotTokenStore(), telegram.ApiGate,
    tokenSlot: () => settings.Current.Configuration.TelegramBot?.TokenSlot ?? "");
await using var registry = new ModuleRegistry(settings, [new(new DemoReadModule(), flags => flags.Demo),
    new(new TelegramUserModule(telegram, () => settings.Capture().Settings.Configuration.TelegramReadAllowlist,
        () => settings.Capture().Settings.Configuration.TelegramWriteAllowlist,
        () => settings.Capture().Settings.Configuration.Modules.WriteEnabled,
        catalogClients: () => settings.Current.Configuration.TelegramDialogCatalogClients,
        catalogKeys: () => settings.Current.Configuration.TelegramDialogCatalogKeyIds,
        watches: new TelegramWatchService(settings, telegram), storageSettings: settings), flags => flags.TelegramUser),
    new(new TelegramBotModule(bot, () => settings.Current.Configuration, settings), flags => flags.TelegramBot),
    new(new ElementUserModule(new ElementClient(), () => settings.Capture().Settings.Configuration),
        flags => flags.ElementUser),
    new(new OutlookModule(), flags => flags.Office),
    new(new ExcelModule(), flags => flags.Excel),
    new(new WordModule(), flags => flags.Word),
    new(new VideoModule(settings), flags => flags.Video)]);
try
{
    await using var app = McpGateway.Build(settings, registry, telegram);
    await app.RunAsync();
    return 0;
}
catch (IOException)
{
    WriteDiagnostic("The configured loopback port is occupied or unavailable. No alternate port was selected.");
    return 1;
}
catch (Exception)
{
    WriteDiagnostic("HTTP listener could not run on the configured loopback port. Check port availability and local settings.");
    return 1;
}

void WriteDiagnostic(string message) => diagnostics.Stderr(Console.Error, message, DiagnosticCode.StartupFailure);
