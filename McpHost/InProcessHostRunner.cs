using McpHost.Core.HostControl;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;
using McpHost.Core.Element;

namespace McpHost;

/// <summary>Runs the MCP listener in the tray process so UI and tools use one Telegram session.</summary>
public sealed class InProcessHostRunner(TelegramSessionManager telegram) : IHostProcessRunner
{
    public Func<VideoModule.SendRequest,CancellationToken,Task<bool>>? ConfirmVideoSend { get; init; }
    public IHostProcess Start(string? configurationDirectory) => new RunningHost(telegram, configurationDirectory, ConfirmVideoSend);

    private sealed class RunningHost : IHostProcess
    {
        private readonly Task _run;
        private string _failure = "The host could not start. Check settings and port availability.";

        public RunningHost(TelegramSessionManager telegram, string? configurationDirectory, Func<VideoModule.SendRequest,CancellationToken,Task<bool>>? confirm)
        {
            Id = Environment.ProcessId;
            _run = Task.Run(() => RunAsync(telegram, configurationDirectory,confirm));
        }

        public int Id { get; }
        public bool HasExited => _run.IsCompleted;
        public string FailureMessage => Volatile.Read(ref _failure);

        private async Task RunAsync(TelegramSessionManager telegram, string? configurationDirectory, Func<VideoModule.SendRequest,CancellationToken,Task<bool>>? confirm)
        {
            try
            {
                var store = new SettingsStore(configurationDirectory);
                var settings = new SettingsService(store);
                if (!settings.Reload().Success || !settings.CanStartListener)
                {
                    _failure = "Host settings could not be loaded or an application key is missing. Check Settings.";
                    return;
                }
                using var ownership = ConfigurationInstance.TryAcquire(store.DirectoryPath!);
                if (ownership is null)
                {
                    _failure = "Another host instance owns this configuration. No second host was started.";
                    return;
                }

                var bot = new TelegramBotManager(new TelegramBotTokenStore(), telegram.ApiGate,
                    tokenSlot: () => settings.Current.Configuration.TelegramBot?.TokenSlot ?? "");
                await using var registry = new ModuleRegistry(settings,
                [
                    new(new DemoReadModule(), flags => flags.Demo),
                    new(new TelegramUserModule(telegram,
                        () => settings.Capture().Settings.Configuration.TelegramReadAllowlist,
                        () => settings.Capture().Settings.Configuration.TelegramWriteAllowlist,
                        () => settings.Capture().Settings.Configuration.Modules.WriteEnabled,
                        manageConnection: false,
                        catalogClients: () => settings.Current.Configuration.TelegramDialogCatalogClients,
                        catalogKeys: () => settings.Current.Configuration.TelegramDialogCatalogKeyIds,
                        watches: new TelegramWatchService(settings, telegram), storageSettings: settings), flags => flags.TelegramUser),
                    new(new TelegramBotModule(bot, () => settings.Current.Configuration, settings), flags => flags.TelegramBot),
                    new(new ElementUserModule(new ElementClient(),
                        () => settings.Capture().Settings.Configuration), flags => flags.ElementUser),
                    new(new OutlookModule(), flags => flags.Office),
                    new(new ExcelModule(), flags => flags.Excel),
                    new(new WordModule(), flags => flags.Word),
                    new(new VideoModule(settings) { ConfirmSend=confirm, BotGate=telegram.ApiGate }, flags => flags.Video)
                ]);
                await using var app = McpGateway.Build(settings, registry, telegram);
                await app.RunAsync();
            }
            catch (IOException)
            {
                _failure = "The configured port is occupied or unavailable. No alternate port was selected.";
            }
            catch (Exception)
            {
                _failure = "The host could not start. Check settings and port availability.";
            }
        }

        // Detach only. HostController uses /admin/stop for explicit shutdown.
        public void Dispose() { }
    }
}
