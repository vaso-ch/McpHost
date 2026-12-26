using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using McpHost.Core.Telegram;

namespace McpHost.Tray;

public partial class TelegramBotPickerWindow : Window
{
    private sealed record Row(long Id, string Name, string Kind);
    private readonly TelegramSessionManager? _session;
    private readonly long? _account;
    private readonly bool _peopleOnly;
    private readonly HashSet<long> _excluded;
    private readonly HashSet<long> _selected;
    private readonly CancellationTokenSource _closed = new();
    private bool _updating;
    private Row[] _rows = [];
    internal Dictionary<long, TelegramBotPeer> Peers { get; }
    internal bool Complete { get; private set; }
    internal IReadOnlyCollection<long> Selection => _selected;

    internal TelegramBotPickerWindow(string title, string hint, TelegramSessionManager? session,
        bool peopleOnly, bool single, IEnumerable<long> selected, IEnumerable<long> excluded,
        Dictionary<long, TelegramBotPeer> peers, bool complete)
    {
        InitializeComponent();
        Title = title;
        Hint.Text = hint;
        _session = session;
        _account = session?.ConnectedAccountId;
        _peopleOnly = peopleOnly;
        _excluded = excluded.ToHashSet();
        _selected = selected.ToHashSet();
        Peers = new(peers);
        Complete = complete;
        Choices.SelectionMode = single ? SelectionMode.Single : SelectionMode.Multiple;
        Reload.IsEnabled = _account.HasValue;
        Rebuild();
        Loaded += async (_, _) =>
        {
            Search.Focus();
            if (_account is null)
                Notice.Text = "Подключите Telegram на вкладке Telegram User или введите ID вручную в настройках бота.";
            else if (!Complete) await LoadAsync();
            else Notice.Text = "Данные Telegram User. Выбор сохранится после «Сохранить настройки».";
        };
        Closed += (_, _) => { _closed.Cancel(); _closed.Dispose(); };
    }

    private async void Reload_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    private async Task LoadAsync()
    {
        if (_session is null || _account is not long account) return;
        var token = _closed.Token;
        Reload.IsEnabled = false;
        Complete = false;
        Notice.Text = "Загружаем контакты и чаты Telegram…";
        var received = new HashSet<long>();
        try
        {
            var me = await _session.GetMeAsync(token);
            if (token.IsCancellationRequested || _session.ConnectedAccountId != account) return;
            if (me.Value is { } user && user.Id == account)
            {
                received.Add(account);
                Peers[account] = new(account, "Мой аккаунт", TelegramBotPeerKind.User) { Username = user.Username };
            }
            long nextRefresh = 0;
            await foreach (var page in TelegramBotPeer.ReadPagesAsync(_session, account, token))
            {
                if (token.IsCancellationRequested) return;
                foreach (var peer in page)
                {
                    received.Add(peer.Id);
                    Peers[peer.Id] = peer;
                }
                if (page.Count == 0 || Environment.TickCount64 < nextRefresh) continue;
                Rebuild();
                nextRefresh = Environment.TickCount64 + 500;
            }
            if (token.IsCancellationRequested) return;
            foreach (var stale in Peers.Keys.Except(received).ToArray()) Peers.Remove(stale);
            Complete = true;
            Notice.Text = "Данные Telegram User. Выбор сохранится после «Сохранить настройки».";
        }
        catch (Exception)
        {
            if (token.IsCancellationRequested) return;
            if (_session.ConnectedAccountId != account) Peers.Clear();
            Notice.Text = "Список загружен не полностью. Проверьте подключение на вкладке Telegram User или введите ID вручную.";
        }
        finally
        {
            if (!token.IsCancellationRequested) { Reload.IsEnabled = true; Rebuild(); }
        }
    }

    private void Rebuild()
    {
        var rows = Peers.Values.Where(p => !_peopleOnly || p.Kind == TelegramBotPeerKind.User)
            .ToDictionary(p => p.Id, p => new Row(p.Id, p.DisplayName, p.Kind switch
            {
                TelegramBotPeerKind.User => _peopleOnly ? "Пользователь" : "Личный чат с ботом",
                TelegramBotPeerKind.Group => "Группа",
                TelegramBotPeerKind.Supergroup => "Супергруппа",
                _ => "Канал"
            }));
        if (_account is long account && _session?.ConnectedAccountId == account)
            rows[account] = new(account, Peers.GetValueOrDefault(account)?.DisplayName ?? "Мой аккаунт", _peopleOnly ? "Telegram User" : "Мой личный чат с ботом");
        foreach (var id in _selected)
            rows.TryAdd(id, new(id, "Введённый ID", "Нет в загруженном списке"));
        _rows = rows.Values.Where(r => !_excluded.Contains(r.Id) || _selected.Contains(r.Id))
            .OrderByDescending(r => r.Id == _account).ThenByDescending(r => _selected.Contains(r.Id))
            .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(r => r.Id).ToArray();
        Filter();
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) => Filter();

    private void Filter()
    {
        string term = Search.Text.Trim();
        var visible = _rows.Where(row => row.Name.Contains(term, StringComparison.CurrentCultureIgnoreCase)
            || row.Id.ToString(CultureInfo.InvariantCulture).Contains(term, StringComparison.Ordinal)).ToArray();
        // A filtered-out selection stays in the draft even when WPF removes it from SelectedItems.
        _updating = true;
        try
        {
            Choices.UnselectAll();
            Choices.ItemsSource = visible;
            foreach (var row in visible.Where(row => _selected.Contains(row.Id)))
            {
                if (Choices.SelectionMode == SelectionMode.Single) Choices.SelectedItem = row;
                else Choices.SelectedItems.Add(row);
            }
        }
        finally { _updating = false; }
        Empty.Text = visible.Length != 0 ? "" : term.Length > 0 ? "Совпадений нет" :
            !_account.HasValue ? "Нет подключения" : Reload.IsEnabled ? "Список пуст" : "Загрузка…";
        UpdateCount();
    }

    private void Choices_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_updating) return;
        if (Choices.SelectionMode == SelectionMode.Single) _selected.Clear();
        foreach (Row row in e.RemovedItems) _selected.Remove(row.Id);
        foreach (Row row in e.AddedItems) _selected.Add(row.Id);
        UpdateCount();
    }

    private void UpdateCount()
    {
        Count.Text = $"Выбрано · {_selected.Count}";
        ClearSelection.IsEnabled = _selected.Count > 0;
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        _selected.Clear();
        Rebuild();
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_selected.Overlaps(_excluded))
        {
            Notice.Text = "Владельцы и близкие не должны совпадать. Снимите пересекающиеся отметки.";
            return;
        }
        DialogResult = true;
    }
}
