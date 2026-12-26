using System.Globalization;
using System.Linq;
using System.Windows;
using McpHost.Core.HostControl;

namespace McpHost.Tray;

public partial class MainWindow : Window
{
    public MainWindow() => InitializeComponent();
    private static App TrayApp => (App)Application.Current;
    private void Runner_Click(object sender, RoutedEventArgs e) => TrayApp.ShowRunner();
    private void Traffic_Click(object sender, RoutedEventArgs e) => TrayApp.ShowTraffic();
    private void Connections_Click(object sender, RoutedEventArgs e) => TrayApp.ShowConnections();
    private void Settings_Click(object sender, RoutedEventArgs e) => TrayApp.ShowSettings();
    private async void Start_Click(object sender, RoutedEventArgs e) => await TrayApp.StartHostAsync();
    private async void Stop_Click(object sender, RoutedEventArgs e) => await TrayApp.StopHostAsync();
    private async void Restart_Click(object sender, RoutedEventArgs e) => await TrayApp.RestartHostAsync();
    private void Exit_Click(object sender, RoutedEventArgs e) => TrayApp.ExitTray();
    public void ShowExiting()
    {
        ExitButton.IsEnabled = false;
        ExitButton.Content = "Выход…";
        Message.Text = "Останавливаем host и закрываем приложение…";
    }
    public void Render(HostController controller)
    {
        StateText.Text = "Host: " + controller.State.ToString().ToLowerInvariant();
        StartButton.IsEnabled = controller.CanStart;
        StopButton.IsEnabled = controller.CanStop;
        RestartButton.IsEnabled = controller.CanRestart;
        var status = controller.Status;
        StatusText.Text = $"Configured port: {controller.ConfiguredPort}" +
            (controller.ActivePort is { } active && active != controller.ConfiguredPort ? $" · Active port: {active} (restart required)" : "") +
            (status is null ? $"\nLiveness/readiness/listening: unavailable · PID: {controller.OwnedProcessId?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}" :
                $"\nLiveness: {status.Liveness} · Readiness: {status.Readiness} · Listening: {status.Port.Listening}\nPID: {status.Host.Pid} · Uptime: {status.Host.UptimeSeconds.ToString("F0", CultureInfo.InvariantCulture)} seconds");
        Modules.ItemsSource = new[] { "demo", "telegram_user", "telegram_bot", "bridge" }.Select(name =>
            status is not null && status.Modules.TryGetValue(name, out var module)
                ? $"{name}: {module.Lifecycle} · {module.Connection} · enabled: {module.Enabled}"
                : $"{name}: status unavailable").ToArray();
        Message.Text = controller.Message;
    }
}
