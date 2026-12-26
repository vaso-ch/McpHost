using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;
using Telegram.Bot.Types.Enums;

namespace McpHost.Core.Telegram;

public sealed record TelegramBotIdentity(long Id, string? Username, string FirstName);
public sealed record TelegramBotIncomingMessage(long ChatId, long? SenderId, long MessageId, string? Text,
    string? CallbackId = null, long? ReplyTo = null)
{
    public override string ToString() => nameof(TelegramBotIncomingMessage);
}

public sealed record BotButton(string Label, string Data);
public sealed record BotPost(string Action, long Chat, string Text, BotButton[][]? Buttons = null,
    long? Message = null, long? ReplyTo = null, string? Callback = null, string? Binding = null)
{
    public override string ToString() => nameof(BotPost);
}

public interface ITelegramBotConnection
{
    Task<int> SendMessageAsync(BotPost post, CancellationToken token) => throw new NotSupportedException();
    Task EditMessageTextAsync(BotPost post, CancellationToken token) => throw new NotSupportedException();
    Task EditMessageReplyMarkupAsync(BotPost post, CancellationToken token) => throw new NotSupportedException();
    Task AnswerCallbackQueryAsync(BotPost post, CancellationToken token) => throw new NotSupportedException();
    Task SetMyCommandsAsync(BotCommand[] commands, CancellationToken token) => throw new NotSupportedException();
    Task<TelegramBotIdentity> GetMeAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<TelegramUpdate<TelegramBotIncomingMessage>>> GetUpdatesAsync(int offset, int limit,
        CancellationToken cancellationToken);
}

public interface ITelegramBotConnectionFactory
{
    ITelegramBotConnection Create(string token);
}

public sealed class TelegramBotConnectionFactory : ITelegramBotConnectionFactory
{
    public ITelegramBotConnection Create(string token) => new TelegramBotConnection(new TelegramBotClient(new TelegramBotClientOptions(token)
    { RetryCount = 0, RetryThreshold = 0 }));
}

internal sealed class TelegramBotConnection(ITelegramBotClient client) : ITelegramBotConnection
{
    public async Task<TelegramBotIdentity> GetMeAsync(CancellationToken cancellationToken)
    {
        var me = await client.GetMe(cancellationToken).ConfigureAwait(false);
        return new(me.Id, me.Username, me.FirstName);
    }
    public async Task<IReadOnlyList<TelegramUpdate<TelegramBotIncomingMessage>>> GetUpdatesAsync(int offset,
        int limit, CancellationToken cancellationToken)
    {
        var updates = await client.GetUpdates(offset: offset, limit: limit, timeout: 25,
            allowedUpdates: [UpdateType.Message, UpdateType.CallbackQuery], cancellationToken: cancellationToken).ConfigureAwait(false);
        return updates.Select(update =>
        {
            var cb = update.CallbackQuery;
            var message = cb?.Message ?? update.Message;
            long? sender = cb != null ? cb.From.Id : message?.SenderChat == null ? message?.From?.Id : null;
            return new TelegramUpdate<TelegramBotIncomingMessage>(update.Id, new(message?.Chat.Id ?? 0,
                sender, message?.Id ?? 0, cb == null ? message?.Text : cb.Data, cb?.Id, message?.ReplyToMessage?.Id));
        }).ToArray();
    }

    private static InlineKeyboardMarkup? Keyboard(BotPost post) => post.Buttons == null ? null :
        new InlineKeyboardMarkup(post.Buttons.Select(row => row.Select(b => InlineKeyboardButton.WithCallbackData(b.Label, b.Data))));
    public async Task<int> SendMessageAsync(BotPost post, CancellationToken token) =>
        (await client.SendMessage(post.Chat, post.Text, parseMode: ParseMode.Html,
            replyMarkup: Keyboard(post), replyParameters: post.ReplyTo is long id ? new ReplyParameters { MessageId = checked((int)id) } : null,
            cancellationToken: token).ConfigureAwait(false)).Id;
    public Task EditMessageTextAsync(BotPost post, CancellationToken token) =>
        client.EditMessageText(post.Chat, checked((int)post.Message!.Value), post.Text, parseMode: ParseMode.Html,
            replyMarkup: Keyboard(post), cancellationToken: token);
    public Task EditMessageReplyMarkupAsync(BotPost post, CancellationToken token) =>
        client.EditMessageReplyMarkup(post.Chat, checked((int)post.Message!.Value), replyMarkup: Keyboard(post), cancellationToken: token);
    public Task AnswerCallbackQueryAsync(BotPost post, CancellationToken token) =>
        client.AnswerCallbackQuery(post.Callback!, post.Text, cancellationToken: token);
    public Task SetMyCommandsAsync(BotCommand[] commands, CancellationToken token) =>
        client.SetMyCommands(commands, cancellationToken: token);
}
