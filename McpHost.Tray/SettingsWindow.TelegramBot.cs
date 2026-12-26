using System;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;

namespace McpHost.Tray;

public partial class SettingsWindow
{
    private readonly ObservableCollection<BotAgentRow> _botAgents = [];
    private readonly ObservableCollection<BotProjectRow> _botProjects = [];

    private void LoadBotFields(TelegramBotSettings bot)
    {
        BotWebhookSenderName.Text = bot.WebhookSenderName;
        BotGuests.Text = bot.GuestUserIds.IsDefault ? "" : string.Join(", ", bot.GuestUserIds);
        BotOwners.Text = bot.OwnerUserIds.IsDefault ? "" : string.Join(", ", bot.OwnerUserIds);
        BotNotifyChat.Text = bot.NotifyChatId.ToString(CultureInfo.InvariantCulture);
        BotCommandChats.Text = bot.CommandChatIds.IsDefault ? "" : string.Join(", ", bot.CommandChatIds);
        BotRate.Text = bot.RateLimitPerMinute.ToString(CultureInfo.InvariantCulture);
        BotRetention.Text = bot.HistoryRetentionDays.ToString(CultureInfo.InvariantCulture);
        BotDecisionTtl.Text = bot.DecisionTtlHours.ToString(CultureInfo.InvariantCulture);
        _botAgents.Clear();
        foreach (var agent in bot.Agents.IsDefault ? [] : bot.Agents)
            if (agent is not null) _botAgents.Add(new BotAgentRow(agent));
        _botProjects.Clear();
        foreach (var project in bot.Projects.IsDefault ? [] : bot.Projects)
            if (project is not null) _botProjects.Add(new BotProjectRow(project));
        BotAgents.ItemsSource = _botAgents;
        BotProjects.ItemsSource = _botProjects;
        LoadProfiles(bot);
        RefreshAgents();
    }

    private string? _lastBotProblem;

    private void BotSetup_Changed(object sender, RoutedEventArgs e)
    {
        if (_changingBot) return;
        if (_activeBot is { } row && (sender == BotName || sender is ComboBox))
            row.Edit(row.Profile with
            {
                Name = BotName.Text.Trim(), DefaultTalkTarget = Route(BotDefaultTarget),
                RelayAgentId = Route(BotRelay), DecisionHandlerAgentId = Route(BotDecisionHandler)
            });
        if (_activeBot != null) BotLinkHeading.Text = $"Подключения и ключи · {_activeBot.Label}";
        UpdateBotReadiness();
    }

    private string[] MissingRoutes(TelegramBotProfile profile)
    {
        var missing = new System.Collections.Generic.List<string>();
        void Check(string id, string label)
        {
            if (string.IsNullOrWhiteSpace(id) || !_botAgents.Any(a => a.Id.Trim().Equals(id, StringComparison.OrdinalIgnoreCase)))
                missing.Add(label);
        }
        Check(profile.DefaultTalkTarget, "собеседника");
        Check(profile.RelayAgentId, "ретранслятора");
        Check(profile.DecisionHandlerAgentId, "обработчика решений");
        return [.. missing];
    }

    private void UpdateBotReadiness()
    {
        if (_changingBot || _editor is null || TelegramWriteEnabled is null || NotifyOwner is null) return;
        if (_lastBotProblem != null && Message.Text == _lastBotProblem)
        {
            Message.Text = "Изменения ещё не сохранены. Нажмите «Сохранить настройки».";
            _lastBotProblem = null;
        }
        var saved = _settings.Desired.Configuration.Modules.TelegramBot;
        var enable = TelegramBot.IsChecked == true;
        var ownersValid = TryBotIds(BotOwners.Text, out var owners) && owners.Length > 0 && owners.All(id => id > 0);
        var chatMissing = !long.TryParse(BotNotifyChat.Text, out var chat) || chat == 0;
        NotifyOwner.IsEnabled = ownersValid && owners.Length == 1 && chatMissing;
        BotSavedState.Text = (saved ? "На диске включён" : "На диске выключен") +
            (enable == saved ? "" : enable ? " · включение ещё не сохранено" : " · выключение ещё не сохранено");
        var missing = new System.Collections.Generic.List<string>();
        if (!ownersValid) missing.Add("владельца");
        if (chatMissing) missing.Add("чат уведомлений");
        var instructions = new System.Collections.Generic.List<string>();
        if (_bots.Count == 0) instructions.Add("Добавьте бота.");
        if (missing.Count > 0) instructions.Add("Выберите " + string.Join(", ", missing) + ".");
        foreach (var row in _bots)
        {
            var routes = MissingRoutes(row.Profile);
            if (routes.Length != 0) instructions.Add($"Для «{row.Label}» выберите {string.Join(", ", routes)}.");
        }
        BotRequirements.Text = instructions.Count > 0
            ? (enable ? "Включение нельзя сохранить. " : "Для включения нужно заполнить форму. ") + string.Join(" ", instructions)
            : enable ? "Для работы нужны сохранённые токены и запущенный хост." :
            "Чтобы запустить модуль, включите его и сохраните настройки.";
        BotRequirements.Foreground = enable && instructions.Count > 0
            ? System.Windows.Media.Brushes.Firebrick : BotSavedState.Foreground;
        if (TelegramWriteEnabled.IsChecked != true)
            BotRequirements.Text += " Для приёма команд и отправки сообщений проверьте общее разрешение на запись.";
        RouteHint.Text = _botAgents.Count == 0 ? "Сначала добавьте агента в разделе «Боты и агенты»." :
            "Один включённый агент может выполнять все три роли.";
    }

    private void NotifyOwner_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBotIds(BotOwners.Text, out var owners) || owners is not [> 0]) return;
        BotNotifyChat.Text = owners[0].ToString(CultureInfo.InvariantCulture);
        Message.Text = "Уведомления будут приходить в личный чат владельца. Отправьте боту /start и сохраните настройки.";
    }

    private static void ScrollToHeading(FrameworkElement heading, TabItem page)
    {
        if (page.Content is not ScrollViewer { Content: FrameworkElement content } scroll) return;
        scroll.UpdateLayout();
        scroll.ScrollToVerticalOffset(Math.Max(0, heading.TranslatePoint(new Point(), content).Y - 18));
    }

    private void OpenBotChats_Click(object sender, RoutedEventArgs e) => ScrollToHeading(BotChatHeading, BotTab);

    private void FillRoutes_Click(object sender, RoutedEventArgs e)
    {
        var id = Route(BotDefaultTarget);
        if (!_botAgents.Any(a => a.Enabled && a.Id.Trim().Equals(id, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(a.Name)) || id.Length == 0)
        { RouteHint.Text = "Сначала выберите включённого собеседника."; return; }
        foreach (var route in new[] { BotRelay, BotDecisionHandler })
            if (Route(route).Length == 0) route.SelectedValue = id;
        RouteHint.Text = "Проверьте все три маршрута и нажмите «Сохранить настройки».";
    }

    private bool BotProblem(string reason, FrameworkElement field, BotRow? row = null)
    {
        OpenPage(BotTab);
        if (row != null) BotList.SelectedItem = row;
        ScrollToHeading(field, BotTab);
        field.Focus();
        _lastBotProblem = Message.Text = "Настройки не сохранены. " + reason;
        return false;
    }

    private bool TryReadBotFields(out TelegramBotSettings bot)
    {
        bot = new();
        HideBotToken();
        if (HasTokenInput())
            return BotProblem("Сохраните новый токен отдельной кнопкой или очистите поле.", BotToken);
        if (!BotProjects.CommitEdit(DataGridEditingUnit.Cell, true) || !BotProjects.CommitEdit(DataGridEditingUnit.Row, true))
            return BotProblem("Завершите редактирование проектов.", BotProjects);

        bool InvalidId(TextBox field, string reason)
        {
            BotManualIds.IsExpanded = true;
            return BotProblem(reason, field);
        }
        static bool Limit(TextBox field, out int value) =>
            int.TryParse(field.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value > 0;

        if (!TryBotIds(BotOwners.Text, out var owners) || owners.Any(id => id <= 0) || owners.Distinct().Count() != owners.Length)
            return InvalidId(BotOwners, "У владельцев должны быть уникальные положительные ID.");
        if (!TryBotIds(BotGuests.Text, out var guests) || guests.Any(id => id <= 0 || owners.Contains(id)) ||
            guests.Distinct().Count() != guests.Length)
            return InvalidId(BotGuests, "У близких должны быть уникальные положительные ID, отличные от ID владельцев.");
        if (!TryBotIds(BotCommandChats.Text, out var chats) || chats.Contains(0) || chats.Distinct().Count() != chats.Length)
            return InvalidId(BotCommandChats, "У чатов команд должны быть уникальные ненулевые ID.");
        if (!long.TryParse(BotNotifyChat.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var notify))
            return InvalidId(BotNotifyChat, "Укажите один числовой ID чата уведомлений.");
        if (!Limit(BotRate, out var rate)) return BotProblem("Укажите число сообщений в минуту больше нуля.", BotRate);
        if (!Limit(BotRetention, out var retention)) return BotProblem("Укажите число дней хранения истории больше нуля.", BotRetention);
        if (!Limit(BotDecisionTtl, out var ttl)) return BotProblem("Укажите срок развилки в часах больше нуля.", BotDecisionTtl);
        bool enable = TelegramBot.IsChecked == true;
        if (enable && _bots.Count == 0) return BotProblem("Добавьте бота или снимите флаг включения.", BotList);
        if (enable && owners.Length == 0) return BotProblem("Выберите владельца Telegram Bot.", BotChatHeading);
        if (enable && notify == 0) return BotProblem("Выберите чат уведомлений или нажмите «Уведомления владельцу» при одном владельце.", BotChatHeading);
        var names = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in _bots)
        {
            if (string.IsNullOrWhiteSpace(row.Profile.Name) || !names.Add(row.Profile.Name))
                return BotProblem("Задайте каждому боту уникальное название.", BotName, row);
            var missing = MissingRoutes(row.Profile);
            if (enable && missing.Length > 0)
                return BotProblem($"Для «{row.Label}» выберите {string.Join(", ", missing)}.", RouteHeading, row);
        }
        var first = _bots.FirstOrDefault()?.Profile;
        bot = new()
        {
            Bots = [.. _bots.Select(row => row.Profile)],
            TokenSlot = first?.TokenSlot ?? "hermes",
            WebhookSenderName = BotWebhookSenderName.Text.Trim(),
            OwnerUserIds = owners,
            GuestUserIds = guests,
            NotifyChatId = notify,
            CommandChatIds = chats,
            DefaultTalkTarget = first?.DefaultTalkTarget ?? "",
            RelayAgentId = first?.RelayAgentId ?? "",
            DecisionHandlerAgentId = first?.DecisionHandlerAgentId ?? "",
            RateLimitPerMinute = rate,
            HistoryRetentionDays = retention,
            DecisionTtlHours = ttl,
            Agents = _botAgents.Select(a => a.ToAgent()).ToImmutableArray(),
            Projects = _botProjects.Select(p => p.ToProject()).ToImmutableArray()
        };
        if (SettingsValidation.TelegramBotError(bot, TelegramBot.IsChecked == true) is not { } error) return true;
        if (error.StartsWith("defaultTalkTarget", StringComparison.Ordinal))
            return BotProblem("Исправьте ссылки на отсутствующих агентов.", RouteHeading, _bots.FirstOrDefault(row => MissingRoutes(row.Profile).Length > 0));
        if (error.StartsWith("projects", StringComparison.Ordinal)) return BotProblem(error, BotProjects);
        if (error.StartsWith("agents", StringComparison.Ordinal))
        {
            OpenPage(AgentsTab);
            BotAgents.BringIntoView();
        }
        else
        {
            OpenPage(BotTab);
            BotSavedState.BringIntoView();
        }
        _lastBotProblem = Message.Text = "Настройки не сохранены. " + error;
        return false;
    }

    private static bool TryBotIds(string text, out ImmutableArray<long> ids)
    {
        var parsed = ImmutableArray.CreateBuilder<long>();
        ids = [];
        foreach (var part in text.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!long.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) return false;
            parsed.Add(id);
        }
        ids = parsed.ToImmutable();
        return true;
    }

    private static ImmutableArray<string> SplitBotList(string text) =>
        text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToImmutableArray();

    private static ImmutableArray<string> ReadList(string text, ImmutableArray<string> original) =>
        !original.IsDefault && text == string.Join("; ", original) ? original : SplitBotList(text);

    public sealed class BotProjectRow
    {
        private readonly TelegramBotProject _source = new();
        public BotProjectRow() { }
        public BotProjectRow(TelegramBotProject project)
        {
            _source = project;
            Name = project.Name;
            CwdPrefixes = project.CwdPrefixes.IsDefault ? "" : string.Join("; ", project.CwdPrefixes);
        }
        public string Name { get; set; } = "";
        public string CwdPrefixes { get; set; } = "";
        internal TelegramBotProject ToProject() => _source with
        {
            Name = Name == _source.Name ? Name : Name.Trim(),
            CwdPrefixes = ReadList(CwdPrefixes, _source.CwdPrefixes)
        };
    }
}
