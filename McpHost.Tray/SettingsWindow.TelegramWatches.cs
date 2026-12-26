using System;
using System.Collections.Immutable;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;

namespace McpHost.Tray;

public partial class SettingsWindow
{
    private bool _readingWatches;
    private WatchLine[] _lastWatches = [];

    public sealed record WatchLine(TelegramWatchInfo Info, string? Name)
    {
        public Guid WatchId => Info.WatchId;
        public string TaskLabel => Info.OwnerTaskId.HasValue ? "Отозвать поручение" : "Моё поручение";
        public string Summary => $"{Name ?? Info.AgentId} ({Info.ClientId} · …{Info.KeyId?[^Math.Min(8, Info.KeyId.Length)..]}) · {Info.Peer.Type} {Info.Peer.Id} · {Info.State} · " +
            (Info.ExpiresAt is { } end ? $"until {end.LocalDateTime:g}" : "Permanent") + Environment.NewLine +
            $"Last accepted: {Info.LastDeliveredAt?.LocalDateTime.ToString("g") ?? "—"} · Pending: {Info.PendingCount} · Error: {Info.LastErrorCode ?? "—"}";
    }

    private sealed record ProfileRow(KeySummary Key, string Recipient, string? Caption, string State, bool Changed)
    {
        public string Name => Key.Name;
        public string BindingLabel => Caption == null ? Recipient : $"{Caption} → {Recipient}";
        public string Reference => $"{Key.ClientId} · …{Key.ShortId}";
    }

    private bool _updatingProfiles;
    private KeySummary? WatchKey => (WatchClient.SelectedItem as ProfileRow)?.Key;
    private static bool HasRead(KeySummary key) => key.Scopes.Split(Environment.NewLine).Contains("telegram_user:read");
    private static bool Catalog(AppConfiguration config, KeySummary key) =>
        config.TelegramDialogCatalogClients.Contains(key.ClientId) || config.TelegramDialogCatalogKeyIds.Contains(key.KeyId);

    private TelegramWatchReceiver? DraftReceiver(KeySummary key) =>
        _editor.Configuration.WatchReceiver(key.ClientId, key.KeyId);

    private string ReceiverName(TelegramWatchReceiver? receiver)
    {
        if (receiver is null) return "Нет получателя";
        if (!receiver.IsGrok) return $"Локальный · {receiver.AgentId}";
        return _botAgents.FirstOrDefault(a => a.Id.Trim().Equals(receiver.AgentId, StringComparison.OrdinalIgnoreCase))
            ?.DisplayName ?? receiver.AgentId;
    }

    private void GoToWatch_Click(object sender, RoutedEventArgs e) => ScrollToHeading(WatchHeading, TelegramUserTab);

    private void RefreshWatchClients(string? select = null, bool refreshEditor = true)
    {
        var previous = select ?? WatchKey?.KeyId;
        var saved = _settings.Desired.Configuration;
        var profiles = _editor.Keys.Where(k => k.Role == KeyRole.Client && k.State == "active")
            .OrderBy(k => k.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(key =>
            {
                var original = _savedKeys.FirstOrDefault(k => k.KeyId == key.KeyId);
                var old = saved.WatchReceiver(key.ClientId, key.KeyId);
                var draft = DraftReceiver(key);
                bool changed = (draft == null || old == null ? draft != old : (draft with { KeyIds = null }) != (old with { KeyIds = null })) ||
                    original == null || HasRead(original) != HasRead(key) || Catalog(saved, key) != Catalog(_editor.Configuration, key);
                var status = !changed ? (HasRead(key) ? "Сохранено · чтение" : "Нет чтения") :
                    old != null && draft == null ? "Привязка будет удалена" : "Не сохранено";
                return new ProfileRow(key, ReceiverName(draft), draft?.DisplayName, status, changed);
            }).ToArray();
        _updatingProfiles = true;
        try
        {
            WatchClient.ItemsSource = profiles;
            WatchClient.SelectedItem = profiles.FirstOrDefault(p => p.Key.KeyId == previous) ?? profiles.FirstOrDefault();
            if (WatchClient.SelectedItem is { } item) WatchClient.ScrollIntoView(item);
        }
        finally { _updatingProfiles = false; }
        if (refreshEditor) ShowInactiveReceivers(profiles);
        WatchEmpty.Visibility = profiles.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (refreshEditor || previous != WatchKey?.KeyId) LoadWatchProfile();
        else UpdateWatchState();
    }

    private void ShowInactiveReceivers(ProfileRow[] profiles)
    {
        InactiveReceivers.Children.Clear();
        foreach (var receiver in _editor.Configuration.TelegramWatchReceivers)
        {
            if (profiles.Any(p => receiver.Matches(p.Key.ClientId, p.Key.KeyId))) continue;
            var line = new DockPanel();
            var remove = new Button { Content = "Удалить привязку" };
            remove.Click += (_, _) =>
            {
                _editor.Configuration = _editor.Configuration with
                {
                    TelegramWatchReceivers = _editor.Configuration.TelegramWatchReceivers.Remove(receiver)
                };
                foreach (var row in _botAgents) UpdateDelivery(row);
                RefreshWatchClients();
                Message.Text = "Привязка без действующего ключа будет удалена при сохранении.";
            };
            DockPanel.SetDock(remove, Dock.Right);
            line.Children.Add(remove);
            line.Children.Add(new TextBlock { Text = $"{receiver.ClientId} → {ReceiverName(receiver)} · нет активного ключа",
                VerticalAlignment = VerticalAlignment.Center });
            InactiveReceivers.Children.Add(line);
        }
    }

    private void WatchClient_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingProfiles && _editor != null) LoadWatchProfile();
    }

    private void UpdateWatchState()
    {
        if (WatchClient.SelectedItem is not ProfileRow row) return;
        WatchCurrent.Text = $"{row.BindingLabel} · {row.State}";
        WatchReset.IsEnabled = row.Changed && (_savedKeys.Any(k => k.KeyId == row.Key.KeyId) || DraftReceiver(row.Key) != null || WatchCatalog.IsChecked == true);
        WatchReceiverHint.Text = row.Changed
            ? "Правки этого ключа будут записаны по кнопке «Сохранить настройки»."
            : !HasRead(row.Key) ? "Разрешите чтение, чтобы подключить получателя." :
                DraftReceiver(row.Key) == null ? "Подписки пока не привязаны." : "Привязка сохранена.";
    }

    private void LoadWatchProfile()
    {
        _updatingProfiles = true;
        try
        {
            WatchSecret.Clear();
            WatchEditor.Visibility = WatchKey is null ? Visibility.Collapsed : Visibility.Visible;
            if (WatchKey is not { } key) return;
            var receiver = DraftReceiver(key);
            WatchTitle.Text = key.Name;
            WatchKeyHint.Text = $"Клиент {key.ClientId} · ID ключа …{key.ShortId}";
            WatchRead.IsChecked = HasRead(key);
            WatchCatalog.IsChecked = Catalog(_editor.Configuration, key);
            WatchCatalog.IsEnabled = HasRead(key) || WatchCatalog.IsChecked == true;
            WatchLabel.Text = receiver?.DisplayName ?? "";
            WatchLabel.IsEnabled = WatchUnlink.IsEnabled = receiver != null;
            WatchLocalId.Text = receiver is { IsGrok: false } ? receiver.AgentId : "";
            WatchPort.Text = receiver is { IsGrok: false } ? receiver.Port.ToString() : "";
            WatchPin.Text = receiver?.CertificateSha256 ?? "";
            WatchIncludeText.IsChecked = receiver?.IncludeText == true;
            WatchIncludeText.IsEnabled = HasRead(key) && receiver is { IsGrok: true };
            WatchAgents.Children.Clear();
            foreach (var row in _botAgents)
            {
                bool selected = receiver is { IsGrok: true } &&
                    receiver.AgentId.Equals(row.Id.Trim(), StringComparison.OrdinalIgnoreCase);
                var panel = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                var button = new Button { Content = selected ? "Привязан" : "Привязать", Tag = row,
                    IsEnabled = !selected && HasRead(key), Margin = new Thickness(6, 2, 0, 2), Padding = new Thickness(9, 5, 9, 5) };
                button.Click += UseGrokReceiver_Click;
                DockPanel.SetDock(button, Dock.Right);
                panel.Children.Add(button);
                var description = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                description.Children.Add(new TextBlock { Text = row.DisplayName, FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal });
                description.Children.Add(new TextBlock { Text = row.Delivery, FontSize = 12, Foreground = WatchCurrent.Foreground });
                panel.Children.Add(description);
                WatchAgents.Children.Add(panel);
            }
            if (_botAgents.Count == 0) WatchAgents.Children.Add(new TextBlock { Text = "Сначала добавьте агента в разделе «Боты и агенты»." });
            UpdateWatchState();
        }
        finally { _updatingProfiles = false; }
    }

    private void WatchRead_Click(object sender, RoutedEventArgs e)
    {
        if (WatchKey is not { } key) return;
        if (!_editor.SetTelegramRead(key.KeyId, WatchRead.IsChecked == true))
        { LoadWatchProfile(); WatchReceiverHint.Text = "Не удалось изменить право чтения. Проверьте состояние ключа."; return; }
        Changed(true);
        if (WatchKey is { } current && !HasRead(current)) WatchReceiverHint.Text = "При сохранении подписки этого ключа остановятся. Права записи не изменились.";
    }

    private void WatchCatalog_Click(object sender, RoutedEventArgs e)
    {
        if (WatchKey is not { } key) return;
        if (!_editor.SetTelegramCatalog(key.KeyId, WatchCatalog.IsChecked == true))
        { LoadWatchProfile(); WatchReceiverHint.Text = "Для доступа к каталогу требуется чтение."; return; }
        RefreshWatchClients(key.KeyId);
    }

    private string? WatchCaption => WatchLabel.Text.Trim() is { Length: > 0 } text ? text : null;

    private void WatchLabel_Changed(object sender, TextChangedEventArgs e)
    {
        if (_updatingProfiles || WatchKey is not { } key || DraftReceiver(key) is not { } receiver) return;
        if (receiver.DisplayName != WatchCaption && _editor.SetTelegramReceiver(key.KeyId, receiver with { DisplayName = WatchCaption }))
            RefreshWatchClients(key.KeyId, refreshEditor: false);
    }

    private void WatchIncludeText_Click(object sender, RoutedEventArgs e)
    {
        if (WatchKey is not { } key || DraftReceiver(key) is not { IsGrok: true } receiver || !HasRead(key)) return;
        SetWatchReceiver(key, receiver with { IncludeText = WatchIncludeText.IsChecked == true });
    }

    private void ResetWatch_Click(object sender, RoutedEventArgs e)
    {
        if (WatchKey is not { } key) return;
        var saved = _settings.Desired.Configuration;
        var original = _savedKeys.FirstOrDefault(k => k.KeyId == key.KeyId);
        if (original == null)
        {
            _editor.SetTelegramReceiver(key.KeyId, null);
            _editor.SetTelegramCatalog(key.KeyId, false);
        }
        else
        {
            if (HasRead(original)) _editor.SetTelegramRead(key.KeyId, true);
            _editor.SetTelegramReceiver(key.KeyId, saved.WatchReceiver(key.ClientId, key.KeyId));
            _editor.SetTelegramCatalog(key.KeyId, Catalog(saved, key));
            _editor.SetTelegramRead(key.KeyId, HasRead(original));
        }
        foreach (var agent in _botAgents) UpdateDelivery(agent);
        RefreshKeys();
    }

    private void UseGrokReceiver_Click(object sender, RoutedEventArgs e)
    {
        if (WatchKey is not { } key || !HasRead(key) || sender is not Button { Tag: BotAgentRow row }) return;
        var agent = row.Id.Trim();
        if (string.IsNullOrWhiteSpace(row.Name) || agent.Length == 0 ||
            _botAgents.Count(a => a.Id.Trim().Equals(agent, StringComparison.OrdinalIgnoreCase)) != 1)
        { WatchReceiverHint.Text = "Укажите имя и уникальный ID агента в разделе «Боты и агенты»."; return; }
        try
        {
            if (!RoutineStore().Configured(agent))
            { WatchReceiverHint.Text = "Откройте «Боты и агенты» и сохраните вебхук этого агента."; return; }
            if (DraftReceiver(key) is { IsGrok: true } old && old.AgentId.Equals(agent, StringComparison.OrdinalIgnoreCase)) return;
            // Consent belongs to the old endpoint. Only a separate click may enable text for a new recipient.
            SetWatchReceiver(key, new(key.ClientId, agent) { DisplayName = WatchCaption });
        }
        catch (Exception) { WatchReceiverHint.Text = "Защищённое хранилище получателей недоступно."; }
    }

    private void UseBuiltInAdapter_Click(object sender, RoutedEventArgs e) => StageWatchReceiver(true);
    private void UseExternalAdapter_Click(object sender, RoutedEventArgs e) => StageWatchReceiver(false);

    private void StageWatchReceiver(bool builtIn)
    {
        var agent = WatchLocalId.Text.Trim();
        if (WatchKey is not { } key || !HasRead(key) ||
            agent.Length is < 1 or > 64 || !char.IsAsciiLetterOrDigit(agent[0]) ||
            agent.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')) ||
            !int.TryParse(WatchPort.Text, out var port) || port is < 1 or > 65535 ||
            port.ToString() == Port.Text.Trim())
        {
            WatchReceiverHint.Text = "Выберите профиль с правом чтения, укажите ID агента и порт, отличный от порта хоста.";
            return;
        }
        try
        {
            var client = key.ClientId;
            string pin;
            if (builtIn)
            {
                using var certificate = TelegramAdapterInbox.Certificate(_settings.StorageDirectory!, client, agent, true);
                pin = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            }
            else
            {
                pin = WatchPin.Text.Trim().Replace(":", "").Replace(" ", "");
                if (pin.Length != 64 || !pin.All(Uri.IsHexDigit))
                { WatchReceiverHint.Text = "Введите отпечаток SHA-256 сертификата."; return; }
            }
            var receiver = TelegramWatchReceiver.Create(client, agent, port, pin,
                builtIn ? SecretValue.Generate().Reveal() : WatchSecret.Password);
            if (!SetWatchReceiver(key, receiver with { DisplayName = WatchCaption })) return;
            WatchIncludeText.IsChecked = false;
            WatchPin.Text = pin;
            WatchReceiverHint.Text = builtIn
                ? $"Сохраните настройки. Запустите из бота McpHost.exe --telegram-adapter {client} {agent} с перенаправлением stdin и stdout. После изменений перезапустите адаптер."
                : "Внешний получатель добавлен. Сохраните настройки.";
        }
        catch (Exception) { WatchReceiverHint.Text = "Не удалось добавить получателя. Проверьте секрет доставки и защиту Windows."; }
        finally { WatchSecret.Clear(); }
    }

    private bool SetWatchReceiver(KeySummary key, TelegramWatchReceiver? receiver)
    {
        if (!_editor.SetTelegramReceiver(key.KeyId, receiver))
        { WatchReceiverHint.Text = "Проверьте ключ и уникальность ID локального адаптера у этого клиента."; return false; }
        foreach (var row in _botAgents) UpdateDelivery(row);
        RefreshWatchClients(key.KeyId);
        return true;
    }

    private void RemoveWatchReceiver_Click(object sender, RoutedEventArgs e)
    {
        if (WatchKey is { } key) SetWatchReceiver(key, null);
    }

    private async Task RefreshWatchesAsync()
    {
        if (_readingWatches || _settings.StorageDirectory is not { } root) return;
        _readingWatches = true;
        try
        {
            var rows = await Task.Run(() => new TelegramWatchStore(root).ListForTray());
            var lines = rows.Select(row => new WatchLine(row, _editor.Configuration.WatchReceiver(row.ClientId, row.KeyId)?.DisplayName)).ToArray();
            if (!_lastWatches.SequenceEqual(lines))
            {
                WatchList.ItemsSource = lines;
                _lastWatches = lines;
            }
            var active = rows.Count(w => w.State == "active");
            AllWatches.Header = $"Подписки Telegram · {active} активных · {rows.Length - active} на паузе";
            var byPeer = lines.ToLookup(w => w.Info.Peer);
            foreach (var peer in _peerChoices)
                peer.SetWatches(byPeer[new(peer.PeerType.ToLowerInvariant(), peer.PeerId)].ToArray());
            WatchNotice.Text = "";
        }
        catch (Exception) { WatchNotice.Text = "Watch state could not be refreshed."; }
        finally { _readingWatches = false; }
    }

    private async void WatchTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TelegramWatchInfo { Grok: true } watch } ||
            _settings.StorageDirectory is not { } root) return;
        try
        {
            await Task.Run(() => new TelegramWatchStore(root).SetOwnerTaskFromTray(watch.WatchId, !watch.OwnerTaskId.HasValue));
            await RefreshWatchesAsync();
        }
        catch (Exception) { WatchNotice.Text = "Не удалось изменить разрешение. Обновите список подписок."; }
    }

    private async void StopWatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Guid id } || _settings.StorageDirectory is not { } root) return;
        try
        {
            await Task.Run(() => new TelegramWatchStore(root).StopFromTray(id));
            await RefreshWatchesAsync();
        }
        catch (Exception) { WatchNotice.Text = "Could not stop this watch. Retry after refreshing."; }
    }
}
