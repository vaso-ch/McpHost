using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Navigation;
using System.Windows.Threading;
using McpHost.Core.Runner;
using McpHost.Core.Settings;

namespace McpHost.Tray;

public partial class RunnerWindow : Window
{
    private readonly McpRunnerClient _client;
    private readonly DispatcherTimer _settingsPoll;
    private readonly Dictionary<string, FrameworkElement> _fieldControls = new(StringComparer.Ordinal);
    private RunnerArgumentForm? _formSchema;
    private CancellationTokenSource? _request;
    private string _pendingResponseHtml = "";
    private bool _browserReady;
    private bool _busy, _closed, _loaded, _refreshingProfiles, _updatingForm;
    public RunnerWindow(SettingsService settings, Func<int?> activePort)
    {
        InitializeComponent();
        ResponseView.NavigateToString(RunnerResponseHtml.Shell);
        ShowResponse("");
        _client = new McpRunnerClient(settings, activePort);
        _client.Invalidated += SessionInvalidated;
        Status.Text = _client.RefreshSettings() ? "Opening the default client connection…" : "Settings are unavailable. Open Settings to reconfigure.";
        RefreshProfiles(); UpdateControls();
        _settingsPoll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _settingsPoll.Tick += CheckSettings;
        _settingsPoll.Start();
        Loaded += WindowLoaded;
        Closed += WindowClosed;
    }
    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= WindowLoaded;
        _loaded = true;
        if (Profiles.SelectedItem is RunnerProfile profile) await ConnectProfileAsync(profile);
    }
    private void CheckSettings(object? sender, EventArgs e)
    {
        if (_closed) return;
        if (!_client.RefreshSettings()) Status.Text = "Settings are unavailable. Reconfigure and connect again.";
        if (!_busy && !_client.IsConnected) RefreshProfiles();
        UpdateControls();
    }
    private void RefreshProfiles()
    {
        var selected = (Profiles.SelectedItem as RunnerProfile)?.KeyId;
        var profiles = _client.Profiles;
        // Preserve the selection and avoid replacing the list on unchanged timer ticks.
        var current = Profiles.ItemsSource as RunnerProfile[];
        if (current is not null && current.SequenceEqual(profiles)) return;
        _refreshingProfiles = true;
        try
        {
            Profiles.ItemsSource = profiles.ToArray();
            Profiles.SelectedItem = profiles.FirstOrDefault(p => p.KeyId == selected) ?? profiles.FirstOrDefault();
        }
        finally { _refreshingProfiles = false; }
        if (profiles.Length == 0) Status.Text = "No active application/client profiles. Configure a key in Settings; operator keys cannot run tools.";
    }
    private void SessionInvalidated()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke((Action)SessionInvalidated); return; }
        if (_closed) return;
        ClearPanes();
        Status.Text = "Session disconnected or settings changed. Connect again.";
        UpdateControls();
    }
    private void ClearPanes()
    {
        Tools.ItemsSource = null; Arguments.Text = "{}"; ShowResponse(""); Timing.Text = "";
        BuildArgumentForm(null);
        Arguments.ClearValue(Control.BorderBrushProperty);
    }
    private void UpdateControls()
    {
        if (_closed) return;
        Profiles.IsEnabled = !_busy;
        ConnectButton.IsEnabled = !_busy && !_client.IsConnected && Profiles.SelectedItem is RunnerProfile;
        DisconnectButton.IsEnabled = !_busy && _client.IsConnected;
        Tools.IsEnabled = !_busy && _client.IsConnected;
        RefreshButton.IsEnabled = !_busy && _client.IsConnected;
        ExecuteButton.IsEnabled = !_busy && _client.IsConnected && Tools.SelectedItem is RunnerTool;
        CancelButton.IsEnabled = _busy && _request is not null;
        Arguments.IsReadOnly = _busy;
        ArgumentMode.IsEnabled = !_busy;
    }
    private async void Profile_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_client is null || _refreshingProfiles || _closed) return;
        ShowResponse(""); Timing.Text = ""; UpdateControls();
        if (_loaded && !_busy && Profiles.SelectedItem is RunnerProfile profile)
            await ConnectProfileAsync(profile);
    }
    private Task ConnectProfileAsync(RunnerProfile profile)
    {
        ClearPanes();
        return Run(async token =>
        {
            if (_client.IsConnected) await _client.DisconnectAsync();
            token.ThrowIfCancellationRequested();
            return await _client.ConnectAsync(profile.KeyId, token);
        }, catalog: true);
    }
    private void Tool_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_client is null || _closed) return;
        BuildArgumentForm(Tools.SelectedItem as RunnerTool);
        UpdateControls();
    }
    private void BuildArgumentForm(RunnerTool? tool)
    {
        _updatingForm = true;
        try
        {
            _fieldControls.Clear(); ArgumentFields.Children.Clear(); _formSchema = null;
            Arguments.Text = "{}";
            ToolHelp.Text = tool?.Description ?? "";
            if (tool is null)
            { FormNotice.Text = "Select a tool to see its arguments."; FormTab.IsEnabled = false; return; }
            if (!RunnerArgumentForm.TryCreate(tool.InputSchema, out var form, out var error) || form is null)
            { FormNotice.Text = error; FormTab.IsEnabled = false; ArgumentMode.SelectedItem = JsonTab; return; }
            _formSchema = form;
            FormTab.IsEnabled = true;
            FormNotice.Text = form.Fields.Length == 0 ? "This tool takes no arguments." :
                "Required fields are marked with *. Optional blank fields are omitted.";
            foreach (var field in form.Fields)
            {
                var group = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
                group.Children.Add(new TextBlock { Text = field.Label + (field.Required ? " *" : ""), FontWeight = FontWeights.SemiBold });
                var hint = field.Hint + (field.Description.Length == 0 ? "" : " · " + field.Description);
                group.Children.Add(new TextBlock { Text = hint, Foreground = Brushes.DimGray, TextWrapping = TextWrapping.Wrap });
                FrameworkElement control;
                if (field.Choices.Length != 0 || field.Kind == RunnerFieldKind.Boolean)
                {
                    var options = new List<FormOption>();
                    if (!field.Required) options.Add(new("— omit —", null));
                    if (field.Choices.Length != 0)
                        options.AddRange(field.Choices.Select(choice => new FormOption(choice.Label, choice.Json)));
                    else
                    {
                        options.Add(new("True", "true"));
                        options.Add(new("False", "false"));
                        if (field.Nullable) options.Add(new("Null", "null"));
                    }
                    var picker = new ComboBox { ItemsSource = options, DisplayMemberPath = nameof(FormOption.Label),
                        MinWidth = 180, HorizontalAlignment = HorizontalAlignment.Left };
                    if (!field.Required) picker.SelectedIndex = 0;
                    picker.SelectionChanged += FormInputChanged;
                    control = picker;
                }
                else
                {
                    var box = new TextBox { MinWidth = 240, Padding = new Thickness(6),
                        AcceptsReturn = field.Kind == RunnerFieldKind.Json || field.MaxLength is > 256,
                        TextWrapping = TextWrapping.Wrap };
                    if (box.AcceptsReturn) box.MinHeight = 66;
                    if (field.MaxLength is { } maximum) box.MaxLength = maximum;
                    box.TextChanged += FormInputChanged;
                    if (field.Nullable)
                    {
                        var nullable = new NullableTextControl(box);
                        nullable.UseNull.Checked += FormInputChanged;
                        nullable.UseNull.Unchecked += FormInputChanged;
                        control = nullable;
                    }
                    else control = box;
                }
                group.Children.Add(control); ArgumentFields.Children.Add(group);
                _fieldControls[field.Name] = control;
            }
            ArgumentMode.SelectedItem = FormTab;
        }
        finally { _updatingForm = false; }
    }
    private sealed record FormOption(string Label, string? Json);
    private sealed class NullableTextControl : StackPanel
    {
        public TextBox Entry { get; }
        public CheckBox UseNull { get; } = new() { Content = "Use null", Margin = new Thickness(0, 4, 0, 0) };
        public NullableTextControl(TextBox entry)
        {
            Entry = entry;
            Children.Add(entry);
            Children.Add(UseNull);
            UseNull.Checked += (_, _) => Entry.IsEnabled = false;
            UseNull.Unchecked += (_, _) => Entry.IsEnabled = true;
        }
    }
    private Dictionary<string, string?> FormValues()
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (_formSchema is null) return values;
        foreach (var field in _formSchema.Fields)
        {
            var control = _fieldControls[field.Name];
            values[field.Name] = control switch
            {
                ComboBox picker => (picker.SelectedItem as FormOption)?.Json,
                NullableTextControl nullable when nullable.UseNull.IsChecked == true => RunnerArgumentForm.ExplicitNull,
                NullableTextControl nullable when !field.Required && nullable.Entry.Text.Length == 0 => null,
                NullableTextControl nullable => nullable.Entry.Text,
                TextBox box when !field.Required && box.Text.Length == 0 => null,
                TextBox box => box.Text,
                _ => null
            };
        }
        return values;
    }
    private bool TryReadForm(out string json, out string error)
    {
        json = "{}"; error = "";
        if (_formSchema is null) { error = "Select a tool with a supported argument schema."; return false; }
        if (!_formSchema.TrySerialize(FormValues(), out json, out error))
        { FormNotice.Text = error; return false; }
        FormNotice.Text = _formSchema.Fields.Length == 0 ? "This tool takes no arguments." :
            "Required fields are marked with *. Optional blank fields are omitted.";
        return true;
    }
    private void FormInputChanged(object sender, RoutedEventArgs e)
    {
        if (_updatingForm || _closed || _formSchema is null) return;
        if (TryReadForm(out var json, out _)) Arguments.Text = json;
    }
    private void ArgumentMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != ArgumentMode || _updatingForm || ArgumentMode.SelectedItem != FormTab || _formSchema is null) return;
        if (!_formSchema.TryLoad(Arguments.Text, out var values, out var error))
        { FormNotice.Text = error; ArgumentMode.SelectedItem = JsonTab; return; }
        _updatingForm = true;
        try
        {
            foreach (var field in _formSchema.Fields)
            {
                values.TryGetValue(field.Name, out var value);
                switch (_fieldControls[field.Name])
                {
                    case ComboBox picker:
                        picker.SelectedItem = picker.Items.OfType<FormOption>().FirstOrDefault(option => option.Json == value);
                        break;
                    case NullableTextControl nullable:
                        nullable.UseNull.IsChecked = value == RunnerArgumentForm.ExplicitNull;
                        nullable.Entry.Text = value == RunnerArgumentForm.ExplicitNull ? "" : value ?? "";
                        break;
                    case TextBox box: box.Text = value ?? ""; break;
                }
            }
        }
        finally { _updatingForm = false; }
        TryReadForm(out _, out _);
    }
    private async Task Run(Func<CancellationToken, Task<RunnerResult>> operation, bool catalog = false)
    {
        if (_busy || _closed) return;
        _busy = true;
        using var request = new CancellationTokenSource(); _request = request;
        ShowResponse(""); Timing.Text = ""; Status.Text = catalog ? "Connecting / loading tool catalog…" : "Executing…";
        Arguments.ClearValue(Control.BorderBrushProperty); UpdateControls();
        try
        {
            var result = await operation(request.Token);
            if (_closed) return;
            if (catalog && result.Outcome == RunnerOutcome.Ok)
            {
                Tools.ItemsSource = result.Tools; Tools.SelectedIndex = result.Tools.Length == 0 ? -1 : 0;
            }
            ShowResponse(result.Json);
            Status.Text = result.Outcome + ": " + result.Message;
            Timing.Text = $"Elapsed: {result.Elapsed.TotalMilliseconds:F0} ms" +
                (result.CorrelationId is null ? "" : " · correlation_id: " + result.CorrelationId);
            if (result.Outcome == RunnerOutcome.InvalidArguments) Arguments.BorderBrush = Brushes.Firebrick;
        }
        catch (Exception) { if (!_closed) Status.Text = "Runner operation could not complete. Disconnect and reconnect."; }
        finally { _request = null; _busy = false; if (!_closed) { if (!_client.IsConnected) RefreshProfiles(); UpdateControls(); } }
    }
    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (Profiles.SelectedItem is RunnerProfile profile) await ConnectProfileAsync(profile);
    }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await Run(_client.ListToolsAsync, catalog: true);
    private async void Execute_Click(object sender, RoutedEventArgs e)
    {
        if (ArgumentMode.SelectedItem == FormTab)
        {
            if (!TryReadForm(out var generated, out var formError))
            { Status.Text = formError; return; }
            Arguments.Text = generated;
        }
        if (!McpRunnerClient.TryArguments(Arguments.Text, out _, out var error))
        { ShowResponse(""); Timing.Text = ""; Status.Text = error; Arguments.BorderBrush = Brushes.Firebrick; Arguments.Focus(); return; }
        if (Tools.SelectedItem is RunnerTool tool)
        {
            var arguments = Arguments.Text;
            await Run(token => _client.CallAsync(tool.Name, arguments, token));
        }
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) { _request?.Cancel(); Status.Text = "Cancelling the active HTTP request…"; }
    private async void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true; UpdateControls();
        try { await _client.DisconnectAsync(); }
        finally
        {
            _busy = false;
            if (!_closed) { ClearPanes(); Status.Text = "Disconnected. Current request and response cleared."; RefreshProfiles(); UpdateControls(); }
        }
    }
    private void WindowClosed(object? sender, EventArgs e)
    {
        _closed = true; _settingsPoll.Stop(); _settingsPoll.Tick -= CheckSettings;
        _request?.Cancel(); _client.Invalidated -= SessionInvalidated; _client.Dispose();
        ClearPanes(); Profiles.ItemsSource = null;
    }
    private void ShowResponse(string json)
    {
        Response.Text = json;
        _pendingResponseHtml = RunnerResponseHtml.RenderBody(json);
        if (!_browserReady) return;
        try { ResponseView.InvokeScript("setResponse", _pendingResponseHtml); }
        catch (Exception) { ResponseMode.SelectedIndex = 1; }
    }
    private void ResponseView_LoadCompleted(object sender, NavigationEventArgs e)
    {
        _browserReady = true;
        try { ResponseView.InvokeScript("setResponse", _pendingResponseHtml); }
        catch (Exception) { ResponseMode.SelectedIndex = 1; }
    }
    private void ResponseView_Navigating(object sender, NavigatingCancelEventArgs e)
    {
        if (e.Uri is not null && e.Uri.Scheme != "about") e.Cancel = true;
    }
}
