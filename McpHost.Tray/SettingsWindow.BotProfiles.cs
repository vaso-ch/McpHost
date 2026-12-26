using System;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using McpHost.Core.Settings;

namespace McpHost.Tray;

public partial class SettingsWindow
{
    private sealed class BotRow(TelegramBotProfile profile) : INotifyPropertyChanged
    {
        public TelegramBotProfile Profile { get; private set; } = profile;
        public string Label => string.IsNullOrWhiteSpace(Profile.Name) ? "Без названия" : Profile.Name;
        public string State { get; private set; } = "";
        public event PropertyChangedEventHandler? PropertyChanged;

        internal void Edit(TelegramBotProfile value)
        {
            Profile = value;
            PropertyChanged?.Invoke(this, new(nameof(Label)));
        }

        internal void SetState(string state)
        {
            State = state;
            PropertyChanged?.Invoke(this, new(nameof(State)));
        }
    }

    private readonly ObservableCollection<BotRow> _bots = [];
    private BotRow? _activeBot;
    private bool _changingBot;
    private string SelectedBotSlot => _activeBot?.Profile.TokenSlot ?? "";

    private static bool BotKey(KeySummary key) => key.Role != KeyRole.Operator && key.State == "active" &&
        key.Scopes.Split(Environment.NewLine).Any(s => s is "telegram_bot:read" or "telegram_bot:write");

    private void LoadProfiles(TelegramBotSettings settings)
    {
        _changingBot = true;
        try
        {
            _bots.Clear();
            foreach (var profile in settings.Profiles.IsDefault ? [] : settings.Profiles)
            {
                if (profile == null) continue;
                // Preserve existing scoped clients when upgrading a single-bot file.
                var links = settings.Bots == null ? _editor.Keys.Where(BotKey).Select(k => k.KeyId).ToImmutableArray()
                    : profile.KeyIds.IsDefault ? [] : profile.KeyIds;
                // A default settings file contains a slot even before the first bot is configured.
                if (settings.Bots == null && profile.TokenSlot == "hermes" && links.IsEmpty &&
                    profile.DefaultTalkTarget == "" && profile.RelayAgentId == "" && profile.DecisionHandlerAgentId == "")
                {
                    try { if (!_botTokens.HasToken(profile.TokenSlot)) continue; }
                    catch (Exception) { /* Keep the existing slot visible when storage is unavailable. */ }
                }
                _bots.Add(new(profile with { KeyIds = links }));
            }
            BotList.ItemsSource = _bots;
            BotList.SelectedItem = _bots.FirstOrDefault();
        }
        finally { _changingBot = false; }
        ShowSelectedBot();
    }

    private void BotList_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_changingBot) ShowSelectedBot();
    }

    private void ShowSelectedBot()
    {
        _changingBot = true;
        try
        {
            HideBotToken();
            BotToken.Clear();
            _activeBot = BotList.SelectedItem as BotRow;
            BotDetails.Visibility = _activeBot == null ? Visibility.Collapsed : Visibility.Visible;
            NoBots.Visibility = _activeBot == null ? Visibility.Visible : Visibility.Collapsed;
            OpenBotKeys.IsEnabled = RemoveBot.IsEnabled = _activeBot != null;
            BotName.Text = _activeBot?.Profile.Name ?? "";
            RefreshRoutes();
            RenderBotKeys();
            RefreshTokenStatus();
        }
        finally { _changingBot = false; }
        UpdateBotReadiness();
    }

    private void AddBot_Click(object sender, RoutedEventArgs e) => AddBot("bot-" + Guid.NewGuid().ToString("N"));
    private void RestoreBot_Click(object sender, RoutedEventArgs e)
    {
        if (SavedSlot.SelectedItem is not string slot || _bots.Any(b => b.Profile.TokenSlot == slot)) return;
        try
        {
            if (_botTokens.Load(slot) is not { } token) { Message.Text = "Токен не найден."; return; }
            if (_bots.Any(b => _botTokens.SameBot(b.Profile.TokenSlot, token)))
            { Message.Text = "Бот с этим токеном уже в списке."; return; }
            AddBot(slot);
        }
        catch (Exception) { Message.Text = "Не удалось проверить сохранённый токен."; }
    }

    private void AddBot(string slot)
    {
        var n = 1;
        while (_bots.Any(b => b.Label.Equals($"Бот {n}", StringComparison.OrdinalIgnoreCase))) n++;
        var row = new BotRow(new() { Name = $"Бот {n}", TokenSlot = slot });
        _bots.Add(row);
        BotList.SelectedItem = row;
        BotList.ScrollIntoView(row);
        BotName.Focus();
        BotName.SelectAll();
    }

    private void RemoveBot_Click(object sender, RoutedEventArgs e)
    {
        if (_activeBot is not { } row || MessageBox.Show(this,
            $"Удалить «{row.Label}» и снять его привязки после сохранения настроек? Ключи и защищённый токен останутся. " +
            "Чтобы удалить и токен, сначала нажмите «Удалить токен».", "Telegram Bot", MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _bots.Remove(row);
        BotList.SelectedItem = _bots.FirstOrDefault();
    }

    private void OpenBotKeys_Click(object sender, RoutedEventArgs e) => ScrollToHeading(BotLinkHeading, BotTab);

    private void RenderBotKeys()
    {
        BotKeys.Children.Clear();
        OtherBotKeys.Children.Clear();
        if (_activeBot is not { } row) return;
        BotLinkHeading.Text = $"Подключения и ключи · {row.Label}";
        foreach (var key in _editor.Keys.Where(k => k.Role != KeyRole.Operator && k.State == "active" && !BotKey(k)))
        {
            var link = new Button { Content = new TextBlock { Text = $"Связать «{key.Name}» · …{key.ShortId}" },
                HorizontalAlignment = HorizontalAlignment.Left };
            link.Click += (_, _) => LinkBotKey(key);
            OtherBotKeys.Children.Add(link);
        }
        MoreBotKeys.Visibility = OtherBotKeys.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var key in _editor.Keys.Where(BotKey))
        {
            var linked = _bots.FirstOrDefault(b => b.Profile.KeyIds.Contains(key.KeyId));
            var access = key.Scopes.Contains("telegram_bot:write", StringComparison.Ordinal)
                ? key.Scopes.Contains("telegram_bot:read", StringComparison.Ordinal) ? "чтение и запись" : "запись"
                : "чтение";
            var other = linked != null && linked != row;
            var label = $"{key.Name} · …{key.ShortId} · {access}" + (other ? $" · закреплён за «{linked!.Label}»" : "");
            var choice = new CheckBox { Content = new TextBlock { Text = label }, ToolTip = key.ClientId,
                IsChecked = linked == row, IsEnabled = !other, Margin = new Thickness(0, 3, 0, 4) };
            choice.Click += (_, _) =>
            {
                var ids = row.Profile.KeyIds;
                row.Edit(row.Profile with { KeyIds = choice.IsChecked == true ? ids.Add(key.KeyId) : ids.Remove(key.KeyId) });
            };
            BotKeys.Children.Add(choice);
        }
        if (BotKeys.Children.Count == 0)
            BotKeys.Children.Add(new TextBlock { Text = "Нет активных ключей с правами Telegram Bot. Создайте подключение или измените права существующего ключа." });
    }

    private void ChangeBotKey(string id, string? replacement = null)
    {
        foreach (var row in _bots.Where(b => b.Profile.KeyIds.Contains(id)))
        {
            var ids = row.Profile.KeyIds;
            row.Edit(row.Profile with { KeyIds = replacement == null ? ids.Remove(id) : ids.Replace(id, replacement) });
        }
    }

    private void NewBotKey_Click(object sender, RoutedEventArgs e) => LinkBotKey(null);

    private void LinkBotKey(KeySummary? key)
    {
        if (_activeBot is not { } row) return;
        var dialog = new KeyEditorWindow(_editor, key?.Role ?? KeyRole.Client, key, botName: row.Label) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var id = key?.KeyId ?? _editor.Keys[^1].KeyId;
        ChangeBotKey(id);
        row.Edit(row.Profile with { KeyIds = row.Profile.KeyIds.Add(id) });
        MoreBotKeys.IsExpanded = false;
        Changed(true);
    }

    private readonly System.Windows.Threading.DispatcherTimer _maskTimer = new() { Interval = TimeSpan.FromSeconds(15) };

    private bool HasTokenInput()
    {
        using var input = BotToken.SecurePassword;
        return input.Length != 0;
    }

    private void HideBotToken()
    {
        _maskTimer.Stop();
        VisibleBotToken.Text = "";
        VisibleBotToken.Visibility = Visibility.Collapsed;
        BotToken.Visibility = Visibility.Visible;
        BotSecretHint.Visibility = !HasTokenInput() ? Visibility.Visible : Visibility.Collapsed;
        RevealBot.Content = "\uE7B3";
    }

    private void RevealBot_LostFocus(object sender, RoutedEventArgs e) => HideBotToken();
    private void BotPassword_Changed(object sender, RoutedEventArgs e) => HideBotToken();

    private void RevealBot_Click(object sender, RoutedEventArgs e)
    {
        if (VisibleBotToken.Visibility == Visibility.Visible) { HideBotToken(); return; }
        try
        {
            var value = HasTokenInput() ? BotToken.Password : _botTokens.Load(SelectedBotSlot);
            if (string.IsNullOrEmpty(value)) { BotTokenNotice.Text = "Токен пока не задан."; return; }
            BotToken.Visibility = BotSecretHint.Visibility = Visibility.Collapsed;
            VisibleBotToken.Text = value;
            VisibleBotToken.Visibility = Visibility.Visible;
            RevealBot.Content = "\uED1A";
            _maskTimer.Start();
        }
        catch (Exception) { HideBotToken(); BotTokenNotice.Text = "Не удалось открыть защищённый токен."; }
    }

    private void RefreshTokenStatus()
    {
        ArchivedTokens.Visibility = Visibility.Collapsed;
        BotSecretHint.Text = "Введите токен";
        try
        {
            foreach (var row in _bots)
                row.SetState(TelegramBotSettings.ValidSlot(row.Profile.TokenSlot) && _botTokens.HasToken(row.Profile.TokenSlot)
                    ? "Токен сохранён" : "Нет токена");
            if (_activeBot != null)
            {
                BotTokenNotice.Text = _activeBot.State;
                if (TelegramBotSettings.ValidSlot(SelectedBotSlot) && _botTokens.HasToken(SelectedBotSlot))
                    BotSecretHint.Text = "••••••••";
            }
            var unused = _botTokens.SavedSlots().Except(_bots.Select(b => b.Profile.TokenSlot)).ToArray();
            SavedSlot.ItemsSource = unused;
            if (unused.Length == 0) return;
            SavedSlot.SelectedIndex = 0;
            ArchivedTokens.Visibility = Visibility.Visible;
        }
        catch (Exception) { BotTokenNotice.Text = "Не удалось проверить хранилище токенов."; }
    }
}
