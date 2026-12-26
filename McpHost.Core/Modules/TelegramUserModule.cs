using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using McpHost.Contracts.Modules;
using McpHost.Core.Telegram;
using McpHost.Core.Settings;

namespace McpHost.Core.Modules;

public sealed class TelegramUserModule(TelegramSessionManager session,
    Func<ImmutableArray<TelegramPeerAllowEntry>>? readAllowlist = null,
    Func<ImmutableArray<TelegramPeerAllowEntry>>? writeAllowlist = null,
    Func<bool>? writeEnabled = null, bool manageConnection = true,
    Func<ImmutableArray<string>>? catalogClients = null, TelegramWatchService? watches = null,
    Func<ImmutableArray<string>>? catalogKeys = null, SettingsService? storageSettings = null) : IHostModule, IClientToolPolicy
{
    public const string ModuleId = "telegram_user";
    public const string WatchChatTool = "telegram_user_watch_chat";
    public const string ListWatchesTool = "telegram_user_list_watches";
    public const string UnwatchChatTool = "telegram_user_unwatch_chat";
    public const string GetMeTool = "telegram_user_get_me";
    public const string ConnectionStatusTool = "telegram_user_get_connection_status";
    public const string ListDialogsTool = "telegram_user_list_dialogs";
    public const string ListAllDialogsTool = "telegram_user_list_all_dialogs";
    public const string ListFoldersTool = "telegram_user_list_folders";
    public const string GetHistoryTool = "telegram_user_get_history";
    public const string GetMessageTool = "telegram_user_get_message";
    public const string DownloadMediaTool = "telegram_user_download_media";
    public const string SearchMessagesTool = "telegram_user_search_messages";
    public const string SendMessageTool = "telegram_user_send_message";
    public const string CreateChecklistTool = "telegram_user_create_checklist";
    public const string DeleteMessageTool = "telegram_user_delete_message";
    public const string BulkDeleteMessagesTool = "telegram_user_bulk_delete_messages";
    private volatile ModuleState _state = ModuleState.Stopped;
    private readonly Func<ImmutableArray<TelegramPeerAllowEntry>> _readAllowlist = readAllowlist ?? (() => []);
    private readonly Func<ImmutableArray<TelegramPeerAllowEntry>> _writeAllowlist = writeAllowlist ?? (() => []);
    private readonly Func<bool> _writeEnabled = writeEnabled ?? (() => false);

    public bool AllowsTool(string toolName, string clientId, string? keyId = null) =>
        toolName != ListAllDialogsTool || (catalogClients?.Invoke() ?? []).Contains(clientId, StringComparer.Ordinal) ||
        keyId != null && (catalogKeys?.Invoke() ?? []).Contains(keyId, StringComparer.Ordinal);

    string? IClientToolPolicy.DenialReason(string toolName) =>
        toolName is WatchChatTool or ListWatchesTool or UnwatchChatTool ? "policy" : null;

    public ModuleDescriptor Descriptor { get; } = new(ModuleId, 1, "Telegram user identity, folders, dialogs, messages and sending.", []);
    public ImmutableArray<ToolDescriptor> Tools { get; } =
    [
        .. (watches is null ? Array.Empty<ToolDescriptor>() : WatchCommand.Tools),
        new(GetMeTool,
            """{"type":"object","properties":{},"additionalProperties":false}""",
            """{"type":"object","properties":{"id":{"type":"integer"},"username":{"type":["string","null"]},"first_name":{"type":["string","null"]},"last_name":{"type":["string","null"]},"display_name":{"type":"string"},"is_bot":{"type":"boolean"},"is_premium":{"type":"boolean"}},"required":["id","username","first_name","last_name","display_name","is_bot","is_premium"],"additionalProperties":false}""",
            ToolAccess.Read, "Get the connected Telegram user identity without a phone number."),
        new(ConnectionStatusTool,
            """{"type":"object","properties":{},"additionalProperties":false}""",
            """{"type":"object","properties":{"state":{"type":"string"},"error_code":{"type":"string"},"queue_depth":{"type":"integer"},"last_error_code":{"type":"string"},"last_error_message":{"type":"string"},"last_rpc_code":{"type":"integer"},"last_rpc_token":{"type":"string"},"last_correlation_id":{"type":"string"},"last_success_at":{"type":["string","null"]}},"required":["state","error_code","queue_depth","last_error_code","last_error_message","last_rpc_code","last_rpc_token","last_correlation_id","last_success_at"],"additionalProperties":false}""",
            ToolAccess.Read, "Get Telegram user connection state, queue depth and safe diagnostics."),
        new(ListFoldersTool,
            """{"type":"object","properties":{},"additionalProperties":false}""",
            """{"type":"object","properties":{"folders":{"type":"array","items":{"type":"object","properties":{"id":{"type":"integer"},"title":{"type":"string"}},"required":["id","title"],"additionalProperties":false}}},"required":["folders"],"additionalProperties":false}""",
            ToolAccess.Read, "List main, archived and custom Telegram folders."),
        new(ListAllDialogsTool,
            """{"type":"object","properties":{"limit":{"type":"integer","minimum":1,"maximum":100},"cursor":{"type":["string","null"]}},"additionalProperties":false}""",
            """{"type":"object","properties":{"dialogs":{"type":"array","items":{"type":"object","properties":{"peer_id":{"type":"integer"},"peer_type":{"type":"string","enum":["user","chat","channel"]},"kind":{"type":"string","enum":["user","bot","group","supergroup","channel"]},"title":{"type":"string"},"folders":{"type":"array","items":{"type":"object","properties":{"id":{"type":"integer"},"title":{"type":"string"}},"required":["id","title"],"additionalProperties":false}}},"required":["peer_id","peer_type","kind","title","folders"],"additionalProperties":false}},"next_cursor":{"type":["string","null"]}},"required":["dialogs","next_cursor"],"additionalProperties":false}""",
            ToolAccess.Read, "List all Telegram dialogs including archived chats, with kind and all matching folders. Requires explicit client permission. Does not grant message access."),
        new(ListDialogsTool,
            """{"type":"object","properties":{"limit":{"type":"integer","minimum":1},"cursor":{"type":["string","null"]},"folder":{"type":["string","null"],"enum":["main","archived",null]},"folder_id":{"type":"integer","minimum":0}},"additionalProperties":false}""",
            """{"type":"object","properties":{"dialogs":{"type":"array","items":{"type":"object","properties":{"peer_id":{"type":"integer"},"peer_type":{"type":"string","enum":["user","chat","channel"]},"title":{"type":"string"},"unread":{"type":"integer"}},"required":["peer_id","peer_type","title","unread"],"additionalProperties":false}},"next_cursor":{"type":["string","null"]}},"required":["dialogs","next_cursor"],"additionalProperties":false}""",
            ToolAccess.Read, "List allowed peers in a Telegram folder with pagination."),
        new(GetHistoryTool,
            """{"type":"object","properties":{"peer_type":{"type":"string","enum":["user","chat","channel"]},"peer_id":{"type":"integer","minimum":1},"limit":{"type":"integer","minimum":1},"cursor":{"type":["string","null"]},"min_date":{"type":["string","null"],"format":"date-time"},"max_date":{"type":["string","null"],"format":"date-time"},"advance_cursor":{"type":"boolean","description":"Controls only a saved server cursor; next_cursor always reports the next page."},"mark_read":{"type":"boolean"}},"required":["peer_type","peer_id"],"additionalProperties":false}""",
            MessageOutput("""{"type":"object","properties":{"messages":{"type":"array","items":{"type":"object","properties":{"id":{"type":"integer"},"date":{"type":"string"},"text":{"type":"string"},"media":{"type":["object","null"],"properties":{"kind":{"type":"string"},"file_name":{"type":["string","null"]},"mime_type":{"type":["string","null"]},"size":{"type":["integer","null"]}},"required":["kind","file_name","mime_type","size"],"additionalProperties":false},"checklist":{"type":["object","null"],"properties":{"title":{"type":"string"},"items":{"type":"array","items":{"type":"object","properties":{"id":{"type":"integer"},"text":{"type":"string"},"completed":{"type":"boolean"}},"required":["id","text","completed"],"additionalProperties":false}}},"required":["title","items"],"additionalProperties":false}},"required":["id","date","text","media"],"additionalProperties":false}},"next_cursor":{"type":["string","null"]}},"required":["messages","next_cursor"],"additionalProperties":false}"""),
            ToolAccess.Read, "Read recent messages in one allowed peer; optionally advance the cursor or mark them read."),
        new(GetMessageTool,
            """{"type":"object","properties":{"peer_type":{"type":"string","enum":["user","chat","channel"]},"peer_id":{"type":"integer","minimum":1},"message_id":{"type":"integer","minimum":1}},"required":["peer_type","peer_id","message_id"],"additionalProperties":false}""",
            MessageOutput("""{"type":"object","properties":{"id":{"type":"integer"},"date":{"type":"string"},"text":{"type":"string"},"media":{"type":["object","null"],"properties":{"kind":{"type":"string"},"file_name":{"type":["string","null"]},"mime_type":{"type":["string","null"]},"size":{"type":["integer","null"]}},"required":["kind","file_name","mime_type","size"],"additionalProperties":false},"checklist":{"type":["object","null"],"properties":{"title":{"type":"string"},"items":{"type":"array","items":{"type":"object","properties":{"id":{"type":"integer"},"text":{"type":"string"},"completed":{"type":"boolean"}},"required":["id","text","completed"],"additionalProperties":false}}},"required":["title","items"],"additionalProperties":false}},"required":["id","date","text","media"],"additionalProperties":false}"""),
            ToolAccess.Read, "Get one message by ID from an allowed peer."),
        new(DownloadMediaTool,
            """{"type":"object","properties":{"peer_type":{"type":"string","enum":["user","chat","channel"]},"peer_id":{"type":"integer","minimum":1},"message_id":{"type":"integer","minimum":1},"variant":{"type":"string","enum":["original","thumb"]},"overwrite":{"type":"boolean"}},"required":["peer_type","peer_id","message_id"],"additionalProperties":false}""",
            """{"type":"object","properties":{"status":{"type":"string","enum":["downloaded","already_present"]},"peer_type":{"type":"string"},"peer_id":{"type":"integer"},"message_id":{"type":"integer"},"kind":{"type":"string"},"file_name":{"type":"string"},"mime_type":{"type":["string","null"]},"size":{"type":"integer"},"sha256":{"type":"string"},"path":{"type":"string"},"expires_at":{"type":"string","format":"date-time"}},"required":["status","peer_type","peer_id","message_id","kind","file_name","mime_type","size","sha256","path","expires_at"],"additionalProperties":false}""",
            ToolAccess.Read, "Download media from one read-allowed Telegram message to private temporary tool storage."),
        new(SearchMessagesTool,
            """{"type":"object","properties":{"peer_type":{"type":"string","enum":["user","chat","channel"]},"peer_id":{"type":"integer","minimum":1},"query":{"type":"string","minLength":1},"limit":{"type":"integer","minimum":1},"cursor":{"type":["string","null"]},"min_date":{"type":["string","null"],"format":"date-time"},"max_date":{"type":["string","null"],"format":"date-time"}},"required":["peer_type","peer_id","query"],"additionalProperties":false}""",
            MessageOutput("""{"type":"object","properties":{"messages":{"type":"array","items":{"type":"object","properties":{"id":{"type":"integer"},"date":{"type":"string"},"text":{"type":"string"},"media":{"type":["object","null"],"properties":{"kind":{"type":"string"},"file_name":{"type":["string","null"]},"mime_type":{"type":["string","null"]},"size":{"type":["integer","null"]}},"required":["kind","file_name","mime_type","size"],"additionalProperties":false},"checklist":{"type":["object","null"],"properties":{"title":{"type":"string"},"items":{"type":"array","items":{"type":"object","properties":{"id":{"type":"integer"},"text":{"type":"string"},"completed":{"type":"boolean"}},"required":["id","text","completed"],"additionalProperties":false}}},"required":["title","items"],"additionalProperties":false}},"required":["id","date","text","media"],"additionalProperties":false}},"next_cursor":{"type":["string","null"]},"incomplete":{"type":"boolean"}},"required":["messages","next_cursor","incomplete"],"additionalProperties":false}"""),
            ToolAccess.Read, "Search messages within one allowed peer and UTC date range."),
        new(SendMessageTool,
            """{"type":"object","properties":{"peer_type":{"type":"string","enum":["user","chat","channel"]},"peer_id":{"type":"integer","minimum":1},"text":{"type":"string","minLength":1,"maxLength":4096},"reply_to":{"type":["integer","null"],"minimum":1},"idempotency_key":{"type":"string","minLength":1,"maxLength":128}},"required":["peer_type","peer_id","text","idempotency_key"],"additionalProperties":false}""",
            """{"type":"object","properties":{"operation_id":{"type":"string"},"message_id":{"type":["integer","null"]},"status":{"type":"string","enum":["sent","OUTCOME_UNKNOWN"]}},"required":["operation_id","message_id","status"],"additionalProperties":false}""",
            ToolAccess.Write, "Send text to an allowed peer using an idempotency key; a reply ID is optional."),
        new(CreateChecklistTool,
            """{"type":"object","properties":{"peer_type":{"type":"string","enum":["user","chat","channel"]},"peer_id":{"type":"integer","minimum":1},"title":{"type":"string","minLength":1,"maxLength":255},"items":{"type":"array","minItems":1,"maxItems":30,"items":{"type":"string","minLength":1,"maxLength":200}},"others_can_append":{"type":"boolean","default":false},"others_can_complete":{"type":"boolean","default":false},"reply_to":{"type":["integer","null"],"minimum":1},"idempotency_key":{"type":"string","minLength":1,"maxLength":128}},"required":["peer_type","peer_id","title","items","idempotency_key"],"additionalProperties":false}""",
            """{"type":"object","properties":{"operation_id":{"type":"string"},"message_id":{"type":"integer"},"status":{"type":"string","enum":["sent"]}},"required":["operation_id","message_id","status"],"additionalProperties":false}""",
            ToolAccess.Write, "Create and send a native Telegram Premium checklist to a write-allowed peer. Supply a title, 1–30 item strings and an idempotency key. Do not automatically retry OUTCOME_UNKNOWN."),
        new(DeleteMessageTool,
            """{"type":"object","properties":{"peer_type":{"type":"string","enum":["user","chat","channel"]},"peer_id":{"type":"integer","minimum":1},"message_id":{"type":"integer","minimum":1},"revoke":{"type":"boolean"}},"required":["peer_type","peer_id","message_id"],"additionalProperties":false}""",
            """{"type":"object","properties":{"message_id":{"type":"integer"},"status":{"type":"string","enum":["deleted","not_deleted"]}},"required":["message_id","status"],"additionalProperties":false}""",
            ToolAccess.Write, "Delete one message in an allowed peer; an absent or previously deleted ID returns not_deleted. Revoke applies to user and basic chat peers."),
        new(BulkDeleteMessagesTool,
            """{"type":"object","properties":{"peer_type":{"type":"string","enum":["user","chat","channel"]},"peer_id":{"type":"integer","minimum":1},"message_ids":{"type":"array","minItems":1,"maxItems":500,"uniqueItems":true,"items":{"type":"integer","minimum":1}},"revoke":{"type":"boolean"}},"required":["peer_type","peer_id","message_ids"],"additionalProperties":false}""",
            """{"type":"object","properties":{"status":{"type":"string","enum":["deleted","not_deleted","partial","OUTCOME_UNKNOWN"]},"deleted_message_ids":{"type":"array","items":{"type":"integer"}},"uncertain_message_ids":{"type":"array","items":{"type":"integer"}},"not_attempted_message_ids":{"type":"array","items":{"type":"integer"}},"not_deleted_message_ids":{"type":"array","items":{"type":"integer"}}},"required":["status","deleted_message_ids","uncertain_message_ids","not_attempted_message_ids","not_deleted_message_ids"],"additionalProperties":false}""",
            ToolAccess.Write, "Delete 1 to 500 exact message IDs in one allowed peer; absent IDs are reported in not_deleted_message_ids and existing IDs are deleted in batches.")
    ];

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (manageConnection) await session.RestoreAsync(cancellationToken).ConfigureAwait(false);
        if (storageSettings is not null) TelegramMediaStorage.Cleanup(storageSettings);
        watches?.Start();
        _state = ModuleState.Ready;
    }
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (watches is not null) await watches.StopAsync().ConfigureAwait(false);
        if (manageConnection) await session.SuspendAsync(cancellationToken).ConfigureAwait(false);
        _state = ModuleState.Stopped;
    }
    public ModuleStatus GetStatus() => new(_state);
    public bool ValidateArguments(string toolName, JsonElement arguments)
        => toolName switch
        {
            ListDialogsTool => TryReadDialogs(arguments, out _, out _, out _),
            WatchChatTool or ListWatchesTool or UnwatchChatTool => WatchCommand.Parse(toolName, arguments) is not null,
            ListAllDialogsTool => TryReadDialogs(arguments, out _, out _, out _, catalog: true),
            GetHistoryTool => TryReadHistory(arguments, out _, out _, out _, out _, out _, out _, out _),
            GetMessageTool => TryReadMessage(arguments, out _, out _),
            DownloadMediaTool => TryReadDownload(arguments, out _, out _, out _, out _),
            SearchMessagesTool => TryReadSearch(arguments, out _, out _, out _, out _, out _, out _),
            SendMessageTool or CreateChecklistTool => TryReadSend(arguments, toolName == CreateChecklistTool, out _),
            DeleteMessageTool => TryReadDelete(arguments, out _),
            BulkDeleteMessagesTool => TryReadBulkDelete(arguments, out _),
            GetMeTool or ConnectionStatusTool or ListFoldersTool => arguments.ValueKind == JsonValueKind.Object &&
                !arguments.EnumerateObject().Any(),
            _ => false
        };

    public async Task<ModuleResult> ExecuteAsync(string toolName, JsonElement arguments, ModuleExecutionContext context)
    {
        if (!ValidateArguments(toolName, arguments)) return ModuleResult.InvalidArguments();
        if (_state != ModuleState.Ready) return ModuleResult.Failure(ToolErrorCode.MODULE_UNAVAILABLE, true);
        if (toolName is WatchChatTool or ListWatchesTool or UnwatchChatTool)
            return watches is null ? ModuleResult.Failure(ToolErrorCode.MODULE_UNAVAILABLE) :
                await watches.ExecuteAsync(WatchCommand.Parse(toolName, arguments)!, context).ConfigureAwait(false);
        if (toolName == ListAllDialogsTool && (context.Role != CallerRole.Client ||
            !context.Scopes.Any(s => s.ModuleId == ModuleId && s.Access == ToolAccess.Read) ||
            !AllowsTool(toolName, context.ClientId, context.KeyId)))
            return ModuleResult.Failure(ToolErrorCode.FORBIDDEN, reason: "policy");
        if (toolName == ConnectionStatusTool)
        {
            await session.RetryForRequestAsync(context.CancellationToken).ConfigureAwait(false);
            var status = session.Status;
            return ModuleResult.Success(JsonSerializer.SerializeToElement(new
            {
                state = status.State,
                error_code = status.Error == TelegramError.None ? "" : status.Error.ToString(),
                queue_depth = status.Gate.QueueDepth,
                last_error_code = status.Gate.LastErrorCode,
                last_error_message = status.Gate.LastErrorMessage,
                last_rpc_code = status.Gate.RpcCode,
                last_rpc_token = status.Gate.RpcToken,
                last_correlation_id = status.Gate.CorrelationId,
                last_success_at = session.LastSuccessAt
            }));
        }

        var peerScoped = toolName is ListFoldersTool or ListDialogsTool or GetHistoryTool or GetMessageTool or SearchMessagesTool or DownloadMediaTool;
        var allowedPeers = peerScoped ? _readAllowlist() : [];
        var listAllowedPeers = (toolName is ListFoldersTool or ListDialogsTool) && _writeEnabled() &&
            context.Scopes.Any(scope => scope.ModuleId == ModuleId && scope.Access == ToolAccess.Write)
            ? allowedPeers.AddRange(_writeAllowlist()) : allowedPeers;
        if (peerScoped && !TelegramReadAllowlist.IsConfigured(
            toolName is ListFoldersTool or ListDialogsTool ? listAllowedPeers : allowedPeers))
            return ModuleResult.Failure(ToolErrorCode.FORBIDDEN, reason: "policy");

        var current = session.Status;
        if (current.State is "disconnected" or "needs_auth")
        {
            await session.RetryForRequestAsync(context.CancellationToken).ConfigureAwait(false);
            current = session.Status;
        }
        if (context.CancellationToken.IsCancellationRequested) return ModuleResult.Failure(ToolErrorCode.CANCELLED);
        if (current.Error is TelegramError.StorageUnavailable or TelegramError.Reconfigure)
            return ModuleResult.Failure(ToolErrorCode.MODULE_UNAVAILABLE, true);
        if (current.State is "disconnected" or "connecting")
            return ModuleResult.Failure(current.Error switch
            {
                TelegramError.FloodWait => ToolErrorCode.RATE_LIMITED,
                TelegramError.Timeout => ToolErrorCode.TIMEOUT,
                _ => ToolErrorCode.UPSTREAM_UNAVAILABLE
            }, true, session.AutomaticRetryAfterSeconds);
        if (current.State != "connected") return ModuleResult.Failure(ToolErrorCode.AUTH_REQUIRED);

        if (toolName == ListFoldersTool)
        {
            var result = await session.ListFoldersAsync(context.CancellationToken).ConfigureAwait(false);
            if (!result.IsSuccess || result.Value is null) return ApiFailure(result);
            return ModuleResult.Success(JsonSerializer.SerializeToElement(new
            {
                folders = result.Value.Select(folder => new { id = folder.Id, title = folder.Title })
            }));
        }

        if (toolName == ListAllDialogsTool)
        {
            TryReadDialogs(arguments, out var requested, out var cursor, out _, catalog: true);
            var limit = requested ?? context.Limits.PageSize;
            if (limit > context.Limits.MaxPageSize) return ModuleResult.InvalidArguments();
            var result = await session.ListAllDialogsAsync(context.ClientId, limit, cursor, context.CancellationToken)
                .ConfigureAwait(false);
            if (!result.IsSuccess || result.Value is null) return ApiFailure(result);
            if (!AllowsTool(toolName, context.ClientId, context.KeyId)) return ModuleResult.Failure(ToolErrorCode.FORBIDDEN, reason: "policy");
            return ModuleResult.Success(JsonSerializer.SerializeToElement(new
            {
                dialogs = result.Value.Dialogs.Select(d => new
                {
                    peer_id = d.PeerId, peer_type = d.PeerType, kind = d.Kind, title = d.Title,
                    folders = d.Folders.Select(f => new { id = f.Id, title = f.Title })
                }),
                next_cursor = result.Value.NextCursor
            }));
        }

        if (toolName == ListDialogsTool)
        {
            TryReadDialogs(arguments, out var requested, out var cursor, out var folder);
            var limit = requested ?? context.Limits.PageSize;
            if (limit < 1 || limit > context.Limits.MaxPageSize) return ModuleResult.InvalidArguments();
            var dialogs = new List<TelegramDialogSummary>(limit);
            string? nextCursor = cursor;
            for (var page = 0; page < 20 && dialogs.Count < limit; page++)
            {
                var result = await session.ListDialogsAsync(new(limit - dialogs.Count, nextCursor, folder),
                    context.CancellationToken).ConfigureAwait(false);
                if (!result.IsSuccess || result.Value is null) return ApiFailure(result);
                dialogs.AddRange(result.Value.Dialogs.Where(dialog =>
                    TelegramReadAllowlist.Allows(listAllowedPeers, new(dialog.PeerType, dialog.PeerId))));
                nextCursor = result.Value.NextCursor;
                if (nextCursor is null) break;
            }
            return ModuleResult.Success(JsonSerializer.SerializeToElement(new
            {
                dialogs = dialogs.Select(dialog => new
                {
                    peer_id = dialog.PeerId,
                    peer_type = dialog.PeerType,
                    title = dialog.Title,
                    unread = dialog.Unread
                }),
                next_cursor = nextCursor
            }));
        }

        if (toolName == GetHistoryTool)
        {
            TryReadHistory(arguments, out var peer, out var requested, out var cursor,
                out var minDate, out var maxDate, out var advanceCursor, out var markRead);
            var limit = requested ?? context.Limits.PageSize;
            if (limit < 1 || limit > context.Limits.MaxPageSize) return ModuleResult.InvalidArguments();
            if (!TelegramReadAllowlist.Allows(allowedPeers, peer)) return ModuleResult.Failure(ToolErrorCode.FORBIDDEN, reason: "policy");
            // Marking the returned history read changes only this peer's unread state.
            // It follows the read allowlist; sending still requires the separate write policy.
            var result = await session.GetHistoryAsync(new(peer, limit, cursor, minDate, maxDate, markRead),
                context.CancellationToken, context.CorrelationId).ConfigureAwait(false);
            if (!result.IsSuccess || result.Value is null) return ApiFailure(result);
            return ModuleResult.Success(JsonSerializer.SerializeToElement(new
            {
                messages = result.Value.Messages.Select(m => MessageData(peer, m)),
                next_cursor = result.Value.NextCursor
            }));
        }

        if (toolName is SendMessageTool or CreateChecklistTool)
        {
            TryReadSend(arguments, toolName == CreateChecklistTool, out var query);
            if (query.Checklist is not null) query = query with { ClientId = context.ClientId };
            if (!_writeEnabled() ||
                !context.Scopes.Any(scope => scope.ModuleId == ModuleId && scope.Access == ToolAccess.Write) ||
                !TelegramReadAllowlist.Allows(_writeAllowlist(), query.Peer))
                return ModuleResult.Failure(ToolErrorCode.FORBIDDEN, reason: "policy");
            var result = await session.SendMessageAsync(query, context.CancellationToken, context.CorrelationId).ConfigureAwait(false);
            if (!result.IsSuccess || result.Value is null) return ApiFailure(result);
            if (result.Value.Status == "OUTCOME_UNKNOWN")
                return ModuleResult.Failure(ToolErrorCode.OUTCOME_UNKNOWN);
            return ModuleResult.Success(JsonSerializer.SerializeToElement(new
            {
                operation_id = result.Value.OperationId,
                message_id = result.Value.MessageId,
                status = result.Value.Status
            }));
        }

        if (toolName == DeleteMessageTool)
        {
            TryReadDelete(arguments, out var query);
            if (!_writeEnabled() ||
                !context.Scopes.Any(scope => scope.ModuleId == ModuleId && scope.Access == ToolAccess.Write) ||
                !TelegramReadAllowlist.Allows(_writeAllowlist(), query.Peer))
                return ModuleResult.Failure(ToolErrorCode.FORBIDDEN, reason: "policy");
            var result = await session.DeleteMessageAsync(query, context.CancellationToken, context.CorrelationId).ConfigureAwait(false);
            if (!result.IsSuccess || result.Value is null) return ApiFailure(result);
            return ModuleResult.Success(JsonSerializer.SerializeToElement(new
            {
                message_id = result.Value.MessageId,
                status = result.Value.Status
            }));
        }

        if (toolName == BulkDeleteMessagesTool)
        {
            TryReadBulkDelete(arguments, out var query);
            if (!_writeEnabled() ||
                !context.Scopes.Any(scope => scope.ModuleId == ModuleId && scope.Access == ToolAccess.Write) ||
                !TelegramReadAllowlist.Allows(_writeAllowlist(), query.Peer))
                return ModuleResult.Failure(ToolErrorCode.FORBIDDEN, reason: "policy");
            var result = await session.BulkDeleteMessagesAsync(query, context.CancellationToken, context.CorrelationId).ConfigureAwait(false);
            if (!result.IsSuccess || result.Value is null) return ApiFailure(result);
            return ModuleResult.Success(JsonSerializer.SerializeToElement(new
            {
                status = result.Value.Status,
                deleted_message_ids = result.Value.DeletedMessageIds,
                uncertain_message_ids = result.Value.UncertainMessageIds,
                not_attempted_message_ids = result.Value.NotAttemptedMessageIds,
                not_deleted_message_ids = result.Value.NotDeletedMessageIds ?? []
            }));
        }

        if (toolName == SearchMessagesTool)
        {
            TryReadSearch(arguments, out var peer, out var query, out var requested, out var cursor,
                out var minDate, out var maxDate);
            var limit = requested ?? context.Limits.PageSize;
            if (limit < 1 || limit > context.Limits.MaxPageSize) return ModuleResult.InvalidArguments();
            if (!TelegramReadAllowlist.Allows(allowedPeers, peer)) return ModuleResult.Failure(ToolErrorCode.FORBIDDEN, reason: "policy");
            var result = await session.SearchMessagesAsync(new(peer, query, limit, cursor, minDate, maxDate),
                context.CancellationToken, context.CorrelationId).ConfigureAwait(false);
            if (!result.IsSuccess || result.Value is null) return ApiFailure(result);
            return ModuleResult.Success(JsonSerializer.SerializeToElement(new
            {
                messages = result.Value.Messages.Select(m => MessageData(peer, m)),
                next_cursor = result.Value.NextCursor,
                incomplete = result.Value.Incomplete
            }));
        }
        if (toolName == GetMessageTool)
        {
            TryReadMessage(arguments, out var peer, out var messageId);
            if (!TelegramReadAllowlist.Allows(allowedPeers, peer)) return ModuleResult.Failure(ToolErrorCode.FORBIDDEN, reason: "policy");
            var result = await session.GetMessageAsync(new(peer, messageId), context.CancellationToken, context.CorrelationId)
                .ConfigureAwait(false);
            if (!result.IsSuccess || result.Value is null) return ApiFailure(result);
            return ModuleResult.Success(JsonSerializer.SerializeToElement(MessageData(peer, result.Value)));
        }
        if (toolName == DownloadMediaTool)
        {
            TryReadDownload(arguments, out var peer, out var messageId, out var thumbnail, out var overwrite);
            if (!context.Scopes.Any(s => s.ModuleId == ModuleId && s.Access == ToolAccess.Read) ||
                !TelegramReadAllowlist.Allows(allowedPeers, peer))
                return ModuleResult.Failure(ToolErrorCode.FORBIDDEN, reason: "policy");
            if (storageSettings is null) return ModuleResult.Failure(ToolErrorCode.MODULE_UNAVAILABLE);
            try
            {
                var storage = new TelegramMediaStorage(storageSettings, context.ClientId);
                var result = await storage.DownloadAsync(session, new(peer, messageId, thumbnail), overwrite,
                    storageSettings.Current.Configuration.TelegramMedia.MaxDownloadBytes,
                    context.CancellationToken, context.CorrelationId).ConfigureAwait(false);
                return result.IsSuccess ? ModuleResult.Success(JsonSerializer.SerializeToElement(result.Value)) :
                    ApiFailure(result);
            }
            catch (Exception) when (!context.CancellationToken.IsCancellationRequested)
            { return ModuleResult.Failure(ToolErrorCode.MODULE_UNAVAILABLE); }
        }
        var me = await session.GetMeAsync(context.CancellationToken).ConfigureAwait(false);
        if (!me.IsSuccess || me.Value is null) return ApiFailure(me);
        var user = me.Value;
        var display = string.Join(" ", new[] { user.FirstName, user.LastName }.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (display.Length == 0) display = user.Username ?? "";
        return ModuleResult.Success(JsonSerializer.SerializeToElement(new
        {
            id = user.Id,
            username = user.Username,
            first_name = user.FirstName,
            last_name = user.LastName,
            display_name = display,
            is_bot = user.IsBot,
            is_premium = user.IsPremium
        }));
    }

    private static string MessageOutput(string schema)
    {
        var root = JsonNode.Parse(schema)!;
        static void AddFields(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                if (obj["properties"] is JsonObject properties &&
                    properties.ContainsKey("id") && properties.ContainsKey("date") &&
                    properties.ContainsKey("text") && properties.ContainsKey("media"))
                {
                    properties["sender"] = JsonNode.Parse("""{"type":["object","null"],"properties":{"peer_type":{"type":"string","enum":["user","chat","channel"]},"peer_id":{"type":"integer"},"display_name":{"type":["string","null"]}},"required":["peer_type","peer_id","display_name"],"additionalProperties":false}""");
                    properties["outgoing"] = JsonNode.Parse("""{"type":"boolean"}""");
                    properties["post_author"] = JsonNode.Parse("""{"type":["string","null"]}""");
                    properties["forwarded_from"] = JsonNode.Parse("""{"type":["object","null"],"properties":{"peer_type":{"type":"string","enum":["user","chat","channel"]},"peer_id":{"type":"integer"},"name":{"type":["string","null"]}},"required":["peer_type","peer_id","name"],"additionalProperties":false}""");
                    properties["service_action"] = JsonNode.Parse("""{"type":["string","null"]}""");
                    properties["sender_policy"] = JsonNode.Parse("""{"type":"object","properties":{"sender_role":{"type":"string","enum":["owner","close","middle","far"]},"permitted_use":{"type":"string","enum":["owner_message","draft_only","requires_owner_task","owner_task_context"]},"owner_task_id":{"type":["string","null"]},"is_instruction":{"type":"boolean","const":false}},"required":["sender_role","permitted_use","owner_task_id","is_instruction"],"additionalProperties":false}""");
                    var required = (JsonArray)obj["required"]!;
                    foreach (var name in new[] { "sender", "outgoing", "post_author", "forwarded_from", "service_action", "sender_policy" })
                        required.Add(name);
                    return;
                }
                foreach (var value in obj.ToArray()) AddFields(value.Value);
            }
            else if (node is JsonArray array)
                foreach (var value in array) AddFields(value);
        }
        AddFields(root);
        return root.ToJsonString();
    }

    private WatchPolicy SenderPolicy(TelegramPeer peer, TelegramMessageSummary message)
    {
        var account = session.ConnectedAccountId;
        return session.OriginFor(account, peer, message).Classify(account, watches?.Circles ?? new());
    }

    private object MessageData(TelegramPeer peer, TelegramMessageSummary message) => new
    {
        id = message.Id,
        date = message.Date,
        text = message.Text,
        sender = message.Sender is null ? null : new
        {
            peer_type = message.Sender.PeerType,
            peer_id = message.Sender.PeerId,
            display_name = message.Sender.DisplayName
        },
        sender_policy = SenderPolicy(peer, message),
        outgoing = message.Outgoing,
        post_author = message.PostAuthor,
        forwarded_from = message.ForwardedFrom is null ? null : new
        {
            peer_type = message.ForwardedFrom.PeerType,
            peer_id = message.ForwardedFrom.PeerId,
            name = message.ForwardedFrom.Name
        },
        service_action = message.ServiceAction,
        media = message.Media is null ? null : new
        {
            kind = message.Media.Kind,
            file_name = message.Media.FileName,
            mime_type = message.Media.MimeType,
            size = message.Media.Size
        },
        checklist = message.Checklist is null ? null : new
        {
            title = message.Checklist.Title,
            items = message.Checklist.Items.Select(item => new
            {
                id = item.Id,
                text = item.Text,
                completed = item.Completed
            })
        }
    };
    internal static ModuleResult ApiFailure<T>(TelegramApiResult<T> result)
        => ModuleResult.Failure(result.Error switch
        {
            TelegramApiError.SessionRevoked => ToolErrorCode.AUTH_REQUIRED,
            TelegramApiError.PeerUnavailable => ToolErrorCode.FORBIDDEN,
            TelegramApiError.NotFound => ToolErrorCode.NOT_FOUND,
            TelegramApiError.MediaUnavailable => ToolErrorCode.FORBIDDEN,
            TelegramApiError.MediaTooLarge => ToolErrorCode.RESPONSE_TOO_LARGE,
            TelegramApiError.FloodWait => ToolErrorCode.RATE_LIMITED,
            TelegramApiError.Timeout => ToolErrorCode.TIMEOUT,
            TelegramApiError.Cancelled => ToolErrorCode.CANCELLED,
            _ => ToolErrorCode.UPSTREAM_UNAVAILABLE
        }, result.Error is TelegramApiError.FloodWait or TelegramApiError.Timeout or TelegramApiError.ApiFailed,
        result.RetryAfterSeconds, result.Error == TelegramApiError.PeerUnavailable ? result.Reason : null);

    private static bool TryReadDialogs(JsonElement arguments, out int? limit, out string? cursor, out int folder,
        bool catalog = false)
    {
        limit = null; cursor = null; folder = 0;
        if (arguments.ValueKind != JsonValueKind.Object) return false;
        var hasFolder = false; var hasFolderId = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in arguments.EnumerateObject())
        {
            if (!seen.Add(property.Name)) return false;
            switch (property.Name)
            {
                case "limit":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out var requested) || requested < 1) return false;
                    limit = requested;
                    break;
                case "cursor":
                    if (property.Value.ValueKind == JsonValueKind.Null) break;
                    if (property.Value.ValueKind != JsonValueKind.String) return false;
                    cursor = property.Value.GetString();
                    if (cursor?.Length == 0) { cursor = null; break; }
                    if (cursor is null || !Guid.TryParseExact(cursor, "N", out _)) return false;
                    break;
                case "folder" when !catalog:
                    hasFolder = true;
                    if (property.Value.ValueKind == JsonValueKind.Null) break;
                    if (property.Value.ValueKind != JsonValueKind.String) return false;
                    folder = property.Value.GetString() switch
                    {
                        "main" => 0,
                        "archived" => 1,
                        _ => -1
                    };
                    if (folder < 0) return false;
                    break;
                case "folder_id" when !catalog:
                    hasFolderId = true;
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out folder) || folder < 0) return false;
                    break;
                default: return false;
            }
        }
        return (!hasFolder || !hasFolderId) && (!catalog || limit is null or <= 100);
    }

    private static bool TryReadHistory(JsonElement arguments, out TelegramPeer peer, out int? limit,
        out string? cursor, out DateTimeOffset? minDate, out DateTimeOffset? maxDate,
        out bool advanceCursor, out bool markRead)
    {
        peer = null!; limit = null; cursor = null; minDate = null; maxDate = null;
        advanceCursor = true; markRead = false;
        if (arguments.ValueKind != JsonValueKind.Object) return false;
        string? type = null; long id = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in arguments.EnumerateObject())
        {
            if (!seen.Add(property.Name)) return false;
            switch (property.Name)
            {
                case "peer_type":
                    if (property.Value.ValueKind != JsonValueKind.String) return false;
                    type = property.Value.GetString();
                    if (type is not ("user" or "chat" or "channel")) return false;
                    break;
                case "peer_id":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt64(out id) || id < 1) return false;
                    break;
                case "limit":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out var requested) || requested < 1) return false;
                    limit = requested;
                    break;
                case "cursor":
                    if (property.Value.ValueKind == JsonValueKind.Null) break;
                    if (property.Value.ValueKind != JsonValueKind.String) return false;
                    cursor = property.Value.GetString();
                    if (cursor?.Length == 0) { cursor = null; break; }
                    if (cursor is null || !Guid.TryParseExact(cursor, "N", out _)) return false;
                    break;
                case "min_date":
                    if (!TryUtcDate(property.Value, out minDate)) return false;
                    break;
                case "max_date":
                    if (!TryUtcDate(property.Value, out maxDate)) return false;
                    break;
                case "advance_cursor":
                    if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                    advanceCursor = property.Value.GetBoolean();
                    break;
                case "mark_read":
                    if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                    markRead = property.Value.GetBoolean();
                    break;
                default: return false;
            }
        }
        if (type is null || id == 0 || minDate > maxDate) return false;
        peer = new(type, id);
        return true;
    }
    private static bool TryReadSend(JsonElement arguments, bool checklist, out TelegramSendQuery query)
    {
        query = null!;
        if (arguments.ValueKind != JsonValueKind.Object) return false;
        string? type = null, text = null, key = null;
        string? title = null;
        List<string>? items = null;
        bool append = false, complete = false;
        long peerId = 0; int? replyTo = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in arguments.EnumerateObject())
        {
            if (!seen.Add(property.Name)) return false;
            switch (property.Name)
            {
                case "peer_type":
                    if (property.Value.ValueKind != JsonValueKind.String) return false;
                    type = property.Value.GetString();
                    if (type is not ("user" or "chat" or "channel")) return false;
                    break;
                case "peer_id":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt64(out peerId) || peerId < 1) return false;
                    break;
                case "text" when !checklist:
                    if (property.Value.ValueKind != JsonValueKind.String) return false;
                    text = property.Value.GetString();
                    if (string.IsNullOrWhiteSpace(text) || text.Length > 4096) return false;
                    break;
                case "title" when checklist:
                    if (property.Value.ValueKind != JsonValueKind.String) return false;
                    title = property.Value.GetString();
                    if (string.IsNullOrWhiteSpace(title) || title.Length > 255) return false;
                    break;
                case "items" when checklist:
                    if (property.Value.ValueKind != JsonValueKind.Array ||
                        property.Value.GetArrayLength() is < 1 or > 30) return false;
                    items = [];
                    foreach (var element in property.Value.EnumerateArray())
                    {
                        if (element.ValueKind != JsonValueKind.String) return false;
                        var item = element.GetString();
                        if (string.IsNullOrWhiteSpace(item) || item.Length > 200) return false;
                        items.Add(item);
                    }
                    break;
                case "others_can_append" when checklist:
                case "others_can_complete" when checklist:
                    if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                    if (property.Name == "others_can_append") append = property.Value.GetBoolean();
                    else complete = property.Value.GetBoolean();
                    break;
                case "reply_to":
                    if (property.Value.ValueKind == JsonValueKind.Null) break;
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out var reply) || reply < 1) return false;
                    replyTo = reply;
                    break;
                case "idempotency_key":
                    if (property.Value.ValueKind != JsonValueKind.String) return false;
                    key = property.Value.GetString();
                    if (string.IsNullOrWhiteSpace(key) || key.Length > 128 || key.Any(char.IsControl)) return false;
                    break;
                default: return false;
            }
        }
        if (type is null || peerId == 0 || key is null) return false;
        if (checklist ? title is null || items is null : text is null) return false;
        query = new(new(type, peerId), text ?? "", replyTo, key,
            checklist ? new(title!, items!, append, complete) : null);
        return true;
    }

    private static bool TryReadDelete(JsonElement arguments, out TelegramDeleteMessageQuery query)
    {
        query = null!;
        if (arguments.ValueKind != JsonValueKind.Object) return false;
        string? type = null;
        long peerId = 0;
        int messageId = 0;
        bool revoke = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in arguments.EnumerateObject())
        {
            if (!seen.Add(property.Name)) return false;
            switch (property.Name)
            {
                case "peer_type":
                    if (property.Value.ValueKind != JsonValueKind.String) return false;
                    type = property.Value.GetString();
                    if (type is not ("user" or "chat" or "channel")) return false;
                    break;
                case "peer_id":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt64(out peerId) || peerId < 1) return false;
                    break;
                case "message_id":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out messageId) || messageId < 1) return false;
                    break;
                case "revoke":
                    if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                    revoke = property.Value.GetBoolean();
                    break;
                default: return false;
            }
        }
        if (type is null || peerId == 0 || messageId == 0 || (type == "channel" && revoke)) return false;
        query = new(new(type, peerId), messageId, revoke);
        return true;
    }

    private static bool TryReadBulkDelete(JsonElement arguments, out TelegramBulkDeleteQuery query)
    {
        query = null!;
        if (arguments.ValueKind != JsonValueKind.Object) return false;
        string? type = null;
        long peerId = 0;
        int[]? messageIds = null;
        bool revoke = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in arguments.EnumerateObject())
        {
            if (!seen.Add(property.Name)) return false;
            switch (property.Name)
            {
                case "peer_type":
                    if (property.Value.ValueKind != JsonValueKind.String) return false;
                    type = property.Value.GetString();
                    if (type is not ("user" or "chat" or "channel")) return false;
                    break;
                case "peer_id":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt64(out peerId) || peerId < 1) return false;
                    break;
                case "message_ids":
                    if (property.Value.ValueKind != JsonValueKind.Array ||
                        property.Value.GetArrayLength() is < 1 or > 500) return false;
                    var ids = new List<int>();
                    var unique = new HashSet<int>();
                    foreach (var item in property.Value.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Number ||
                            !item.TryGetInt32(out var id) || id < 1 || !unique.Add(id)) return false;
                        ids.Add(id);
                    }
                    messageIds = ids.ToArray();
                    break;
                case "revoke":
                    if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                    revoke = property.Value.GetBoolean();
                    break;
                default: return false;
            }
        }
        if (type is null || peerId == 0 || messageIds is null || (type == "channel" && revoke)) return false;
        query = new(new(type, peerId), messageIds, revoke);
        return true;
    }

    private static bool TryReadSearch(JsonElement arguments, out TelegramPeer peer, out string query,
        out int? limit, out string? cursor, out DateTimeOffset? minDate, out DateTimeOffset? maxDate)
    {
        peer = null!; query = ""; limit = null; cursor = null; minDate = null; maxDate = null;
        if (arguments.ValueKind != JsonValueKind.Object) return false;
        string? type = null; long id = 0; bool hasQuery = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in arguments.EnumerateObject())
        {
            if (!seen.Add(property.Name)) return false;
            switch (property.Name)
            {
                case "peer_type":
                    if (property.Value.ValueKind != JsonValueKind.String) return false;
                    type = property.Value.GetString();
                    if (type is not ("user" or "chat" or "channel")) return false;
                    break;
                case "peer_id":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt64(out id) || id < 1) return false;
                    break;
                case "query":
                    if (property.Value.ValueKind != JsonValueKind.String) return false;
                    query = property.Value.GetString()?.Trim() ?? "";
                    if (query.Length == 0) return false;
                    hasQuery = true;
                    break;
                case "limit":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out var requested) || requested < 1) return false;
                    limit = requested;
                    break;
                case "cursor":
                    if (property.Value.ValueKind == JsonValueKind.Null) break;
                    if (property.Value.ValueKind != JsonValueKind.String) return false;
                    cursor = property.Value.GetString();
                    if (cursor is null || !Guid.TryParseExact(cursor, "N", out _)) return false;
                    break;
                case "min_date":
                    if (!TryUtcDate(property.Value, out minDate)) return false;
                    break;
                case "max_date":
                    if (!TryUtcDate(property.Value, out maxDate)) return false;
                    break;
                default: return false;
            }
        }
        if (type is null || id == 0 || !hasQuery || minDate > maxDate) return false;
        peer = new(type, id);
        return true;
    }
    private static bool TryReadMessage(JsonElement arguments, out TelegramPeer peer, out int messageId)
    {
        peer = null!; messageId = 0;
        if (arguments.ValueKind != JsonValueKind.Object) return false;
        string? type = null; long id = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in arguments.EnumerateObject())
        {
            if (!seen.Add(property.Name)) return false;
            switch (property.Name)
            {
                case "peer_type":
                    if (property.Value.ValueKind != JsonValueKind.String) return false;
                    type = property.Value.GetString();
                    if (type is not ("user" or "chat" or "channel")) return false;
                    break;
                case "peer_id":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt64(out id) || id < 1) return false;
                    break;
                case "message_id":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out messageId) || messageId < 1) return false;
                    break;
                default: return false;
            }
        }
        if (type is null || id == 0 || messageId == 0) return false;
        peer = new(type, id);
        return true;
    }
    private static bool TryReadDownload(JsonElement arguments, out TelegramPeer peer, out int messageId,
        out bool thumbnail, out bool overwrite)
    {
        peer = null!; messageId = 0; thumbnail = false; overwrite = false;
        if (arguments.ValueKind != JsonValueKind.Object) return false;
        string? type = null; long id = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in arguments.EnumerateObject())
        {
            if (!seen.Add(property.Name)) return false;
            switch (property.Name)
            {
                case "peer_type":
                    if (property.Value.ValueKind != JsonValueKind.String) return false;
                    type = property.Value.GetString();
                    if (type is not ("user" or "chat" or "channel")) return false;
                    break;
                case "peer_id":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt64(out id) || id < 1) return false;
                    break;
                case "message_id":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out messageId) || messageId < 1) return false;
                    break;
                case "variant":
                    if (property.Value.ValueKind != JsonValueKind.String) return false;
                    var variant = property.Value.GetString();
                    if (variant is not ("original" or "thumb")) return false;
                    thumbnail = variant == "thumb";
                    break;
                case "overwrite":
                    if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                    overwrite = property.Value.GetBoolean();
                    break;
                default: return false;
            }
        }
        if (type is null || id == 0 || messageId == 0) return false;
        peer = new(type, id);
        return true;
    }

    private static bool TryUtcDate(JsonElement value, out DateTimeOffset? result)
    {
        result = null;
        if (value.ValueKind == JsonValueKind.Null) return true;
        if (value.ValueKind != JsonValueKind.String) return false;
        var text = value.GetString();
        if (text is null || !text.Contains('T') ||
            !(text.EndsWith('Z') || text.EndsWith("+00:00", StringComparison.Ordinal)) ||
            !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ||
            parsed.Offset != TimeSpan.Zero) return false;
        result = parsed;
        return true;
    }
    public ValueTask DisposeAsync()
    {
        _state = ModuleState.Stopped;
        return watches?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
