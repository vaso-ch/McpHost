using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;

namespace McpHost.Tray;

public partial class SettingsWindow
{
    private AgentWebhookStore RoutineStore() => new(_settings.StorageDirectory!);
    private sealed record RouteChoice(string Id, string Label);
    private static string Route(ComboBox choice) => choice.SelectedValue as string ?? "";

    public sealed class BotAgentRow : INotifyPropertyChanged
    {
        private readonly TelegramBotAgent _source;
        private string _name;
        public event PropertyChangedEventHandler? PropertyChanged;
        private void Notify(string name) => PropertyChanged?.Invoke(this, new(name));

        public BotAgentRow(TelegramBotAgent agent)
        {
            _source = agent;
            Id = agent.Id;
            _name = agent.Name;
            Aliases = agent.Aliases.IsDefault ? "" : string.Join("; ", agent.Aliases);
            Enabled = agent.Enabled;
        }

        public string Id { get; set; }
        public string Name
        {
            get => _name;
            set { _name = value; Notify(nameof(DisplayName)); }
        }
        public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "Новый агент" : Name;
        public string Aliases { get; set; }
        public bool Enabled { get; set; }
        public bool Locked { get; private set; }
        public string Delivery { get; private set; } = "";
        public string Description { get; private set; } = "";

        internal void UpdateStatus(bool? configured, IEnumerable<string> profiles)
        {
            var links = string.Join(", ", profiles);
            Locked = configured != false || links.Length != 0;
            Delivery = configured switch { true => "Вебхук сохранён", false => "Нет вебхука", _ => "Нет доступа к хранилищу" };
            Description = Locked ? "ID защищён. У агента уже есть вебхук или привязка." : "Сохраните вебхук и проверьте доставку.";
            Notify(nameof(Locked));
            Notify(nameof(Delivery));
            Notify(nameof(Description));
        }

        internal TelegramBotAgent ToAgent() => _source with
        {
            Id = Id.Trim(),
            Name = Name == _source.Name ? Name : Name.Trim(),
            Aliases = ReadList(Aliases, _source.Aliases),
            Enabled = Enabled
        };
    }

    private void UpdateDelivery(BotAgentRow row)
    {
        var id = row.Id.Trim();
        bool? configured;
        try { configured = id.Length != 0 && RoutineStore().Configured(id); }
        catch (Exception) { configured = null; }
        row.UpdateStatus(configured, _editor.Configuration.TelegramWatchReceivers
            .Where(r => string.Equals(r.AgentId, id, StringComparison.OrdinalIgnoreCase)).Select(r => r.ClientId));
    }

    private void RefreshAgents()
    {
        foreach (var row in _botAgents) UpdateDelivery(row);
        AgentsEmpty.Visibility = _botAgents.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AgentEditor.Visibility = _botAgents.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (BotAgents.SelectedItem is null && _botAgents.Count > 0) BotAgents.SelectedIndex = 0;
        RefreshRoutes();
        RefreshWatchClients();
    }

    private void RefreshRoutes()
    {
        void Fill(ComboBox combo, string? value)
        {
            var id = value ?? Route(combo);
            var choices = new List<RouteChoice> { new("", "Не выбран") };
            foreach (var a in _botAgents.Where(a => !string.IsNullOrWhiteSpace(a.Id)))
            {
                var key = a.Id.Trim();
                if (key.Equals(id, StringComparison.OrdinalIgnoreCase)) key = id;
                choices.Add(new(key, a.DisplayName + (a.Enabled ? "" : " · выключен")));
            }
            // Keep even an unresolved reference editable, including when its row is temporarily absent.
            if (!choices.Any(c => c.Id == id)) choices.Add(new(id, $"Нет в списке · {id}"));
            combo.ItemsSource = choices;
            combo.SelectedValue = id;
        }
        var previous = _changingBot;
        _changingBot = true;
        try
        {
            Fill(BotDefaultTarget, _activeBot?.Profile.DefaultTalkTarget ?? "");
            Fill(BotRelay, _activeBot?.Profile.RelayAgentId ?? "");
            Fill(BotDecisionHandler, _activeBot?.Profile.DecisionHandlerAgentId ?? "");
        }
        finally { _changingBot = previous; }
        UpdateBotReadiness();
    }

    private void AgentFields_LostFocus(object sender, RoutedEventArgs e)
    {
        if (BotAgents.SelectedItem is BotAgentRow row) UpdateDelivery(row);
        RefreshRoutes();
        RefreshWatchClients();
    }

    private void BotAgent_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (BotAgents.SelectedItem is BotAgentRow row && _editor != null) UpdateDelivery(row);
        UpdateBotReadiness();
    }

    private void AddAgent_Click(object sender, RoutedEventArgs e)
    {
        var row = new BotAgentRow(new() { Id = Guid.NewGuid().ToString("D") });
        _botAgents.Add(row);
        RefreshAgents();
        BotAgents.SelectedItem = row;
        BotAgents.ScrollIntoView(row);
        AgentName.Focus();
    }

    private void RemoveAgent_Click(object sender, RoutedEventArgs e)
    {
        if (BotAgents.SelectedItem is not BotAgentRow row) return;
        if (_editor.Configuration.TelegramWatchReceivers.Any(r => r.AgentId.Equals(row.Id.Trim(), StringComparison.OrdinalIgnoreCase)))
        { AgentHint.Text = "Сначала удалите привязку профиля к агенту."; return; }
        if (MessageBox.Show(this, $"Убрать «{row.DisplayName}» из списка? Защищённый вебхук останется в хранилище.",
            "Боты и агенты", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _botAgents.Remove(row);
        RefreshAgents();
        AgentHint.Text = "Изменения списка вступят в силу после сохранения настроек.";
    }

    private async void TestAgentWebhook_Click(object sender, RoutedEventArgs e)
    {
        if (BotAgents.SelectedItem is not BotAgentRow row) return;
        var id = row.Id.Trim();
        if (string.IsNullOrWhiteSpace(row.Name) || id.Length == 0 ||
            _botAgents.Count(a => a.Id.Trim().Equals(id, StringComparison.OrdinalIgnoreCase)) != 1)
        { AgentHint.Text = "Для проверки нужны имя и уникальный ID агента."; return; }
        var name = row.DisplayName;
        TestAgentWebhook.IsEnabled = false;
        AgentHint.Text = $"Проверка вебхука «{name}»…";
        try
        {
            using var adapter = new GrokRoutineWebhookAdapter(RoutineStore());
            using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
            var result = await adapter.CheckAsync(id, timeout.Token);
            AgentHint.Text = $"{name} · {AgentWebhookWindow.Describe(result)}";
        }
        catch (Exception) { AgentHint.Text = "Не удалось проверить вебхук. Проверьте хранилище и подключение."; }
        finally { TestAgentWebhook.IsEnabled = true; }
    }

    private void AgentWebhook_Click(object sender, RoutedEventArgs e)
    {
        if (BotAgents.SelectedItem is not BotAgentRow row) return;
        var id = row.Id.Trim();
        if (id.Length is < 1 or > 64 || !char.IsAsciiLetterOrDigit(id[0]) ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')) ||
            _botAgents.Count(a => a.Id.Trim().Equals(id, StringComparison.OrdinalIgnoreCase)) != 1 ||
            string.IsNullOrWhiteSpace(row.Name))
        { AgentHint.Text = "Укажите имя и уникальный ID агента до настройки вебхука."; return; }
        var dialog = new AgentWebhookWindow(RoutineStore(), id, row.DisplayName) { Owner = this };
        dialog.ShowDialog();
        UpdateDelivery(row);
        RefreshWatchClients();
        AgentHint.Text = $"{row.DisplayName} · {row.Delivery}. Изменения списка агентов сохраните отдельно.";
    }

    private bool AddMissingAgent(TelegramBotAgent agent)
    {
        if (_botAgents.Any(a => a.Id.Trim().Equals(agent.Id, StringComparison.OrdinalIgnoreCase))) return false;
        var used = _botAgents.SelectMany(a => a.ToAgent().Aliases).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _botAgents.Add(new BotAgentRow(agent with { Aliases = [.. agent.Aliases.Where(alias => !used.Contains(alias))] }));
        return true;
    }

    private void BotTemplate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Assets", "settings.template.json")));
            var template = document.RootElement.GetProperty("configuration").GetProperty("telegramBot")
                .Deserialize<TelegramBotSettings>(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            if (template is null || SettingsValidation.TelegramBotError(template, false) is not null) throw new InvalidDataException();
            MergeTemplate(template);
            Message.Text = "Добавлены недостающие значения из шаблона. Проверьте раздел «Боты и агенты».";
        }
        catch (Exception) { Message.Text = "Не удалось загрузить шаблон Telegram Bot."; }
    }

    private void MergeTemplate(TelegramBotSettings template)
    {
        foreach (var agent in template.Agents) AddMissingAgent(agent);
        foreach (var project in template.Projects)
            if (!_botProjects.Any(p => p.Name.Trim().Equals(project.Name, StringComparison.OrdinalIgnoreCase)))
                _botProjects.Add(new(project));
        RefreshAgents();
        if (_activeBot == null) return;
        if (Route(BotDefaultTarget).Length == 0) BotDefaultTarget.SelectedValue = template.DefaultTalkTarget;
        if (Route(BotRelay).Length == 0) BotRelay.SelectedValue = template.RelayAgentId;
        if (Route(BotDecisionHandler).Length == 0) BotDecisionHandler.SelectedValue = template.DecisionHandlerAgentId;
    }
}
