using System;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Threading;
using McpHost.Core.Telegram;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Threading;
using McpHost.Core.HostControl;
using McpHost.Core.Settings;
using McpHost;

namespace McpHost.Tray;

public partial class App : System.Windows.Application
{
    private NotifyIcon? _trayIcon;
    private Icon? _appIcon;
    private ContextMenuStrip? _menu;
    private SettingsWindow? _settingsWindow;
    private RunnerWindow? _runnerWindow;
    private TrafficWindow? _trafficWindow;
    private ConnectionWindow? _connectionWindow;
    private TelegramSessionManager? _telegram;
    private readonly CancellationTokenSource _telegramLifetime = new();
    private DispatcherTimer? _poll;
    private ToolStripItem? _start, _stop, _restart, _exit;
    private bool _exiting;
    private SettingsStore _store = null!;
    public HostController Controller { get; private set; } = null!;

    private Task<bool> ConfirmVideoSendAsync(McpHost.Core.Modules.VideoModule.SendRequest request,CancellationToken ct) =>
        Dispatcher.InvokeAsync(() =>
        {
            if (_exiting || ct.IsCancellationRequested) return false;
            var answer=System.Windows.MessageBox.Show(
                $"Отправить готовый ролик в Telegram?\n\nКлиент   {request.Client}\nБот   {request.Bot}\nЧат   {request.Chat}\nФайл   {request.File}\nРазмер   {request.Bytes/1000000d:F2} МБ\n\nРазрешение действует две минуты для этой отправки.",
                "McpHost · Подтверждение отправки Video", MessageBoxButton.YesNo,MessageBoxImage.Question,
                MessageBoxResult.No);
            return answer==MessageBoxResult.Yes && !_exiting && !ct.IsCancellationRequested;
        },DispatcherPriority.Normal,ct).Task;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        EventManager.RegisterClassHandler(typeof(System.Windows.Controls.TextBlock),
            FrameworkElement.LoadedEvent, new RoutedEventHandler(PrepareTextBlockCopy));
        if (e.Args.Length != 0 && (e.Args.Length != 2 || e.Args[0] != "--config-path" || string.IsNullOrWhiteSpace(e.Args[1]) || e.Args[1].StartsWith("--", StringComparison.Ordinal)))
        { System.Windows.MessageBox.Show("Use McpHost.Tray [--config-path <settings-directory>]. Secret arguments are not accepted."); Shutdown(2); return; }
        _store = new SettingsStore(e.Args.Length == 2 ? e.Args[1] : null);
        _telegram = new TelegramSessionManager(new TelegramStore());
        Controller = new HostController(_store, new InProcessHostRunner(_telegram) { ConfirmVideoSend=ConfirmVideoSendAsync });
        Controller.Changed += RefreshControls;
        MainWindow = new MainWindow();
        MainWindow.Closing += HideWindow;
        MainWindow.IsVisibleChanged += (_, _) => UpdateInterval();
        _menu = new ContextMenuStrip();
        _start = _menu.Items.Add("Start", null, async (_, _) => await StartHostAsync());
        _stop = _menu.Items.Add("Stop", null, async (_, _) => await StopHostAsync());
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Open window", null, (_, _) => ShowWindow());
        _menu.Items.Add("Settings", null, (_, _) => ShowSettings());
        _menu.Items.Add("MCP Runner", null, (_, _) => ShowRunner());
        _menu.Items.Add("MCP log", null, (_, _) => ShowTraffic());
        _menu.Items.Add("Connections", null, (_, _) => ShowConnections());
        _menu.Items.Add("Tg user", null, (_, _) => ShowTelegram());
        _restart = _menu.Items.Add("Restart", null, async (_, _) => await RestartHostAsync());
        _menu.Items.Add(new ToolStripSeparator());
        _exit = _menu.Items.Add("Exit", null, (_, _) => ExitTray());
        _appIcon = new Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "McpHost.ico"));
        _trayIcon = new NotifyIcon { Text = "McpHost", Icon = _appIcon, ContextMenuStrip = _menu, Visible = true };
        _trayIcon.DoubleClick += (_, _) => ShowWindow();
        _poll = new DispatcherTimer();
        _poll.Tick += Poll;
        ShowWindow(); RefreshControls();
        await Controller.PollAsync();
        if (!_exiting) { UpdateInterval(); _poll.Start(); }
        if (!_exiting)
        {
            try { await _telegram.RestoreAsync(_telegramLifetime.Token); }
            catch (OperationCanceledException) when (_exiting) { }
        }
    }

    private static void PrepareTextBlockCopy(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBlock block || block.ContextMenu is not null) return;
        var copy = new System.Windows.Controls.MenuItem { Header = "Copy text" };
        copy.Click += (_, _) =>
        {
            if (block.Text.Length == 0) return;
            try { System.Windows.Clipboard.SetText(block.Text); }
            catch (Exception) { System.Windows.MessageBox.Show("The text could not be copied to the clipboard."); }
        };
        var menu = new System.Windows.Controls.ContextMenu();
        menu.Items.Add(copy);
        menu.Opened += (_, _) => copy.IsEnabled = block.Text.Length > 0;
        block.ContextMenu = menu;
    }
    public async Task StartHostAsync()
    {
        await Controller.StartHostAsync();
        ShowControlResult();
    }
    public async Task StopHostAsync() { await Controller.StopHostAsync(); ShowControlResult(); }
    public async Task RestartHostAsync()
    {
        await Controller.RestartHostAsync();
        ShowControlResult();
    }
    private void ShowControlResult()
    {
        if (!_exiting) ShowWindow();
    }
    private async void Poll(object? sender, EventArgs e) => await Controller.PollAsync();
    private void UpdateInterval() { if (_poll is not null) _poll.Interval = HostController.PollInterval(MainWindow.IsVisible); }
    private void RefreshControls()
    {
        if (_exiting) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke((Action)RefreshControls); return; }
        ((MainWindow)MainWindow).Render(Controller);
        if (_start is not null) _start.Enabled = Controller.CanStart;
        if (_stop is not null) _stop.Enabled = Controller.CanStop;
        if (_restart is not null) _restart.Enabled = Controller.CanRestart;
        if (_trayIcon is not null) _trayIcon.Text = "McpHost - " + Controller.State;
    }
    public void ShowSettings()
    {
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(new SettingsService(_store), () => Controller.ActivePort, _telegram)
                { Owner = MainWindow };
            _settingsWindow.Closed += (_, _) =>
            {
                _settingsWindow = null;
                _ = Controller.PollAsync();
            };
        }
        _settingsWindow.Show(); _settingsWindow.WindowState = WindowState.Normal; _settingsWindow.Activate();
    }
    public void ShowRunner()
    {
        if (_runnerWindow is null)
        {
            _runnerWindow = new RunnerWindow(new SettingsService(_store), () => Controller.ActivePort) { Owner = MainWindow };
            _runnerWindow.Closed += (_, _) => _runnerWindow = null;
        }
        _runnerWindow.Show(); _runnerWindow.WindowState = WindowState.Normal; _runnerWindow.Activate();
    }
    public void ShowTraffic()
    {
        if (_trafficWindow is null)
        {
            _trafficWindow = new TrafficWindow(new SettingsService(_store), () => Controller.ActivePort) { Owner = MainWindow };
            _trafficWindow.Closed += (_, _) => _trafficWindow = null;
        }
        _trafficWindow.Show(); _trafficWindow.WindowState = WindowState.Normal; _trafficWindow.Activate();
    }
    public void ShowConnections()
    {
        if (_connectionWindow is null)
        {
            _connectionWindow = new ConnectionWindow(Controller) { Owner = MainWindow };
            _connectionWindow.Closed += (_, _) => _connectionWindow = null;
        }
        _connectionWindow.Show(); _connectionWindow.WindowState = WindowState.Normal; _connectionWindow.Activate();
    }
    public void ShowTelegram()
    {
        if (_telegram is null || _exiting) return;
        ShowSettings();
        _settingsWindow?.SelectTelegramPage();
    }
    public void ShowMainWindow() => ShowWindow();
    private void ShowWindow() { MainWindow.Show(); MainWindow.WindowState = WindowState.Normal; MainWindow.Activate(); }
    private void HideWindow(object? sender, CancelEventArgs e)
    {
        if (_exiting) return;
        e.Cancel = true; MainWindow.Hide();
    }
    public void ExitTray()
    {
        if (_exiting) return;
        _exiting = true;
        _poll?.Stop();
        _telegramLifetime.Cancel();
        ((MainWindow)MainWindow).ShowExiting();
        if (_exit is not null) _exit.Enabled = false;
        _ = FinishExitAsync();
    }
    private async Task FinishExitAsync()
    {
        // Give WPF a chance to paint the progress state before shutdown can wait on the host.
        await Dispatcher.Yield(DispatcherPriority.Background);
        try
        {
            if (Controller.OwnedProcessId == Environment.ProcessId) await Controller.StopHostAsync();
        }
        catch (Exception) { /* A failed graceful stop must not leave Exit stuck. */ }
        finally
        {
            try
            {
                if (_telegram is not null)
                    await _telegram.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception) { /* Close even if Telegram cleanup is slow or fails. */ }
            finally
            {
                try { Controller.Dispose(); }
                finally { Shutdown(); }
            }
        }
    }
    protected override void OnExit(ExitEventArgs e)
    {
        _exiting = true;
        _poll?.Stop();
        if (_poll is not null) _poll.Tick -= Poll;
        if (Controller is not null) { Controller.Changed -= RefreshControls; Controller.Dispose(); }
        if (MainWindow is not null) MainWindow.Closing -= HideWindow;
        _trayIcon?.Dispose(); _appIcon?.Dispose(); _menu?.Dispose();
        base.OnExit(e);
    }
}
