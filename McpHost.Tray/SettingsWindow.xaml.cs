using System;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;
using McpHost.Core.Element;

namespace McpHost.Tray;

public partial class SettingsWindow : Window, ITelegramLoginPrompt
{
    private readonly SettingsService _settings;
    private readonly SettingsEditor _editor;
    private readonly TelegramSessionManager? _telegram;
    private readonly TelegramBotTokenStore _botTokens = new();
    private readonly TelegramStore _telegramStore = new();
    private readonly ElementClient _elementClient = new();
    private readonly System.Collections.Generic.List<ElementRoomChoice> _elementChoices = [];
    private readonly System.Collections.Generic.HashSet<string> _joinedElementRooms = new(StringComparer.Ordinal);
    private string _elementIdentity = "";
    private bool _elementBusy;
    private readonly System.Collections.Generic.List<TelegramPeerChoice> _peerChoices = [];
    private readonly System.Collections.Generic.Dictionary<int, System.Collections.Generic.HashSet<TelegramPeerChoice>> _folderPeers = [];
    private readonly System.Collections.Generic.HashSet<int> _loadedFolders = [];
    private CancellationTokenSource? _telegramLogin;
    private bool _telegramBusy;
    private string _savedTelegramPhone = "";
    private readonly System.Windows.Threading.DispatcherTimer _telegramStatusTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _refreshing;
    private bool _storageRefreshing;
    private readonly Func<int?>? _hostPort;
    public SettingsWindow() : this(new SettingsService(new SettingsStore())) { }
    public SettingsWindow(SettingsService settings, Func<int?>? hostPort = null,
        TelegramSessionManager? telegram = null)
    {
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        _telegramStatusTimer.Tick += async (_, _) => { RenderTelegramStatus(); await RefreshWatchesAsync(); };
        _telegramStatusTimer.Start();
        Closed += (_, _) => _telegramStatusTimer.Stop();
        _maskTimer.Tick += (_, _) => HideBotToken();
        Deactivated += (_, _) => HideBotToken();
        Closed += (_, _) => { HideBotToken(); WatchSecret.Clear(); BotToken.Clear(); ElementAccessToken.Clear(); _elementClient.Dispose(); };
        _settings = settings;
        _hostPort = hostPort;
        _telegram = telegram;
        var loaded = settings.Reload();
        _editor = new SettingsEditor(settings);
        LoadFields();
        Loaded += async (_, _) => { LoadTelegramConnection(); LoadElementSession(); await RefreshTelegramPeersAsync(); };
        Closed += (_, _) => _telegramLogin?.Cancel();
        SaveButton.IsEnabled = loaded.Success;
        Message.Text = loaded.Success ? "Изменения вступят в силу после сохранения. Токены и вебхуки сохраняются отдельно." : SettingsEditor.ErrorMessage(loaded.Error);
    }
    private void LoadFields()
    {
        var c = _editor.Configuration;
        Port.Text = c.Host.Port.ToString(CultureInfo.InvariantCulture);
        StoragePath.Text = c.Storage.RootPath;
        StorageResolved.Text = "Current: " + ToolStorageService.ResolveRoot(_settings);
        Origins.Text = string.Join(Environment.NewLine, c.Security.AllowedOrigins);
        Demo.IsChecked = c.Modules.Demo;
        TelegramUser.IsChecked = c.Modules.TelegramUser;
        TelegramBot.IsChecked = c.Modules.TelegramBot;
        LoadBotFields(c.TelegramBot ?? new());
        WatchClose.Text = string.Join(", ", c.TelegramWatchCircles.CloseUserIds);
        WatchMiddle.Text = string.Join(", ", c.TelegramWatchCircles.MiddleUserIds);
        WatchCloseDrafts.IsChecked = c.TelegramWatchCircles.AllowCloseDrafts;
        ElementUserEnabled.IsChecked = c.Modules.ElementUser;
        _elementIdentity = c.ElementIdentity;
        _elementChoices.Clear();
        foreach (var room in c.ElementReadAllowlist)
            _elementChoices.Add(new(room.RoomId, "Saved room", false, true,
                c.ElementWriteAllowlist.Any(write => write.RoomId == room.RoomId)));
        foreach (var room in c.ElementWriteAllowlist)
            if (!_elementChoices.Any(item => item.RoomId == room.RoomId))
                _elementChoices.Add(new(room.RoomId, "Saved room", false, false, true));
        RenderElementRooms();
        Office.IsChecked = c.Modules.Office;
        Excel.IsChecked = c.Modules.Excel;
        Word.IsChecked = c.Modules.Word;
        LemonUrl.Text = c.Video.BaseUrl;
        LemonKey.Text = c.Video.ApiKeyEnvironment;
        LemonSpeech.Text = c.Video.AsrModel;
        LemonVision.Text = c.Video.VisionModel;
        LemonRevision.Text = c.Video.VisionRevision;
        LemonLimit.Text = c.Video.VisionLimit.ToString(CultureInfo.InvariantCulture);
        LemonTimeout.Text = c.Video.TimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        LemonLight.IsChecked = c.Video.LightProfile;
        VideoEnabled.IsChecked = c.Modules.Video;
        VideoProxies.IsChecked = c.Video.UseProxies;
        VideoWorkers.Text = c.Video.Workers.ToString(CultureInfo.InvariantCulture);
        VideoHooks.Text = string.Join(Environment.NewLine, c.Video.Webhooks.Select(pair => $"{pair.Key}={pair.Value}"));
        VideoRoots.Text = string.Join(Environment.NewLine, c.Video.Roots.Select(r => $"{r.Id}={r.Path}"));
        TelegramWriteEnabled.IsChecked = c.Modules.WriteEnabled;
        _peerChoices.Clear();
        foreach (var peer in c.TelegramReadAllowlist)
            _peerChoices.Add(new(peer.PeerType, peer.PeerId, "Saved peer", true,
                c.TelegramWriteAllowlist.Any(write => write.PeerId == peer.PeerId && string.Equals(write.PeerType, peer.PeerType, StringComparison.OrdinalIgnoreCase))));
        foreach (var peer in c.TelegramWriteAllowlist)
            if (!_peerChoices.Any(item => item.PeerId == peer.PeerId && string.Equals(item.PeerType, peer.PeerType, StringComparison.OrdinalIgnoreCase)))
                _peerChoices.Add(new(peer.PeerType, peer.PeerId, "Saved peer", false, true));
        RenderTelegramStatus();
        Deadline.Text = c.Runtime.DeadlineSeconds.ToString(CultureInfo.InvariantCulture);
        Parallelism.Text = c.Runtime.Parallelism.ToString(CultureInfo.InvariantCulture);
        Queue.Text = c.Runtime.QueueCapacity.ToString(CultureInfo.InvariantCulture);
        PageSize.Text = c.Runtime.PageSize.ToString(CultureInfo.InvariantCulture);
        MaxPage.Text = c.Runtime.MaxPageSize.ToString(CultureInfo.InvariantCulture);
        MaxMessage.Text = c.Runtime.MaxMessageBytes.ToString(CultureInfo.InvariantCulture);
        Dpapi.IsChecked = _editor.Protection == SecretProtection.DpapiCurrentUser;
        UpdateBotReadiness();
        _savedKeys = _editor.Keys;
        RefreshKeys();
        ListenerNotice.Text = _editor.CanStartListener ? "Ключ приложения или клиента настроен. Запустите сервер из главного окна." : "Для запуска сервера нужен активный ключ приложения или клиента. Настройки остаются доступными.";
    }
    private ImmutableArray<KeySummary> _savedKeys = [];
    private sealed record KeyRow(KeySummary Key, string Status)
    {
        public string Reference => Key.DisplayName is null
            ? $"ID ключа …{Key.ShortId}" : $"{Key.ClientId} · …{Key.ShortId}";
        public string Role => Key.Role == KeyRole.Client ? "Клиент" : "Приложение";
        public string Scopes => Key.Scopes.Length == 0 ? "Нет прав" : Key.Scopes;
    }

    private KeyRow DescribeKey(KeySummary key)
    {
        var state = key.State switch { "revoked" => "Отозван", "expired" => "Истёк", _ => "Действует" };
        var saved = _savedKeys.FirstOrDefault(k => k.KeyId == key.KeyId);
        return new(key, key == saved ? state + Environment.NewLine + "Сохранено" :
            (saved == null && key.State == "active" ? "Новый" : state) + Environment.NewLine + "Не сохранено");
    }

    private void RefreshKeys()
    {
        var selected = (ApplicationKeys.SelectedItem as KeyRow)?.Key.KeyId;
        var rows = _editor.Keys.Where(key => key.Role != KeyRole.Operator).Select(DescribeKey).ToArray();
        ApplicationKeys.ItemsSource = rows;
        ApplicationKeys.SelectedItem = rows.FirstOrDefault(r => r.Key.KeyId == selected);
        OperatorKeys.ItemsSource = _editor.Keys.Where(key => key.Role == KeyRole.Operator).ToArray();
        RenderBotKeys();
        RefreshWatchClients();
    }
    private async void SettingsTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, SettingsTabs) && RevealBot != null) HideBotToken();
        if (!ReferenceEquals(e.Source, SettingsTabs) || !ReferenceEquals(SettingsTabs.SelectedItem, StorageTab) || _settings is null) return;
        await RefreshStorageAsync();
    }
    private async void RefreshStorage_Click(object sender, RoutedEventArgs e) => await RefreshStorageAsync();
    private async Task RefreshStorageAsync()
    {
        if (_storageRefreshing || _settings is null) return;
        _storageRefreshing = true;
        StorageNotice.Text = "Calculating storage usage…";
        try
        {
            var snapshot = await Task.Run(() => ToolStorageService.ReadSummary(_settings));
            StorageResolved.Text = "Current: " + snapshot.RootPath;
            StorageUsage.ItemsSource = snapshot.Tools;
            StorageNotice.Text = snapshot.Available
                ? $"{snapshot.Tools.Length} tool folders. Sizes include nested files; linked directories are skipped."
                : "Storage usage is unavailable. Check this path and folder permissions.";
        }
        catch (Exception) { StorageNotice.Text = "Storage usage is unavailable. Check this path and folder permissions."; }
        finally { _storageRefreshing = false; }
    }
    private void ApplicationKeys_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (RenameConnection is null || DeleteConnection is null) return;
        RenameConnection.IsEnabled = DeleteConnection.IsEnabled = ApplicationKeys.SelectedItem is KeyRow;
    }

    private void RenameConnection_Click(object sender, RoutedEventArgs e)
    {
        if (ApplicationKeys.SelectedItem is KeyRow row) EditKey(row.Key.Role, row.Key, rename: true);
    }

    private void DeleteConnection_Click(object sender, RoutedEventArgs e)
    {
        if (ApplicationKeys.SelectedItem is not KeyRow row) return;
        var key = row.Key;
        var prompt = $"Удалить подключение «{key.Name}» (ID ключа …{key.ShortId})?\n\n" +
            "После сохранения настроек запись исчезнет из списка. При применении настроек ключ перестанет работать, " +
            "его сеансы и подписки завершатся. Другие ключи этого клиента останутся.";
        if (MessageBox.Show(this, prompt, "Удалить подключение", MessageBoxButton.YesNo,
            MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (!_editor.DeleteConnection(key.KeyId))
        {
            Message.Text = "Не удалось удалить выбранное подключение.";
            return;
        }
        ChangeBotKey(key.KeyId);
        RefreshKeys();
        Message.Text = "Подключение удалено из формы. Нажмите «Сохранить настройки» или «Отменить».";
    }

    private void Key_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(ApplicationKeys, source) is DataGridRow) Scopes_Click(sender, e);
    }
    private void Operator_Selected(object sender, SelectionChangedEventArgs e) { }
    private void Changed(bool success)
    {
        Message.Text = success ? "Изменения внесены в форму. Нажмите «Сохранить настройки»." : "Проверьте ID клиента, длину ключа и права.";
        if (success) RefreshKeys();
    }
    private void EditKey(KeyRole role, KeySummary? key = null, bool profile = false, bool rename = false)
    {
        var dialog = new KeyEditorWindow(_editor, role, key, profile, rename) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        if (key != null && !BotKey(_editor.Keys.Single(k => k.KeyId == key.KeyId))) ChangeBotKey(key.KeyId);
        Changed(true);
        if (profile) RefreshWatchClients(_editor.Keys[^1].KeyId);
    }

    private void AddClient_Click(object sender, RoutedEventArgs e) => EditKey(KeyRole.Client);
    private void AddShared_Click(object sender, RoutedEventArgs e) => EditKey(KeyRole.SharedApplication);
    private void PrepareProfile_Click(object sender, RoutedEventArgs e)
    {
        EditKey(KeyRole.Client, profile: true);
    }
    private void AddOperator_Click(object sender, RoutedEventArgs e) => Changed(_editor.AddKey(KeyRole.Operator, "", ""));
    private KeySummary? SelectedKey()
    {
        if (ApplicationKeys.SelectedItem is KeyRow row && row.Key.State == "active") return row.Key;
        Message.Text = "Выберите действующий ключ в таблице.";
        return null;
    }
    private void Scopes_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedKey() is { } key) EditKey(key.Role, key);
    }
    private void Revoke_Click(object sender, RoutedEventArgs e) => ChangeCredential(false);
    private void Rotate_Click(object sender, RoutedEventArgs e) => ChangeCredential(true);
    private void ChangeCredential(bool rotate)
    {
        if (SelectedKey() is not { } key) return;
        var action = rotate ? "Заменить" : "Отозвать";
        if (MessageBox.Show(this, $"{action} ключ «{key.Name}» (…{key.ShortId})? После сохранения его сеансы завершатся.",
            "Ключи и права", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var updated = rotate ? _editor.Rotate(key.KeyId) : _editor.Revoke(key.KeyId);
        if (updated) ChangeBotKey(key.KeyId, rotate ? _editor.Keys[^1].KeyId : null);
        Changed(updated);
    }
    private void RevokeOperator_Click(object sender, RoutedEventArgs e) => Changed(OperatorKeys.SelectedItem is KeySummary key && _editor.Revoke(key.KeyId));
    private void RotateOperator_Click(object sender, RoutedEventArgs e) => Changed(OperatorKeys.SelectedItem is KeySummary key && _editor.Rotate(key.KeyId));

    private async void RefreshTelegramPeers_Click(object sender, RoutedEventArgs e)
    {
        await RefreshTelegramPeersAsync();
    }

    private async Task RefreshTelegramPeersAsync()
    {
        RenderTelegramStatus();
        if (_telegram?.Status.State != "connected")
        {
            ShowFolders([]);
            TelegramPeerNotice.Text = "Подключите Telegram, чтобы загрузить папки и контакты. Сохранённые разрешения можно менять без подключения.";
            return;
        }
        try
        {
            var result = await _telegram.ListFoldersAsync();
            if (!result.IsSuccess || result.Value is null) throw new InvalidOperationException();
            _folderPeers.Clear(); _loadedFolders.Clear();
            ShowFolders(result.Value);
            await LoadSelectedFolderAsync();
        }
        catch (Exception)
        {
            TelegramPeerNotice.Text = "Telegram folders could not be refreshed. Saved selections remain available.";
            ShowFolders([]);
        }
    }

    private void ShowFolders(System.Collections.Generic.IReadOnlyList<TelegramFolderSummary> folders)
    {
        TelegramFolders.Items.Clear();
        foreach (var folder in folders.Append(new(-1, "Saved permissions")))
        {
            var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = false, CanUserAddRows = false,
                CanUserDeleteRows = false, RowHeight = 25, Height = 640, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            grid.Columns.Add(new DataGridTextColumn { Header = "Contact", Binding = new System.Windows.Data.Binding(nameof(TelegramPeerChoice.Display)), Width = new DataGridLength(1, DataGridLengthUnitType.Star), IsReadOnly = true });
            grid.Columns.Add(new DataGridCheckBoxColumn { Header = new TextBlock { Text = "Read", Foreground = System.Windows.Media.Brushes.RoyalBlue }, Binding = new System.Windows.Data.Binding(nameof(TelegramPeerChoice.IsRead)) { Mode = System.Windows.Data.BindingMode.TwoWay, UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged }, Width = 65,
                ElementStyle = CheckStyle(System.Windows.Media.Brushes.RoyalBlue), EditingElementStyle = CheckStyle(System.Windows.Media.Brushes.RoyalBlue) });
            grid.Columns.Add(new DataGridCheckBoxColumn { Header = new TextBlock { Text = "Write", Foreground = System.Windows.Media.Brushes.IndianRed }, Binding = new System.Windows.Data.Binding(nameof(TelegramPeerChoice.IsWrite)) { Mode = System.Windows.Data.BindingMode.TwoWay, UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged }, Width = 65,
                ElementStyle = CheckStyle(System.Windows.Media.Brushes.IndianRed), EditingElementStyle = CheckStyle(System.Windows.Media.Brushes.IndianRed) });
            grid.Columns.Add(new DataGridTextColumn { Header = "Active watches", IsReadOnly = true, Width = 130,
                Binding = new System.Windows.Data.Binding(nameof(TelegramPeerChoice.WatchCount)) });
            grid.RowDetailsTemplate = (DataTemplate)FindResource("PeerWatches");
            grid.RowDetailsVisibilityMode = DataGridRowDetailsVisibilityMode.VisibleWhenSelected;
            TelegramFolders.Items.Add(new TabItem { Header = folder.Title, Tag = folder.Id, Content = grid });
        }
        if (TelegramFolders.Items.Count > 0) TelegramFolders.SelectedIndex = 0;
    }
    private static Style CheckStyle(System.Windows.Media.Brush color)
    {
        var style = new Style(typeof(CheckBox));
        style.Setters.Add(new Setter(CheckBox.HorizontalAlignmentProperty, HorizontalAlignment.Center));
        style.Setters.Add(new Setter(CheckBox.ForegroundProperty, color));
        style.Setters.Add(new Setter(CheckBox.BorderBrushProperty, color));
        return style;
    }
    private async void TelegramFolder_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source == TelegramFolders) await LoadSelectedFolderAsync();
    }
    private async Task LoadSelectedFolderAsync()
    {
        if (TelegramFolders.SelectedItem is not TabItem tab || tab.Tag is not int id || tab.Content is not DataGrid grid) return;
        if (id == -1) { grid.ItemsSource = _peerChoices.Where(p => p.IsRead || p.IsWrite).OrderBy(p => p.Title).ToArray(); return; }
        if (_telegram?.Status.State != "connected") { grid.ItemsSource = _peerChoices.OrderBy(p => p.Title).ToArray(); return; }
        if (_loadedFolders.Contains(id)) { grid.ItemsSource = _folderPeers[id].OrderBy(p => p.Title).ToArray(); return; }
        TelegramPeerNotice.Text = "Loading contacts…";
        try
        {
            var account = _telegram.ConnectedAccountId;
            var members = new System.Collections.Generic.HashSet<TelegramPeerChoice>();
            string? cursor = null;
            do
            {
                var page = await _telegram.ListDialogsAsync(new(100, cursor, id));
                if (!page.IsSuccess || page.Value is null) throw new InvalidOperationException();
                foreach (var dialog in page.Value.Dialogs)
                {
                    if (!_botPeersComplete && account is not null && _pickerAccount == account &&
                        TelegramBotPeer.FromDialog(dialog) is { } peer)
                        _botPeers[peer.Id] = peer;
                    var display = TelegramBotPeer.FromDialog(dialog)?.DisplayName ?? dialog.Title;
                    var choice = _peerChoices.FirstOrDefault(item => item.PeerId == dialog.PeerId && string.Equals(item.PeerType, dialog.PeerType, StringComparison.OrdinalIgnoreCase));
                    if (choice is null) { choice = new(dialog.PeerType, dialog.PeerId, display, false, false); _peerChoices.Add(choice); }
                    else choice.Title = display;
                    members.Add(choice);
                }
                cursor = page.Value.NextCursor;
            } while (cursor is not null);
            ShowBotSelections();
            _folderPeers[id] = members; _loadedFolders.Add(id);
            grid.ItemsSource = members.OrderBy(p => p.Title, StringComparer.OrdinalIgnoreCase).ToArray();
            TelegramPeerNotice.Text = $"{members.Count} contacts in this folder. Scroll the list to see more.";
        }
        catch (Exception) { TelegramPeerNotice.Text = "Contacts could not be loaded. Saved permissions remain available."; grid.ItemsSource = _peerChoices.Where(p => p.IsRead || p.IsWrite).ToArray(); }
    }
    public sealed class TelegramPeerChoice(string peerType, long peerId, string title, bool isRead, bool isWrite) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public string PeerType { get; } = peerType;
        public long PeerId { get; } = peerId;
        public string Title { get; set; } = title;
        private bool _read = isRead, _write = isWrite;
        public bool IsRead { get => _read; set { _read = value; PropertyChanged?.Invoke(this, new(nameof(IsRead))); } }
        public bool IsWrite { get => _write; set { _write = value; PropertyChanged?.Invoke(this, new(nameof(IsWrite))); } }
        public string Display => $"{Title} ({PeerType} {PeerId})";
        public WatchLine[] Watches { get; private set; } = [];
        public int WatchCount => Watches.Count(w => w.Info.State == "active");
        public void SetWatches(WatchLine[] watches)
        {
            if (Watches.SequenceEqual(watches)) return;
            Watches = watches;
            PropertyChanged?.Invoke(this, new(nameof(Watches)));
            PropertyChanged?.Invoke(this, new(nameof(WatchCount)));
        }
    }
    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(Port.Text, out var port) || !int.TryParse(Deadline.Text, out var deadline) ||
            !int.TryParse(Parallelism.Text, out var parallelism) || !int.TryParse(Queue.Text, out var queue) ||
            !int.TryParse(PageSize.Text, out var page) || !int.TryParse(MaxPage.Text, out var maxPage) || !int.TryParse(MaxMessage.Text, out var maxMessage))
        { Message.Text = "Порт и ограничения должны быть целыми числами в указанных диапазонах."; return; }
        if (!TryReadBotFields(out var botSettings)) return;
        if (LemonOptions() is not { } videoOptions)
        {
            OpenPage(LemonadeTab);
            Message.Text = "Проверьте локальный адрес Lemonade, таймаут и лимит просмотров.";
            return;
        }
        var hooks = VideoHooks.Text.Split(['\r','\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('=', 2, StringSplitOptions.TrimEntries)).ToArray();
        if (!int.TryParse(VideoWorkers.Text, out var videoWorkers) || videoWorkers is < 1 or > 5 ||
            hooks.Any(pair => pair.Length != 2) || hooks.DistinctBy(pair => pair[0]).Count() != hooks.Length)
        {
            OpenPage(PoliciesTab);
            Message.Text = "Для Video укажите от 1 до 5 заданий и уникальные пары клиент=получатель.";
            return;
        }
        if (!TryBotIds(WatchClose.Text, out var close) || !TryBotIds(WatchMiddle.Text, out var middle) ||
            close.Concat(middle).Any(id => id <= 0 || id == _telegram?.ConnectedAccountId) ||
            close.Union(middle).Count() != close.Length + middle.Length)
        {
            OpenPage(TelegramUserTab);
            SenderCircles.IsExpanded = true;
            ScrollToHeading(SenderCircles, TelegramUserTab);
            Message.Text = "Настройки не сохранены. Укажите в кругах уникальные положительные ID без владельца и пересечений.";
            return;
        }
        SaveButton.IsEnabled = false;
        try
        {
            // An invalid old bot configuration can prevent constructing the reload client.
            // It must not prevent the user from saving the corrected configuration.
            using var host = TryCreateReloadClient();
            _editor.Configuration = _editor.Configuration with
            {
                Host = _editor.Configuration.Host with { Port = port },
                Storage = new ToolStorageSettings { RootPath = StoragePath.Text.Trim() },
                Video = videoOptions with
                {
                    UseProxies = VideoProxies.IsChecked == true,
                    Workers = videoWorkers,
                    Webhooks = hooks.ToImmutableDictionary(pair => pair[0], pair => pair[1]),
                    Roots = [.. VideoRoots.Text.Split(['\r','\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(line => line.Split('=', 2, StringSplitOptions.TrimEntries))
                        .Select(pair => new VideoRoot(pair[0], pair.ElementAtOrDefault(1) ?? ""))]
                },
                TelegramBot = botSettings,
                TelegramWatchCircles = new() { CloseUserIds = close, MiddleUserIds = middle,
                    AllowCloseDrafts = WatchCloseDrafts.IsChecked == true },
                Modules = _editor.Configuration.Modules with
                {
                    Demo = Demo.IsChecked == true,
                    Video = VideoEnabled.IsChecked == true,
                    TelegramUser = TelegramUser.IsChecked == true,
                    TelegramBot = TelegramBot.IsChecked == true, Office = Office.IsChecked == true,
                    ElementUser = ElementUserEnabled.IsChecked == true,
                    Excel = Excel.IsChecked == true, Word = Word.IsChecked == true, Playwright = false,
                    WriteEnabled = TelegramWriteEnabled.IsChecked == true
                },
                Runtime = new RuntimeLimits { DeadlineSeconds = deadline, Parallelism = parallelism, QueueCapacity = queue, PageSize = page, MaxPageSize = maxPage, MaxMessageBytes = maxMessage },
                Security = new SecurityPolicy { AllowedOrigins = Origins.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToImmutableArray() },
                TelegramReadAllowlist = _peerChoices.Where(peer => peer.IsRead)
                    .Select(peer => new TelegramPeerAllowEntry(peer.PeerType, peer.PeerId)).ToImmutableArray(),
                TelegramWriteAllowlist = _peerChoices.Where(peer => peer.IsWrite)
                    .Select(peer => new TelegramPeerAllowEntry(peer.PeerType, peer.PeerId)).ToImmutableArray(),
                ElementReadAllowlist = _elementChoices.Where(room => room.IsRead)
                    .Select(room => new ElementRoomAllowEntry(room.RoomId)).ToImmutableArray(),
                ElementWriteAllowlist = _elementChoices.Where(room => room.IsWrite)
                    .Select(room => new ElementRoomAllowEntry(room.RoomId)).ToImmutableArray(),
                ElementIdentity = _elementIdentity
            };
            _editor.Protection = Dpapi.IsChecked == true ? SecretProtection.DpapiCurrentUser : SecretProtection.None;
            if (_editor.TelegramBotValidationError is { } botError)
            { Message.Text = botError; return; }
            if (!_editor.EnsureNewModuleProfiles())
            { Message.Text = "Не удалось создать профиль для включённого модуля. Проверьте ключи и права."; return; }
            var saved = _editor.Save();
            if (!saved.Success) { Message.Text = SettingsEditor.ErrorMessage(saved.Error); return; }
            var requested = _editor.Configuration.Modules.TelegramBot;
            if (!_settings.Reload().Success || _settings.Desired.Configuration.Modules.TelegramBot != requested)
            {
                OpenPage(BotTab);
                UpdateBotReadiness();
                Message.Text = "Не удалось подтвердить сохранение флага Telegram Bot. Проверьте доступ к файлу настроек и повторите сохранение.";
                return;
            }
            Close();
            if (host != null) await host.ReloadAsync();
        }
        catch (Exception) { Message.Text = "Не удалось применить настройки. Загрузите их заново и повторите попытку."; }
        finally { SaveButton.IsEnabled = true; }
    }
    private SettingsHostClient? TryCreateReloadClient()
    {
        try { return new SettingsHostClient(_settings, _hostPort?.Invoke()); }
        catch (InvalidOperationException) { return null; }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private void Discard_Click(object sender, RoutedEventArgs e)
    {
        var result = _settings.Reload();
        SaveButton.IsEnabled = result.Success;
        if (!result.Success) { Message.Text = SettingsEditor.ErrorMessage(result.Error); return; }
        _editor.Reset();
        Close();
    }
    private VideoSettings? LemonOptions()
    {
        if (!int.TryParse(LemonTimeout.Text,out var seconds) || seconds is <1 or >1800 ||
            !int.TryParse(LemonLimit.Text,out var limit) || limit<0 ||
            !Uri.TryCreate(LemonUrl.Text.Trim(),UriKind.Absolute,out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.Host is not ("127.0.0.1" or "localhost" or "[::1]") ||
            uri.UserInfo!="" || uri.Query!="" || uri.Fragment!="") return null;
        return _editor.Configuration.Video with
        {
            BaseUrl=LemonUrl.Text.Trim(), ApiKeyEnvironment=LemonKey.Text.Trim(), TimeoutSeconds=seconds,
            AsrModel=LemonSpeech.Text.Trim(),VisionModel=LemonVision.Text.Trim(),VisionLimit=limit,
            VisionRevision=LemonRevision.Text.Trim(),LightProfile=LemonLight.IsChecked==true
        };
    }
    private async void RefreshModels_Click(object sender,RoutedEventArgs e)
    {
        if (LemonOptions() is not { } options)
        { LemonStatus.Text="Проверьте локальный адрес API, таймаут и лимит."; return; }
        RefreshModels.IsEnabled=false;
        LemonStatus.Text="Проверяем локальный сервер…";
        try
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var models=await McpHost.Core.Modules.VideoModule.InstalledModels(options,timeout.Token);
            if (options.BaseUrl!=LemonUrl.Text.Trim()) { LemonStatus.Text="Адрес изменился. Обновите список."; return; }
            string speech=LemonSpeech.Text,vision=LemonVision.Text;
            LemonSpeech.ItemsSource=models.Speech;
            LemonVision.ItemsSource=models.Vision;
            LemonSpeech.Text=speech;
            LemonVision.Text=vision;
            LemonStatus.Text=$"Сервер доступен. Для речи найдено {models.Speech.Length}, для Vision — {models.Vision.Length}. Можно ввести ID вручную.";
        }
        catch (Exception) { LemonStatus.Text="Нет ответа со списком моделей. Проверьте запуск Lemonade, адрес API и доступ."; }
        finally { RefreshModels.IsEnabled=true; }
    }

    public void SelectTelegramPage() => OpenPage(TelegramUserTab);

    private void OpenPage(TabItem tab)
    {
        SectionSearch.Clear();
        tab.IsSelected = true;
        tab.BringIntoView();
    }

    private void GoToPage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string name } && FindName(name) is TabItem tab) OpenPage(tab);
    }

    private void SectionSearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (SettingsTabs is null) return;
        var term = SectionSearch.Text.Trim();
        SearchHint.Visibility = term.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearSearch.Visibility = term.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        TabItem? first = null;
        foreach (TabItem tab in SettingsTabs.Items)
        {
            var matches = $"{tab.Header} {tab.ToolTip}".Contains(term, StringComparison.OrdinalIgnoreCase);
            tab.Visibility = matches ? Visibility.Visible : Visibility.Collapsed;
            if (matches) first ??= tab;
        }
        NoSections.Visibility = first is null ? Visibility.Visible : Visibility.Collapsed;
        if (first is not null && SettingsTabs.SelectedItem is not TabItem { Visibility: Visibility.Visible })
            first.IsSelected = true;
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e) => SectionSearch.Clear();

    private void SectionSearch_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape) { SectionSearch.Clear(); e.Handled = true; }
        if (e.Key == System.Windows.Input.Key.Enter && SettingsTabs.SelectedItem is TabItem tab)
        { OpenPage(tab); tab.Focus(); e.Handled = true; }
    }
    private void ConfigureTelegram_Click(object sender, RoutedEventArgs e)
    {
        var show = TelegramConnectionFields.Visibility != Visibility.Visible;
        TelegramConnectionFields.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ConfigureTelegramButton.Content = show ? "Скрыть подключение" : "Настроить подключение";
        if (show) TelegramApiId.Focus();
    }
    private void LoadTelegramConnection()
    {
        try
        {
            var settings = _telegramStore.LoadSettings();
            TelegramApiId.Text = settings?.ApiId.ToString(CultureInfo.InvariantCulture) ?? "";
            TelegramApiHash.Text = settings?.ApiHash.Reveal() ?? "";
            TelegramPhone.Text = settings?.Phone.Reveal() ?? "";
            _savedTelegramPhone = TelegramPhone.Text;
            TelegramRestore.IsChecked = settings?.RestoreOnStartup ?? false;
            TelegramConnectionNotice.Text = settings is null ? "Подключение пока не настроено." : "Подключение загружено из защищённого хранилища.";
        }
        catch (Exception) { TelegramConnectionNotice.Text = "Не удалось загрузить сохранённое подключение."; }
        RenderTelegramStatus();
    }
    private void RenderTelegramStatus()
    {
        SyncBotAccount();
        var status = _telegram?.Status;
        TelegramStatus.Text = status is null ? "Подключение недоступно" : status.Error == TelegramError.StorageUnavailable
            ? "Хранилище сеанса Telegram недоступно. Возможно, его использует другой процесс."
            : status.State == "connected" ? $"Telegram подключён · {_savedTelegramPhone}"
            : $"Telegram: {status.State}" + (status.Error == TelegramError.None ? "" : $" ({status.Error})");
        SaveTelegramCredentials.IsEnabled = !_telegramBusy;
        LoginTelegram.IsEnabled = !_telegramBusy;
        DisconnectTelegram.IsEnabled = !_telegramBusy && status?.State == "connected";
        LogoutTelegram.IsEnabled = !_telegramBusy;
        TestTelegram.IsEnabled = !_telegramBusy && status?.State == "connected";
        CancelTelegram.IsEnabled = _telegramLogin is not null;
    }
    private async void SaveTelegram_Click(object sender, RoutedEventArgs e)
    {
        if (_telegram is null || _telegramBusy) return;
        if (!int.TryParse(TelegramApiId.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        { TelegramConnectionNotice.Text = "Enter a valid api_id."; return; }
        var settings = new TelegramSettings { ApiId = id, ApiHash = SecretValue.FromValue(TelegramApiHash.Text), Phone = SecretValue.FromValue(TelegramPhone.Text), RestoreOnStartup = TelegramRestore.IsChecked == true };
        if (!settings.IsValid) { TelegramConnectionNotice.Text = "Check api_id, 32-character api_hash and international phone number."; return; }
        _telegramBusy = true; RenderTelegramStatus();
        try
        {
            await _telegram.ConfigureAsync(settings);
            if (_telegram.Status.Error == TelegramError.None) _savedTelegramPhone = settings.Phone.Reveal();
            TelegramConnectionNotice.Text = _telegram.Status.Error == TelegramError.None ? "Connection saved. Login to connect." : "Connection could not be saved.";
        }
        finally { _telegramBusy = false; RenderTelegramStatus(); }
    }
    private async void LoginTelegram_Click(object sender, RoutedEventArgs e)
    {
        if (_telegram is null || _telegramBusy) return;
        using var cancel = new CancellationTokenSource();
        _telegramLogin = cancel; _telegramBusy = true; RenderTelegramStatus();
        try
        {
            await _telegram.LoginAsync(this, cancel.Token);
            TelegramConnectionNotice.Text = _telegram.Status.State == "connected" ?
                "Connected to Telegram. The connection is shared with the MCP host when it runs." : $"Login ended: {_telegram.Status.Error}.";
        }
        catch (OperationCanceledException) { TelegramConnectionNotice.Text = "Login cancelled."; }
        finally { _telegramLogin = null; _telegramBusy = false; RenderTelegramStatus(); if (_telegram.Status.State == "connected") await RefreshTelegramPeersAsync(); }
    }
    private void CancelTelegram_Click(object sender, RoutedEventArgs e) => _telegramLogin?.Cancel();
    private async void DisconnectTelegram_Click(object sender, RoutedEventArgs e)
    {
        if (_telegram is null || _telegramBusy) return;
        _telegramBusy = true; RenderTelegramStatus();
        try { await _telegram.SuspendAsync(); TelegramConnectionNotice.Text = "Disconnected. Saved session is kept for reconnect."; }
        finally { _telegramBusy = false; RenderTelegramStatus(); }
    }
    private async void LogoutTelegram_Click(object sender, RoutedEventArgs e)
    {
        if (_telegram is null || _telegramBusy) return;
        _telegramBusy = true; RenderTelegramStatus();
        try
        {
            await _telegram.LogoutAsync(); TelegramConnectionNotice.Text = "Local session removed.";
        }
        finally { _telegramBusy = false; RenderTelegramStatus(); }
    }
    private async void TestTelegram_Click(object sender, RoutedEventArgs e)
    {
        if (_telegram is null || _telegramBusy) return;
        _telegramBusy = true; RenderTelegramStatus();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var result = await _telegram.GetMeAsync(timeout.Token);
            TelegramConnectionNotice.Text = result.IsSuccess && result.Value is { } me
                ? $"Подключён @{me.Username ?? "(no username)"} · ID {me.Id}."
                : "Telegram connection test failed. Check login and network.";
        }
        catch (Exception) { TelegramConnectionNotice.Text = "Telegram connection test failed. Check login and network."; }
        finally { _telegramBusy = false; RenderTelegramStatus(); }
    }
    public async Task<string> RequestAsync(TelegramPrompt prompt, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await Dispatcher.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var label = prompt switch { TelegramPrompt.VerificationCode => "Verification code", TelegramPrompt.Password => "Two-step verification password", TelegramPrompt.Email => "Login email", _ => "Email verification code" };
            var secret = new PasswordBox { Margin = new Thickness(0, 12, 0, 12), MaxLength = 512 };
            var submit = new Button { Content = "Continue", IsDefault = true, Padding = new Thickness(12, 6, 12, 6) };
            var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal }; buttons.Children.Add(submit); buttons.Children.Add(cancel);
            var panel = new StackPanel { Margin = new Thickness(24) }; panel.Children.Add(new TextBlock { Text = label }); panel.Children.Add(secret); panel.Children.Add(buttons);
            var dialog = new Window { Owner = this, Title = "Telegram login", Content = panel, Width = 410, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            submit.Click += (_, _) => { if (secret.Password.Length != 0) dialog.DialogResult = true; };
            dialog.Loaded += (_, _) => secret.Focus();
            using var registration = cancellationToken.Register(() => Dispatcher.BeginInvoke(new Action(() => { if (dialog.IsVisible) dialog.Close(); })));
            try { if (dialog.ShowDialog() != true) throw new OperationCanceledException(); cancellationToken.ThrowIfCancellationRequested(); return secret.Password; }
            finally { secret.Clear(); }
        });
    }
    private void SaveBotToken_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            HideBotToken();
            var token = BotToken.Password;
            if (_bots.FirstOrDefault(b => b != _activeBot && _botTokens.SameBot(b.Profile.TokenSlot, token)) is { } other)
            { BotTokenNotice.Text = $"Этот бот уже есть в списке под именем «{other.Label}»."; return; }
            if (_botTokens.HasToken(SelectedBotSlot) && MessageBox.Show(this,
                $"Заменить токен бота «{_activeBot?.Label}»?", "Telegram Bot", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            _botTokens.Save(SelectedBotSlot, token);
            RefreshTokenStatus();
            BotTokenNotice.Text = "Токен сохранён. Проверьте подключение.";
        }
        catch (Exception) { BotTokenNotice.Text = "Не удалось сохранить токен. Проверьте формат и хранилище."; }
        finally { BotToken.Clear(); }
    }
    private void RemoveBotToken_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, $"Удалить токен бота «{_activeBot?.Label}»?", "Telegram Bot", MessageBoxButton.YesNo,
            MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { _botTokens.Clear(SelectedBotSlot); RefreshTokenStatus(); BotTokenNotice.Text = "Токен удалён."; }
        catch (Exception) { BotTokenNotice.Text = "Не удалось удалить токен."; }
        finally { BotToken.Clear(); }
    }
    private async void TestBotToken_Click(object sender, RoutedEventArgs e)
    {
        if (HasTokenInput())
        {
            BotTokenNotice.Text = "Проверяется сохранённый токен. Сохраните новый токен или очистите поле.";
            return;
        }
        BotEditor.IsEnabled = false;
        BotTokenNotice.Text = "Проверка подключения…";
        try
        {
            var slot = SelectedBotSlot;
            var bot = new TelegramBotManager(_botTokens, _telegram?.ApiGate ?? new TelegramApiGate(), tokenSlot: () => slot);
            using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
            var result = await bot.GetMeAsync(timeout.Token);
            BotTokenNotice.Text = result.IsSuccess && result.Value is { } me
                ? $"Бот подключён · @{me.Username ?? "(без имени)"} · ID {me.Id}."
                : result.Error == TelegramApiError.SessionRevoked
                    ? "Telegram отклонил токен или слот пуст. Сохраните токен и повторите проверку."
                    : "Не удалось подключиться. Проверьте токен и сеть.";
        }
        catch (Exception) { BotTokenNotice.Text = "Не удалось подключиться. Проверьте токен и сеть."; }
        finally { BotEditor.IsEnabled = true; }
    }
    private void LoadElementSession()
    {
        try
        {
            var saved = _elementClient.Credentials;
            ElementHomeserver.Text = saved?.Homeserver ?? "";
            ElementStatus.Text = saved is null ? "Element is not connected." :
                $"Аккаунт {saved.UserId} · устройство {saved.DeviceId}. Выберите комнаты и сохраните настройки.";
        }
        catch (Exception) { ElementStatus.Text = "Protected Element session could not be loaded."; }
    }
    private void RenderElementRooms()
    {
        ElementRooms.ItemsSource = null;
        ElementRooms.ItemsSource = _elementChoices.OrderBy(room => room.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }
    private void ElementConnected(ElementCredentials account)
    {
        if (_elementIdentity != account.Identity)
        {
            _elementChoices.Clear();
            _joinedElementRooms.Clear();
        }
        _elementIdentity = account.Identity;
        ElementHomeserver.Text = account.Homeserver;
        ElementStatus.Text = $"Подключён {account.UserId} · устройство {account.DeviceId}. Обновите комнаты и сохраните настройки.";
        RenderElementRooms();
    }
    private async void ElementSso_Click(object sender, RoutedEventArgs e)
    {
        if (_elementBusy) return;
        var homeserver = ElementHomeserver.Text.Trim();
        if (!ElementClient.ValidHomeserver(homeserver))
        { ElementStatus.Text = "Enter the HTTPS Matrix homeserver URL."; return; }
        _elementBusy = true;
        ElementStatus.Text = $"Checking Matrix SSO on {new Uri(homeserver).Host}…";
        var stage = "homeserver discovery";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            try { await _elementClient.ProbeAsync(homeserver, timeout.Token); }
            catch (ElementApiException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound)
            {
                var discovered = await _elementClient.DiscoverHomeserverAsync(homeserver, timeout.Token);
                if (discovered is null)
                { ElementStatus.Text = "No Matrix homeserver was found at this URL or through Matrix discovery."; return; }
                if (!string.Equals(discovered, homeserver.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) &&
                    MessageBox.Show(this, $"Use the discovered Matrix homeserver {discovered}?",
                        "Confirm Matrix homeserver", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                { ElementStatus.Text = "Matrix homeserver selection was cancelled."; return; }
                homeserver = discovered;
                ElementHomeserver.Text = homeserver;
            }
            stage = "login capabilities";
            if (!await _elementClient.SupportsSsoAsync(homeserver, timeout.Token))
            { ElementStatus.Text = "This homeserver does not advertise Matrix SSO."; return; }
            stage = "local callback setup";
            using var callback = new ElementSsoCallback();
            var login = ElementClient.SsoRedirect(homeserver, callback.RedirectUri);
            stage = "opening the system browser";
            var browserOpened = false;
            try { browserOpened = Process.Start(new ProcessStartInfo(login.ToString()) { UseShellExecute = true }) is not null; }
            catch (Exception) { }
            var linkCopied = false;
            try { Clipboard.SetText(login.ToString()); linkCopied = true; }
            catch (Exception) when (browserOpened) { }
            ElementStatus.Text = browserOpened
                ? linkCopied ? "Complete corporate sign-in in the browser. If it did not open, paste the copied SSO link."
                    : "Complete corporate sign-in in the browser."
                : "The browser did not open. Paste the copied SSO link into the system browser.";
            stage = "waiting for browser sign-in";
            var loginToken = await callback.WaitForTokenAsync(timeout.Token);
            stage = "Matrix login token exchange";
            var account = await _elementClient.LoginWithTokenAsync(homeserver, loginToken, timeout.Token);
            ElementConnected(account);
            await RefreshElementRoomsAsync();
        }
        catch (OperationCanceledException) { ElementStatus.Text = "Element login timed out or was cancelled."; }
        catch (ElementApiException ex)
        { ElementStatus.Text = $"Matrix SSO failed during {stage} (HTTP {(int)ex.Status}). Check the homeserver URL and corporate policy."; }
        catch (System.Net.Http.HttpRequestException ex)
        {
            var reason = ex.HttpRequestError switch
            {
                System.Net.Http.HttpRequestError.NameResolutionError => "DNS lookup failed",
                System.Net.Http.HttpRequestError.SecureConnectionError => "TLS connection failed",
                System.Net.Http.HttpRequestError.ProxyTunnelError => "proxy connection failed",
                System.Net.Http.HttpRequestError.ConnectionError => "network connection failed",
                System.Net.Http.HttpRequestError.InvalidResponse => "invalid HTTP response",
                _ => "network request failed"
            };
            ElementStatus.Text = $"Matrix SSO failed during {stage}: {reason}. Check the homeserver URL and corporate network.";
        }
        catch (System.Text.Json.JsonException)
        { ElementStatus.Text = $"Matrix SSO failed during {stage}: invalid Matrix response."; }
        catch (InvalidDataException)
        { ElementStatus.Text = $"Matrix SSO failed during {stage}: invalid homeserver discovery response."; }
        catch (Exception)
        { ElementStatus.Text = $"Matrix SSO failed during {stage}. Check the homeserver URL and corporate policy."; }
        finally { _elementBusy = false; }
    }
    private async void ElementToken_Click(object sender, RoutedEventArgs e)
    {
        if (_elementBusy) return;
        var homeserver = ElementHomeserver.Text.Trim();
        var token = ElementAccessToken.Password;
        ElementAccessToken.Clear();
        if (!ElementClient.ValidHomeserver(homeserver) || string.IsNullOrWhiteSpace(token))
        { ElementStatus.Text = "Enter the HTTPS homeserver and a valid access token."; return; }
        _elementBusy = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var account = await _elementClient.ImportTokenAsync(homeserver, token, timeout.Token);
            ElementConnected(account);
            await RefreshElementRoomsAsync();
        }
        catch (Exception) { ElementStatus.Text = "Token connection failed. Check the homeserver, token and corporate policy."; }
        finally { _elementBusy = false; }
    }
    private async void ElementRefresh_Click(object sender, RoutedEventArgs e) => await RefreshElementRoomsAsync();
    private async Task RefreshElementRoomsAsync()
    {
        ElementStatus.Text = "Loading joined Matrix rooms…";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var rooms = await _elementClient.ListRoomsAsync(timeout.Token);
            _joinedElementRooms.Clear();
            foreach (var room in rooms)
            {
                _joinedElementRooms.Add(room.RoomId);
                var choice = _elementChoices.FirstOrDefault(item => item.RoomId == room.RoomId);
                if (choice is null) _elementChoices.Add(new(room.RoomId, room.Name, room.Encrypted, false, false));
                else { choice.Name = room.Name; choice.Encrypted = room.Encrypted; }
            }
            RenderElementRooms();
            ElementStatus.Text = $"Загружено комнат — {rooms.Count}. Выберите комнаты и сохраните настройки.";
        }
        catch (Exception) { ElementStatus.Text = "Rooms could not be loaded. Saved permissions remain visible."; }
    }
    private async void ElementAddRoom_Click(object sender, RoutedEventArgs e)
    {
        var id = ElementManualRoom.Text.Trim();
        if (id.Length is < 3 or > 255 || !id.StartsWith('!') || id.IndexOf(':') < 2 ||
            id.LastIndexOf(':') == id.Length - 1 || id.Any(char.IsWhiteSpace))
        { ElementStatus.Text = "Enter a valid Matrix room ID."; return; }
        if (!_joinedElementRooms.Contains(id)) await RefreshElementRoomsAsync();
        if (!_joinedElementRooms.Contains(id))
        { ElementStatus.Text = "This account has not joined that room."; return; }
        var choice = _elementChoices.FirstOrDefault(item => item.RoomId == id);
        if (choice is null) { choice = new(id, id, false, false, false); _elementChoices.Add(choice); }
        choice.IsRead = true;
        RenderElementRooms();
        ElementStatus.Text = "Комната выбрана. Сохраните настройки.";
    }
    private async void ElementLogout_Click(object sender, RoutedEventArgs e)
    {
        if (_elementBusy || MessageBox.Show(this,
            "Выйти из Element и удалить локальный сеанс? При сохранении настроек разрешения комнат будут сброшены.",
            "Element logout", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _elementBusy = true;
        try
        {
            await _elementClient.LogoutAsync();
            _elementIdentity = "";
            _elementChoices.Clear();
            _joinedElementRooms.Clear();
            RenderElementRooms();
            ElementStatus.Text = "Сеанс Element удалён. Сохраните настройки, чтобы сбросить разрешения комнат.";
        }
        catch (Exception) { ElementStatus.Text = "Element logout could not be completed. Check connection and retry."; }
        finally { _elementBusy = false; }
    }
    public sealed class ElementRoomChoice(string roomId, string name, bool encrypted, bool isRead, bool isWrite)
        : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public string RoomId { get; } = roomId;
        public string Name { get; set; } = name;
        public bool Encrypted { get; set; } = encrypted;
        private bool _read = isRead, _write = isWrite;
        public bool IsRead { get => _read; set { _read = value; PropertyChanged?.Invoke(this, new(nameof(IsRead))); } }
        public bool IsWrite { get => _write; set { _write = value; PropertyChanged?.Invoke(this, new(nameof(IsWrite))); } }
    }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshSessionsAsync();
    private async Task RefreshSessionsAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            using var host = new SettingsHostClient(_settings, _hostPort?.Invoke());
            var result = await host.ListAsync();
            Sessions.ItemsSource = result.Sessions;
            SessionNotice.Text = result.Available ? (result.Sessions.Length == 0 ? "No active MCP sessions." : "Active sessions refreshed. Revoked-key sessions are excluded.") : "Session list unavailable. Start the host from the main window and configure a local operator key.";
        }
        catch (Exception) { Sessions.ItemsSource = null; SessionNotice.Text = "Session list unavailable."; }
        finally { _refreshing = false; }
    }
}
