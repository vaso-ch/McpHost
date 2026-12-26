using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using McpHost.Core.Diagnostics;
using McpHost.Core.Runner;
using McpHost.Core.Settings;

namespace McpHost.Tray;

public partial class TrafficWindow : Window
{
    private const int PageSize = 50;
    private readonly SettingsHostClient _client;
    private readonly CancellationTokenSource _lifetime = new();
    private int _offset, _nextOffset = -1;
    private bool _requestReady, _responseReady, _closed;
    private string _requestHtml = "", _responseHtml = "";

    public TrafficWindow(SettingsService settings, Func<int?> activePort)
    {
        InitializeComponent();
        settings.Reload();
        _client = new SettingsHostClient(settings, activePort());
        RequestView.NavigateToString(RunnerResponseHtml.Shell);
        ResponseView.NavigateToString(RunnerResponseHtml.Shell);
        Loaded += async (_, _) => await LoadPageAsync();
        Closed += (_, _) => { _closed = true; _lifetime.Cancel(); _client.Dispose(); _lifetime.Dispose(); };
        UpdateNavigation();
    }

    private async Task LoadPageAsync(string? selectId = null)
    {
        if (_closed) return;
        try
        {
            Status.Text = "Loading MCP commands…";
            var page = await _client.ListTrafficAsync(_offset, PageSize, _lifetime.Token);
            if (_closed) return;
            if (!page.Available)
            {
                Calls.ItemsSource = null; _nextOffset = -1;
                Status.Text = "Log is unavailable. Start the host and check the local operator key.";
            }
            else
            {
                Calls.ItemsSource = page.Items;
                _nextOffset = page.NextOffset;
                Calls.SelectedItem = page.Items.FirstOrDefault(item => item.Id == selectId);
                Status.Text = page.Items.Length == 0 ? "No MCP commands in this page." : "Select a command to inspect the full request and response.";
            }
            UpdateNavigation();
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (!_closed) Status.Text = "Log could not be loaded."; }
    }

    private void UpdateNavigation()
    {
        PreviousButton.IsEnabled = _offset > 0;
        NextButton.IsEnabled = _nextOffset >= 0;
        PageLabel.Text = $"Rows {_offset + 1}–{_offset + PageSize} · newest first";
    }
    private async void Refresh_Click(object sender, RoutedEventArgs e) =>
        await LoadPageAsync((Calls.SelectedItem as McpTrafficSummary)?.Id);
    private async void Previous_Click(object sender, RoutedEventArgs e)
    { _offset = Math.Max(0, _offset - PageSize); await LoadPageAsync(); }
    private async void Next_Click(object sender, RoutedEventArgs e)
    { if (_nextOffset < 0) return; _offset = _nextOffset; await LoadPageAsync(); }

    private async void Calls_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_closed) return;
        var selected = Calls.SelectedItem as McpTrafficSummary;
        if (selected is null) { ShowDetail(null); return; }
        try
        {
            Status.Text = "Loading request and response…";
            var detail = await _client.GetTrafficAsync(selected.Id, _lifetime.Token);
            if (_closed || (Calls.SelectedItem as McpTrafficSummary)?.Id != selected.Id) return;
            ShowDetail(detail);
            Status.Text = detail is null ? "The record expired or could not be loaded." :
                $"{selected.ClientId} · {selected.Method} · {selected.RequestBytes} request bytes · {selected.ResponseBytes} response bytes";
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (!_closed) Status.Text = "Record could not be loaded."; }
    }

    private void ShowDetail(McpTrafficDetail? detail)
    {
        RequestRaw.Text = detail?.Request ?? "";
        ResponseRaw.Text = detail?.Response ?? "";
        _requestHtml = RunnerResponseHtml.RenderBody(RequestRaw.Text);
        _responseHtml = RunnerResponseHtml.RenderBody(ExtractResponseJson(ResponseRaw.Text));
        ShowHtml(RequestView, _requestReady, _requestHtml, RequestTabs);
        ShowHtml(ResponseView, _responseReady, _responseHtml, ResponseTabs);
    }

    private static string ExtractResponseJson(string raw)
    {
        if (!raw.StartsWith("event:", StringComparison.Ordinal) && !raw.StartsWith("data:", StringComparison.Ordinal)) return raw;
        var events = raw.Split('\n').Where(line => line.StartsWith("data: ", StringComparison.Ordinal))
            .Select(line => line[6..].Trim()).Where(line => line.Length > 0).ToArray();
        if (events.Length == 1) return events[0];
        try { return JsonSerializer.Serialize(events.Select(value => JsonSerializer.Deserialize<JsonElement>(value)).ToArray()); }
        catch (JsonException) { return raw; }
    }
    private static void ShowHtml(WebBrowser browser, bool ready, string html, TabControl tabs)
    {
        if (!ready) return;
        try { browser.InvokeScript("setResponse", html); }
        catch (Exception) { tabs.SelectedIndex = 1; }
    }
    private void RequestView_LoadCompleted(object sender, NavigationEventArgs e)
    { _requestReady = true; ShowHtml(RequestView, true, _requestHtml, RequestTabs); }
    private void ResponseView_LoadCompleted(object sender, NavigationEventArgs e)
    { _responseReady = true; ShowHtml(ResponseView, true, _responseHtml, ResponseTabs); }
    private void Browser_Navigating(object sender, NavigatingCancelEventArgs e)
    { if (e.Uri is not null && e.Uri.Scheme != "about") e.Cancel = true; }
}
