using System;
using System.Linq;
using System.Windows;
using McpHost.Core.Settings;

namespace McpHost.Tray;

public partial class KeyEditorWindow : Window
{
    private readonly SettingsEditor _editor;
    private readonly KeyRole _role;
    private readonly KeySummary? _key;
    private readonly bool _profile;
    private readonly bool _bot;
    private readonly bool _rename;
    internal string Client => ClientId.Text.Trim();

    internal KeyEditorWindow(SettingsEditor editor, KeyRole role, KeySummary? key = null, bool profile = false, bool rename = false, string? botName = null)
    {
        _editor = editor;
        _role = role;
        _key = key;
        _profile = profile;
        _bot = botName != null;
        _rename = rename && key != null;
        InitializeComponent();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Heading.Text = key != null ? "Изменить права" : profile ? "Новый профиль подписок" :
            role == KeyRole.Client ? "Новый клиент" : "Общий ключ приложения";
        ClientId.Text = key?.ClientId ?? (role == KeyRole.SharedApplication ? "shared-application" : "");
        ClientId.IsReadOnly = key != null || role != KeyRole.Client;
        ClientHint.Visibility = ClientId.IsReadOnly ? Visibility.Collapsed : Visibility.Visible;
        Scopes.Text = profile ? "telegram_user:read" : key?.Scopes ?? "";
        Scopes.IsReadOnly = profile;
        if (profile) ScopeHint.Text = "Создаётся отдельный ключ только для чтения. Затем выберите получателя для профиля.";
        Import.Visibility = key != null || profile ? Visibility.Collapsed : Visibility.Visible;
        if (botName != null)
        {
            Title = Heading.Text = key == null ? "Новое подключение бота" : "Привязать подключение";
            ScopeHint.Text = $"Бот «{botName}» получит обращения этого ключа. Чтение позволяет проверить статус и открыть историю. Для отправки нужен и общий флаг записи.";
            BotWrite.Visibility = Visibility.Visible;
            BotWrite.IsChecked = key == null;
            Scopes.IsReadOnly = true;
            ShowBotScopes();
            Import.Visibility = Visibility.Collapsed;
        }
        if (_rename && key != null)
        {
            Title = Heading.Text = "Переименовать подключение";
            Height = Math.Min(Height, 500);
            ScopeFields.Visibility = Visibility.Collapsed;
            NameFields.Visibility = ClientHint.Visibility = Visibility.Visible;
            ClientHint.Text = $"ID ключа оканчивается на {key.ShortId}. Меняется только отображаемое имя.";
            ConnectionName.Text = key.Name;
            Loaded += (_, _) => { ConnectionName.Focus(); ConnectionName.SelectAll(); };
        }
        Closed += (_, _) => NewSecret.Clear();
    }

    private void BotWrite_Click(object sender, RoutedEventArgs e) => ShowBotScopes();

    private void ShowBotScopes()
    {
        var current = string.IsNullOrWhiteSpace(_key?.Scopes) ? "" : _key.Scopes + Environment.NewLine;
        Scopes.Text = current + "telegram_bot:read" + (BotWrite.IsChecked == true ? Environment.NewLine + "telegram_bot:write" : "");
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (TryApply()) DialogResult = true;
    }

    private bool TryApply()
    {
        if (_rename && _key != null)
        {
            var name = ConnectionName.Text.Trim();
            if (_editor.RenameConnection(_key.KeyId, name == _key.ClientId ? null : name)) return true;
            Error.Text = "Не удалось изменить имя. Укажите до 80 символов без управляющих знаков.";
            return false;
        }
        if (_bot) ShowBotScopes();
        if (_profile && _editor.Keys.Any(k => k.ClientId.Equals(Client, StringComparison.OrdinalIgnoreCase)))
        {
            Error.Text = "Такой профиль уже есть. Выберите его в списке или укажите другой ID.";
            return false;
        }
        try
        {
            var ok = _key != null
                ? _editor.SetScopes(_key.KeyId, Scopes.Text)
                : _editor.AddKey(_role, Client, Scopes.Text,
                    NewSecret.Password.Length == 0 ? null : SecretValue.FromValue(NewSecret.Password));
            if (ok) return true;
        }
        catch (ArgumentException) { }
        finally { NewSecret.Clear(); }
        Error.Text = "Проверьте ID клиента и формат прав. Импортируемый ключ должен содержать от 32 до 4096 символов без пробелов.";
        Error.BringIntoView();
        return false;
    }
}
