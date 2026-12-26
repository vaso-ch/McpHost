using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;

namespace McpHost.Tray;

public partial class TelegramWindow : Window, ITelegramLoginPrompt
{
    private readonly TelegramSessionManager _manager;
    private readonly CancellationToken _lifetime;
    private CancellationTokenSource? _login;
    private bool _busy;
    private bool _closed;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    public TelegramWindow(TelegramSessionManager manager, CancellationToken lifetime)
    {
        InitializeComponent(); _manager = manager; _lifetime = lifetime;
        _timer.Tick += (_, _) => Render(); _timer.Start(); Render();
        Closed += (_, _) => { _closed = true; _timer.Stop(); _login?.Cancel(); ClearFields(); };
    }
    private void ClearFields() { ApiId.Clear(); ApiHash.Clear(); Phone.Clear(); }
    private void Render()
    {
        var status = _manager.Status;
        StatusText.Text = "Session: " + status.State + (status.Error == TelegramError.None ? "" : " · " + status.Error) + Environment.NewLine + "Telegram API queue: " + status.Gate.QueueDepth + (status.Gate.LastError == TelegramApiError.None ? "" : " · Last error: " + status.Gate.LastErrorCode + " — " + status.Gate.LastErrorMessage);
        var busy = _busy || status.State == "connecting";
        Login.IsEnabled = !busy; Logout.IsEnabled = !busy; SaveCredentials.IsEnabled = !busy;
        Cancel.IsEnabled = _login is not null;
    }
    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!int.TryParse(ApiId.Password, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        { Notice.Text = "Enter a valid api_id."; return; }
        var settings = new TelegramSettings { ApiId = id, ApiHash = SecretValue.FromValue(ApiHash.Password),
            Phone = SecretValue.FromValue(Phone.Password), RestoreOnStartup = Restore.IsChecked == true };
        if (!settings.IsValid) { Notice.Text = "Check api_id, the 32-character hexadecimal api_hash, and international phone number."; return; }
        _busy = true; Render();
        try
        {
            await _manager.ConfigureAsync(settings);
            Notice.Text = _manager.Status.Error == TelegramError.None ? "Telegram settings saved." : "Settings could not be saved. Check session status.";
        }
        finally { ClearFields(); _busy = false; Render(); }
    }
    private async void Login_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _login = cancel; _busy = true; Render();
        try { await _manager.LoginAsync(this, cancel.Token); }
        catch (OperationCanceledException) { }
        finally { _login = null; _busy = false; Render(); }
    }
    private async void Logout_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true; Render();
        try { await _manager.LogoutAsync(); }
        finally { _busy = false; Render(); }
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => _login?.Cancel();

    public async Task<string> RequestAsync(TelegramPrompt prompt, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await Dispatcher.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_closed) throw new OperationCanceledException();
            var label = prompt switch { TelegramPrompt.VerificationCode => "Verification code", TelegramPrompt.Password => "Two-step verification password",
                TelegramPrompt.Email => "Login email", _ => "Email verification code" };
            var secret = new PasswordBox { Margin = new Thickness(0, 12, 0, 12), MaxLength = 512 };
            var submit = new Button { Content = "Continue", IsDefault = true, Padding = new Thickness(12, 6, 12, 6) };
            var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal }; buttons.Children.Add(submit); buttons.Children.Add(cancel);
            var panel = new StackPanel { Margin = new Thickness(24) };
            panel.Children.Add(new TextBlock { Text = label }); panel.Children.Add(secret); panel.Children.Add(buttons);
            var dialog = new Window { Owner = this, Title = "Telegram secure login", Content = panel, Width = 410,
                SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            submit.Click += (_, _) => { if (secret.Password.Length != 0) dialog.DialogResult = true; };
            dialog.Loaded += (_, _) => secret.Focus();
            using var registration = cancellationToken.Register(() => Dispatcher.BeginInvoke(new Action(() => { if (dialog.IsVisible) dialog.Close(); })));
            try
            {
                if (dialog.ShowDialog() != true) throw new OperationCanceledException();
                cancellationToken.ThrowIfCancellationRequested();
                return secret.Password;
            }
            finally { secret.Clear(); }
        });
    }
}
