using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using McpHost.Core.HostControl;
using McpHost.Core.Settings;

namespace McpHost.Tray;

public partial class ConnectionWindow : Window
{
    private sealed record ConnectionProfile(string KeyId, string Label);
    private readonly HostController _controller;
    private bool _closed, _refreshingHermesProfiles;

    public ConnectionWindow(HostController controller)
    {
        _controller = controller;
        InitializeComponent();
        _controller.Changed += ControllerChanged;
        Closed += (_, _) => { _closed = true; _controller.Changed -= ControllerChanged; };
        Render();
    }

    private void ControllerChanged()
    {
        if (_closed) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke((Action)ControllerChanged); return; }
        Render();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void ConnectionProfile_Changed(object sender, SelectionChangedEventArgs e) =>
        CopyConnectionJson.IsEnabled = ConnectionProfiles.SelectedItem is ConnectionProfile;
    private void HermesProfile_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_refreshingHermesProfiles && !_closed) RenderHermesConnection();
    }
    private void CopyConnectionUrl_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(ConnectionUrl.Text); ConnectionMessage.Text = "MCP URL copied."; }
        catch (System.Runtime.InteropServices.ExternalException) { ConnectionMessage.Text = "Clipboard is unavailable. Select and copy the URL above."; }
    }
    private void CopyConnectionJson_Click(object sender, RoutedEventArgs e)
    {
        if (ConnectionProfiles.SelectedItem is not ConnectionProfile profile) return;
        if (!_controller.Settings.Reload().Success)
        { ConnectionMessage.Text = "Settings could not be loaded. Open Settings and try again."; return; }
        var settings = _controller.Settings.Current;
        var key = settings.Keys.FirstOrDefault(candidate => candidate.KeyId == profile.KeyId);
        if (key is null) { ConnectionMessage.Text = "The selected client key is no longer available."; Render(); return; }
        try
        {
            var json = McpConnectionSnippet.Json(settings, _controller.ActivePort ?? _controller.ConfiguredPort, key, DateTimeOffset.UtcNow);
            Clipboard.SetText(json);
            ConnectionMessage.Text = "Connection JSON copied. The saved client key stays the same until you rotate or revoke it in Settings.";
        }
        catch (InvalidOperationException) { ConnectionMessage.Text = "The selected client key is no longer active. Choose another profile."; Render(); }
        catch (System.Runtime.InteropServices.ExternalException) { ConnectionMessage.Text = "Clipboard is unavailable. Try again."; }
    }
    private void CopyHermesMcpJson_Click(object sender, RoutedEventArgs e)
    {
        var selectedId = (HermesProfiles.SelectedItem as ConnectionProfile)?.KeyId;
        if (selectedId is null) { HermesNotice.Text = "Choose a Hermes profile first."; return; }
        if (!_controller.Settings.Reload().Success)
        { HermesNotice.Text = "Settings could not be loaded. Open Settings and try again."; return; }
        RenderHermesConnection();
        if ((HermesProfiles.SelectedItem as ConnectionProfile)?.KeyId != selectedId)
        { HermesNotice.Text = "The selected profile is no longer active. Choose another profile."; return; }
        if (!CopyHermesMcpJson.IsEnabled) return;
        try
        {
            Clipboard.SetText(HermesJsonPreview.Text);
            HermesNotice.Text = "Hermes mcp.json copied. Put this entry in the client's mcp.json.";
        }
        catch (System.Runtime.InteropServices.ExternalException) { HermesNotice.Text = "Clipboard is unavailable. Select and copy the JSON above."; }
    }

    private void Render()
    {
        ConnectionUrl.Text = McpConnectionSnippet.Url(_controller.Settings.Desired.Configuration.Host,
            _controller.ActivePort ?? _controller.ConfiguredPort);
        var profiles = McpConnectionSnippet.ActiveClientKeys(_controller.Settings.Current, DateTimeOffset.UtcNow)
            .Select(key => new ConnectionProfile(key.KeyId,
                $"{key.ClientId} · {string.Join(", ", key.Scopes.Select(scope => $"{scope.ModuleId}:{scope.Operation.ToString().ToLowerInvariant()}"))} · {key.KeyId[^Math.Min(8, key.KeyId.Length)..]}"))
            .ToArray();
        if (ConnectionProfiles.ItemsSource is not ConnectionProfile[] shown || !shown.SequenceEqual(profiles))
        {
            var selected = (ConnectionProfiles.SelectedItem as ConnectionProfile)?.KeyId;
            ConnectionProfiles.ItemsSource = profiles;
            ConnectionProfiles.SelectedItem = profiles.FirstOrDefault(profile => profile.KeyId == selected) ?? profiles.FirstOrDefault();
        }
        CopyConnectionJson.IsEnabled = ConnectionProfiles.SelectedItem is ConnectionProfile;
        if (profiles.Length == 0) ConnectionMessage.Text = "No active client key. Create one in Settings.";
        RenderHermesConnection();
    }
    private void RenderHermesConnection()
    {
        var settings = _controller.Settings.Current;
        var now = DateTimeOffset.UtcNow;
        var profiles = McpConnectionSnippet.ActiveHermesKeys(settings, now)
            .Select(key => new ConnectionProfile(key.KeyId,
                $"{key.ClientId} · {key.Role} · {string.Join(", ", key.Scopes.Select(scope => $"{scope.ModuleId}:{scope.Operation.ToString().ToLowerInvariant()}"))} · {key.KeyId[^Math.Min(8, key.KeyId.Length)..]}"))
            .ToArray();
        if (HermesProfiles.ItemsSource is not ConnectionProfile[] shown || !shown.SequenceEqual(profiles))
        {
            var selectedId = (HermesProfiles.SelectedItem as ConnectionProfile)?.KeyId;
            _refreshingHermesProfiles = true;
            try
            {
                HermesProfiles.ItemsSource = profiles;
                HermesProfiles.SelectedItem = profiles.FirstOrDefault(profile => profile.KeyId == selectedId) ?? profiles.FirstOrDefault();
            }
            finally { _refreshingHermesProfiles = false; }
        }
        var selected = settings.Keys.FirstOrDefault(key => key.KeyId == (HermesProfiles.SelectedItem as ConnectionProfile)?.KeyId);
        var shim = McpConnectionSnippet.DiscoverShim(AppContext.BaseDirectory);
        var settingsPath = _controller.Settings.StorageDirectory;
        HermesJsonPreview.Text = shim is null || selected is null ? "" :
            McpConnectionSnippet.HermesMcpJson(shim, settingsPath, settings, selected, now);
        var portChanged = _controller.ActivePort is { } active && active != _controller.ConfiguredPort;
        CopyHermesMcpJson.IsEnabled = shim is not null && settingsPath is not null && selected is not null && !portChanged;
        HermesNotice.Text = shim is null ? "Stdio shim was not found beside the tray. Install the package or build McpHost.StdioShim." :
            settingsPath is null ? "The settings directory is unavailable." :
            selected is null ? "No active client or shared application profile. Create one in Settings." :
            portChanged ? "Restart the host after the port change before copying this configuration." :
            "Ready to copy the selected profile. Hermes must run as this Windows user so the shim can read the saved settings.";
    }
}
