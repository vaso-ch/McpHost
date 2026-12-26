using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using McpHost.Core.Telegram;

namespace McpHost.Tray;

public partial class SettingsWindow
{
    private long? _pickerAccount;
    private Dictionary<long, TelegramBotPeer> _botPeers = [];
    private bool _botPeersComplete;

    private void SyncBotAccount()
    {
        if (_pickerAccount == _telegram?.ConnectedAccountId) return;
        _pickerAccount = _telegram?.ConnectedAccountId;
        _botPeers.Clear();
        _botPeersComplete = false;
        ShowBotSelections();
    }

    private void BotIds_Changed(object sender, TextChangedEventArgs e)
    {
        ShowBotSelections();
        UpdateBotReadiness();
    }

    private void ShowBotSelections()
    {
        if (BotCommandChats is null) return;
        Show(BotOwners, BotOwnersSummary, "Выберите хотя бы одного владельца");
        Show(BotGuests, BotGuestsSummary, "Не выбраны");
        Show(BotNotifyChat, BotNotifyChatSummary, "Выберите один чат или канал");
        Show(BotCommandChats, BotCommandChatsSummary, "Используется чат уведомлений");

        void Show(TextBox field, TextBlock summary, string placeholder)
        {
            string Label(long id)
            {
                var number = id.ToString(CultureInfo.InvariantCulture);
                if (id == _pickerAccount && !_botPeers.ContainsKey(id)) return $"Мой аккаунт ({number})";
                return _botPeers.TryGetValue(id, out var peer) ? $"{peer.DisplayName} ({number})" : number;
            }
            summary.Text = !TryBotIds(field.Text, out var ids) ? "Проверьте ID в ручном вводе" :
                ids.IsEmpty || (field == BotNotifyChat && ids is [0]) ? placeholder : string.Join(", ", ids.Select(Label));
            summary.ToolTip = summary.Text;
        }
    }

    private void PickBotPeers_Click(object sender, RoutedEventArgs e)
    {
        SyncBotAccount();
        var (field, title, hint) = ((Button)sender).Tag switch
        {
            nameof(WatchClose) => (WatchClose, "Ближний круг", "Выберите близких. Отметка сама по себе не разрешает действия."),
            nameof(WatchMiddle) => (WatchMiddle, "Средний круг", "Выберите знакомых, чьи ответы можно использовать только по вашему поручению."),
            nameof(BotOwners) => (BotOwners, "Владельцы", "Выберите себя и доверенных пользователей. Владельцы могут давать команды. Близкие скрыты."),
            nameof(BotGuests) => (BotGuests, "Близкие", "Можно отметить несколько человек. Доступ к командам и пересылке закрыт. Владельцы скрыты."),
            nameof(BotNotifyChat) => (BotNotifyChat, "Чат уведомлений", "Выберите один чат. Для личных уведомлений откройте бота и отправьте /start. В группе или канале дайте боту право отправлять сообщения."),
            nameof(BotCommandChats) => (BotCommandChats, "Чаты команд", "Отметьте чаты для команд владельцев. Если ничего не выбрать, будет использоваться чат уведомлений."),
            _ => throw new InvalidOperationException()
        };
        var circle = field == WatchClose || field == WatchMiddle;
        var opposite = field == BotOwners ? BotGuests : field == BotGuests ? BotOwners :
            field == WatchClose ? WatchMiddle : field == WatchMiddle ? WatchClose : null;
        var single = field == BotNotifyChat;
        if (!TryBotIds(field.Text, out var values) || (single && values.Length > 1) ||
            !TryBotIds(opposite?.Text ?? "", out var excluded))
        {
            if (!circle) BotManualIds.IsExpanded = true;
            Message.Text = "Проверьте ручной ввод ID. Для уведомлений нужен один числовой ID.";
            return;
        }

        var account = _pickerAccount;
        if (circle && account.HasValue) excluded = excluded.Add(account.Value);
        var picker = new TelegramBotPickerWindow(title, hint, _telegram, opposite is not null, single,
            values.Where(id => !single || id != 0), excluded, _botPeers, _botPeersComplete) { Owner = this };
        var apply = picker.ShowDialog() == true;
        SyncBotAccount();
        if (account != _pickerAccount)
        {
            if (apply) Message.Text = "Подключение Telegram изменилось. Откройте выбор заново.";
            return;
        }
        _botPeers = picker.Peers;
        _botPeersComplete = picker.Complete;
        if (apply)
        {
            field.Text = single ? picker.Selection.SingleOrDefault().ToString(CultureInfo.InvariantCulture)
                : string.Join(", ", picker.Selection);
            Message.Text = "Выбор внесён в форму. Нажмите «Сохранить настройки».";
        }
        ShowBotSelections();
    }
}
