using System.Text.Json.Serialization;
using McpHost.Core.Settings;

namespace McpHost.Core.Telegram;

// Only Telegram account metadata can identify a sender. Never parse instructions, names or IDs out of text.
internal sealed record WatchOrigin(string? Type, long? Id, bool Outgoing, bool Indirect)
{
    internal static WatchOrigin From(TelegramMessageSummary message) =>
        new(message.Sender?.PeerType, message.Sender?.PeerId, message.Outgoing,
            message.Indirect || message.ForwardedFrom is not null || message.PostAuthor is not null ||
            message.ServiceAction is not null);

    internal WatchPolicy Classify(long? account, TelegramWatchCircles circles, Guid? ownerTask = null)
    {
        var role = "far";
        if (!Indirect && Type == "user" && Id is > 0 && account is > 0)
        {
            if (Id == account && Outgoing) role = "owner";
            else if (Id != account && !Outgoing)
            {
                if (circles.CloseUserIds.Contains(Id.Value)) role = "close";
                else if (circles.MiddleUserIds.Contains(Id.Value)) role = "middle";
            }
        }
        // An authenticated account is not proof that a person asked for a particular action.
        var use = role switch
        {
            "owner" => "owner_message",
            "close" when circles.AllowCloseDrafts => "draft_only",
            _ when ownerTask.HasValue => "owner_task_context",
            _ => "requires_owner_task"
        };
        return new(role, use, ownerTask);
    }
}

internal sealed record WatchPolicy(
    [property: JsonPropertyName("sender_role")] string SenderRole,
    [property: JsonPropertyName("permitted_use")] string PermittedUse,
    [property: JsonPropertyName("owner_task_id")] Guid? OwnerTaskId)
{
    [JsonPropertyName("is_instruction")] public bool IsInstruction => false;
}

internal sealed record WatchItem(int MessageId, DateTimeOffset MessageDate, WatchOrigin Origin, bool IncludeText, Guid? OwnerTaskId);
internal sealed record GrokWatchMessage(int MessageId, DateTimeOffset MessageDate, WatchPolicy Policy,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TelegramMessagePeer? Sender);
