using System;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Linq;
using System.Collections.Generic;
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
        Title = "McpHost · " + controller.State.ToString().ToLowerInvariant();
        StartButton.IsEnabled = controller.CanStart;
        StopButton.IsEnabled = controller.CanStop;
        RestartButton.IsEnabled = controller.CanRestart;
        var status = controller.Status;
        StatusText.Text = $"127.0.0.1:{controller.ActivePort ?? controller.ConfiguredPort}   ·   PID {status?.Host.Pid ?? controller.OwnedProcessId}" +
            (controller.ActivePort is { } active && active != controller.ConfiguredPort ? $"   ·   After restart {controller.ConfiguredPort}" : "") +
            (status is null ? "\nStatus unavailable" : $"   ·   Uptime {status.Host.UptimeSeconds:F0} s\nLive {status.Liveness}   ·   Ready {status.Readiness}   ·   {status.Port.State}");
        Message.Text = controller.Message;
        current = status;
        DrawHistory();
    }

    private HostStatus? current;
    private void Plot_SizeChanged(object sender, SizeChangedEventArgs e) => DrawHistory();
    private void DrawHistory()
    {
        if (ActivityText == null || Plot.ActualWidth < 250) return;
        Plot.Children.Clear();
        double left = 222, width = Plot.ActualWidth-left-12;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds()/60;
        var history = current?.History;
        void Place(UIElement e,double x,double y)
        {
            Canvas.SetLeft(e,x);
            Canvas.SetTop(e,y);
            Plot.Children.Add(e);
        }
        void Label(string text,double x,double y,Brush color) =>
            Place(new TextBlock { Text=text, Foreground=color, FontSize=11 },x,y);
        (string Name,Brush Color)[] colors = [("video",Brushes.Teal),("telegram_user",Brushes.RoyalBlue),
            ("telegram_bot",Brushes.DarkOrchid),("demo",Brushes.DarkOrange),("bridge",Brushes.SlateGray),
            ("element_user",Brushes.IndianRed),("word",Brushes.Navy),("excel",Brushes.ForestGreen),("outlook",Brushes.SteelBlue)];
        var rows=colors.Where((r,i)=>i<5 || current?.Modules.ContainsKey(r.Name)==true).ToArray();
        double spacing=126d/rows.Length;
        for (int t=0;t<=4;t++)
        {
            var x = left+width*t/4;
            Place(new Rectangle { Width=1,Height=125,Fill=Brushes.AliceBlue },x,0);
            Label(t==4 ? "сейчас" : $"{120-30*t}м", x-(t==4 ? 26 : 10),127,Brushes.SlateGray);
        }
        double y=spacing/2;
        foreach (var (name,color) in rows)
        {
            var module = current?.Modules.GetValueOrDefault(name);
            Label("●  "+name,0,y-8,color);
            var info = module == null ? (current == null ? "—" : "disabled") :
                !module.Enabled ? module.Lifecycle : module.Lifecycle+" · "+module.Connection;
            Label(info,94,y-8,Brushes.SlateGray);
            Place(new Rectangle { Width=width,Height=1,Fill=Brushes.AliceBlue },left,y);
            foreach (var pt in history?.Points.Where(x => x.Module==name) ?? [])
            {
                double d = Math.Clamp(5+Math.Log10(1+pt.Milliseconds)*3,5,spacing-2);
                var time = DateTimeOffset.FromUnixTimeSeconds(pt.Minute*60).ToLocalTime();
                Place(new Ellipse { Width=d, Height=d, Fill=color, Opacity=.78, Stroke=pt.Errors>0 ? Brushes.Red : null,
                    ToolTip=$"{time:HH:mm} · {pt.Tool} · вызовов {pt.Calls} · {pt.Milliseconds} мс · ошибок {pt.Errors}" +
                        (pt.Cpu>0 ? $" · CPU FFmpeg/ffprobe {pt.Cpu} мс" : "") },
                    left+width*(1-(now-pt.Minute)/120d)-d/2,y-d/2);
            }
            y+=spacing;
        }
        ActivityText.Text = "Video   "+(current?.Modules.GetValueOrDefault("video")?.Activity ?? "—");
        RecentText.Text = history?.Recent.Length > 0 ? string.Join("\n",history.Recent.Take(3).Select(x =>
            $"{DateTimeOffset.FromUnixTimeSeconds(x.Minute*60).ToLocalTime():HH:mm}   {x.Tool,-32} {x.Milliseconds,7} мс   {(x.Errors>0 ? "ошибка" : "OK")}" + (x.Cpu>0 ? $"   CPU {x.Cpu} мс" : "")))
            : history == null ? "История доступна при подключении с ключом оператора" : "За последние два часа команд пока нет";
    }
}
