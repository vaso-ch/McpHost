using System.Collections.Immutable;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Element;
using McpHost.Core.Settings;

namespace McpHost.Core.Modules;

public sealed class ElementUserModule(ElementClient client, Func<AppConfiguration> configuration) : IHostModule
{
    public const string ModuleId = "element_user";
    public const string StatusTool = "element_user_get_connection_status";
    public const string ListRoomsTool = "element_user_list_rooms";
    public const string HistoryTool = "element_user_get_history";
    public const string GetEventTool = "element_user_get_event";
    private const string EventOutputSchema = """{"type":"object","properties":{"event_id":{"type":"string"},"sender_id":{"type":"string"},"date":{"type":"string"},"type":{"type":"string"},"msgtype":{"type":["string","null"]},"text":{"type":"string"},"redacted":{"type":"boolean"},"edited":{"type":"boolean"},"unsupported":{"type":"boolean"}},"required":["event_id","sender_id","date","type","msgtype","text","redacted","edited","unsupported"],"additionalProperties":false}""";
    private static string HistoryOutputSchema =>
        "{\"type\":\"object\",\"properties\":{\"messages\":{\"type\":\"array\",\"items\":" + EventOutputSchema +
        "},\"next_cursor\":{\"type\":[\"string\",\"null\"]},\"incomplete\":{\"type\":\"boolean\"}}," +
        "\"required\":[\"messages\",\"next_cursor\",\"incomplete\"],\"additionalProperties\":false}";
    private readonly ConcurrentDictionary<string, Cursor> _cursors = new(StringComparer.Ordinal);
    private ModuleState _state = ModuleState.Stopped;
    private DateTimeOffset? _lastSuccessAt;

    public ModuleDescriptor Descriptor { get; } = new(ModuleId, 1,
        "Read selected rooms from a corporate Matrix account.", []);
    public ImmutableArray<ToolDescriptor> Tools { get; } =
    [
        new(StatusTool, """{"type":"object","properties":{},"additionalProperties":false}""",
            """{"type":"object","properties":{"state":{"type":"string"},"error_code":{"type":"string"},"user_id":{"type":["string","null"]},"homeserver":{"type":["string","null"]},"device_id":{"type":["string","null"]},"last_success_at":{"type":["string","null"]}},"required":["state","error_code","user_id","homeserver","device_id","last_success_at"],"additionalProperties":false}""",
            ToolAccess.Read, "Get safe Matrix connection status."),
        new(ListRoomsTool,
            """{"type":"object","properties":{"limit":{"type":"integer","minimum":1,"maximum":100},"cursor":{"type":["string","null"]}},"additionalProperties":false}""",
            """{"type":"object","properties":{"rooms":{"type":"array","items":{"type":"object","properties":{"room_id":{"type":"string"},"name":{"type":"string"},"encrypted":{"type":"boolean"}},"required":["room_id","name","encrypted"],"additionalProperties":false}},"next_cursor":{"type":["string","null"]}},"required":["rooms","next_cursor"],"additionalProperties":false}""",
            ToolAccess.Read, "List allowed joined Matrix rooms."),
        new(HistoryTool,
            """{"type":"object","properties":{"room_id":{"type":"string"},"limit":{"type":"integer","minimum":1,"maximum":100},"cursor":{"type":["string","null"]},"direction":{"type":"string","enum":["backward"]}},"required":["room_id"],"additionalProperties":false}""",
            HistoryOutputSchema,
            ToolAccess.Read, "Read backward through one allowed Matrix room."),
        new(GetEventTool,
            """{"type":"object","properties":{"room_id":{"type":"string"},"event_id":{"type":"string"}},"required":["room_id","event_id"],"additionalProperties":false}""",
            EventOutputSchema,
            ToolAccess.Read, "Get one safe event from an allowed Matrix room.")
    ];

    public Task InitializeAsync(CancellationToken cancellationToken) { cancellationToken.ThrowIfCancellationRequested(); return Task.CompletedTask; }
    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _state = client.Credentials is null ? ModuleState.NeedsAuth : ModuleState.Ready;
        return Task.CompletedTask;
    }
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _state = ModuleState.Stopped;
        _cursors.Clear();
        return Task.CompletedTask;
    }
    public ModuleStatus GetStatus() => new(_state);
    public bool ValidateArguments(string toolName, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in arguments.EnumerateObject()) if (!names.Add(property.Name)) return false;
        if (toolName == StatusTool) return names.Count == 0;
        if (toolName == ListRoomsTool)
            return names.All(name => name is "limit" or "cursor") && ValidLimit(arguments) && ValidCursor(arguments);
        if (toolName == HistoryTool)
            return names.All(name => name is "room_id" or "limit" or "cursor" or "direction") &&
                ValidRoom(arguments) && ValidLimit(arguments) && ValidCursor(arguments) &&
                (!arguments.TryGetProperty("direction", out var direction) ||
                 direction.ValueKind == JsonValueKind.String && direction.GetString() == "backward");
        return toolName == GetEventTool && names.SetEquals(["room_id", "event_id"]) &&
            ValidRoom(arguments) && arguments.TryGetProperty("event_id", out var eventId) &&
            eventId.ValueKind == JsonValueKind.String && eventId.GetString() is { Length: > 1 and <= 255 } id &&
            id.StartsWith('$') && !id.Any(char.IsControl);
    }

    public async Task<ModuleResult> ExecuteAsync(string toolName, JsonElement arguments, ModuleExecutionContext context)
    {
        if (!ValidateArguments(toolName, arguments)) return ModuleResult.InvalidArguments();
        if (_state == ModuleState.Stopped) return ModuleResult.Failure(ToolErrorCode.MODULE_UNAVAILABLE);
        ElementCredentials? credential;
        try { credential = client.Credentials; }
        catch (Exception) { return ModuleResult.Failure(ToolErrorCode.MODULE_UNAVAILABLE); }
        if (toolName == StatusTool)
        {
            var state = credential is null ? "needs_auth" : "connected";
            var errorCode = "";
            if (credential is not null)
            {
                try
                {
                    if (!await client.VerifyAsync(context.CancellationToken).ConfigureAwait(false))
                        state = "needs_auth";
                    else _lastSuccessAt = DateTimeOffset.UtcNow;
                }
                catch (ElementApiException ex) when (ex.Status == HttpStatusCode.Unauthorized)
                { state = "needs_auth"; errorCode = "AUTH_REQUIRED"; }
                catch (Exception) { state = "disconnected"; errorCode = "UPSTREAM_UNAVAILABLE"; }
            }
            return ModuleResult.Success(JsonSerializer.SerializeToElement(new
            {
                state,
                error_code = errorCode,
                user_id = credential?.UserId,
                homeserver = credential?.Homeserver,
                device_id = credential?.DeviceId,
                last_success_at = _lastSuccessAt
            }));
        }
        if (credential is null) return ModuleResult.Failure(ToolErrorCode.AUTH_REQUIRED);
        var policy = configuration();
        if (policy.ElementIdentity != credential.Identity) return ModuleResult.Failure(ToolErrorCode.FORBIDDEN);
        try
        {
            if (toolName == ListRoomsTool)
            {
                var limit = ReadLimit(arguments, context.Limits.PageSize, context.Limits.MaxPageSize);
                if (limit < 1) return ModuleResult.InvalidArguments();
                var cursor = ReadCursor(arguments);
                IReadOnlyList<ElementRoom> rooms;
                var index = 0;
                if (cursor is null)
                {
                    rooms = (await client.ListRoomsAsync(context.CancellationToken).ConfigureAwait(false))
                        .Where(room => Allowed(policy, room.RoomId)).ToArray();
                }
                else
                {
                    if (!TryCursor(cursor, credential.Identity, context.ClientId, null, limit, out var saved) ||
                        saved.Rooms is null) return ModuleResult.Failure(ToolErrorCode.FORBIDDEN);
                    var joinedIds = (await client.ListRoomsAsync(context.CancellationToken).ConfigureAwait(false))
                        .Select(room => room.RoomId).ToHashSet(StringComparer.Ordinal);
                    rooms = saved.Rooms.Where(room => Allowed(policy, room.RoomId) &&
                        joinedIds.Contains(room.RoomId)).ToArray();
                    index = saved.Index;
                }
                var page = rooms.Skip(index).Take(limit).ToArray();
                var next = index + page.Length < rooms.Count
                    ? SaveCursor(new(credential.Identity, context.ClientId, null, null, rooms, index + page.Length, limit,
                        DateTimeOffset.UtcNow.AddMinutes(15))) : null;
                if (!SameAccount(credential) || page.Any(room => !Allowed(configuration(), room.RoomId)))
                    return ModuleResult.Failure(ToolErrorCode.FORBIDDEN);
                _lastSuccessAt = DateTimeOffset.UtcNow;
                return ModuleResult.Success(JsonSerializer.SerializeToElement(new
                {
                    rooms = page.Select(room => new { room_id = room.RoomId, name = room.Name,
                        encrypted = room.Encrypted }),
                    next_cursor = next
                }));
            }

            var roomId = arguments.GetProperty("room_id").GetString()!;
            if (!Allowed(policy, roomId)) return ModuleResult.Failure(ToolErrorCode.FORBIDDEN);
            var joined = (await client.ListRoomsAsync(context.CancellationToken).ConfigureAwait(false))
                .FirstOrDefault(room => room.RoomId == roomId);
            if (joined is null) return ModuleResult.Failure(ToolErrorCode.FORBIDDEN);
            if (joined.Encrypted) return ModuleResult.Failure(ToolErrorCode.ENCRYPTED_UNAVAILABLE);
            if (toolName == GetEventTool)
            {
                var raw = await client.GetEventAsync(roomId, arguments.GetProperty("event_id").GetString()!,
                    context.CancellationToken).ConfigureAwait(false);
                if (!EventInRoom(raw, roomId) || !await StillAllowedAsync(credential, roomId,
                    context.CancellationToken).ConfigureAwait(false))
                    return ModuleResult.Failure(ToolErrorCode.FORBIDDEN);
                _lastSuccessAt = DateTimeOffset.UtcNow;
                return ModuleResult.Success(JsonSerializer.SerializeToElement(Project(raw)));
            }
            var pageLimit = ReadLimit(arguments, context.Limits.PageSize, context.Limits.MaxPageSize);
            if (pageLimit < 1) return ModuleResult.InvalidArguments();
            var inputCursor = ReadCursor(arguments);
            string? from = null;
            if (inputCursor is not null)
            {
                if (!TryCursor(inputCursor, credential.Identity, context.ClientId, roomId, pageLimit, out var saved) ||
                    saved.ServerToken is null) return ModuleResult.Failure(ToolErrorCode.FORBIDDEN);
                from = saved.ServerToken;
            }
            var history = await client.GetHistoryAsync(roomId, from, pageLimit, context.CancellationToken)
                .ConfigureAwait(false);
            var messages = new List<object>();
            var incomplete = false;
            foreach (var item in history.GetProperty("chunk").EnumerateArray())
            {
                if (!EventInRoom(item, roomId)) return ModuleResult.Failure(ToolErrorCode.FORBIDDEN);
                if (item.TryGetProperty("type", out var kind) && kind.GetString() == "m.room.message")
                    messages.Add(Project(item));
                else incomplete = true;
            }
            if (!await StillAllowedAsync(credential, roomId, context.CancellationToken).ConfigureAwait(false))
                return ModuleResult.Failure(ToolErrorCode.FORBIDDEN);
            var end = history.TryGetProperty("end", out var endValue) ? endValue.GetString() : null;
            var nextCursor = end is not null && end != from
                ? SaveCursor(new(credential.Identity, context.ClientId, roomId, end, null, 0, pageLimit,
                    DateTimeOffset.UtcNow.AddMinutes(15))) : null;
            _lastSuccessAt = DateTimeOffset.UtcNow;
            return ModuleResult.Success(JsonSerializer.SerializeToElement(new
            {
                messages,
                next_cursor = nextCursor,
                incomplete
            }));
        }
        catch (ElementApiException ex) when (ex.Status == HttpStatusCode.Unauthorized)
        { _state = ModuleState.NeedsAuth; return ModuleResult.Failure(ToolErrorCode.AUTH_REQUIRED); }
        catch (ElementApiException ex) when (ex.Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        { return ModuleResult.Failure(ToolErrorCode.FORBIDDEN); }
        catch (ElementApiException ex) when ((int)ex.Status == 429)
        { return ModuleResult.Failure(ToolErrorCode.RATE_LIMITED, true); }
        catch (OperationCanceledException)
        { return ModuleResult.Failure(context.CancellationToken.IsCancellationRequested ? ToolErrorCode.CANCELLED : ToolErrorCode.TIMEOUT); }
        catch (Exception) { return ModuleResult.Failure(ToolErrorCode.UPSTREAM_UNAVAILABLE, true); }
    }

    private static object Project(JsonElement item)
    {
        var type = item.GetProperty("type").GetString() ?? "";
        var content = item.TryGetProperty("content", out var value) ? value : default;
        var redacted = item.TryGetProperty("unsigned", out var unsigned) &&
            unsigned.TryGetProperty("redacted_because", out _);
        var edit = content.ValueKind == JsonValueKind.Object &&
            content.TryGetProperty("m.relates_to", out var relates) &&
            relates.ValueKind == JsonValueKind.Object && relates.TryGetProperty("rel_type", out var relationType) &&
            relationType.GetString() == "m.replace";
        JsonElement newerEdit = default;
        var hasNewerEdit = item.TryGetProperty("unsigned", out var extras) &&
            extras.TryGetProperty("m.relations", out var relations) &&
            relations.TryGetProperty("m.replace", out newerEdit);
        JsonElement replacement = default;
        var editHasNewContent = edit && content.TryGetProperty("m.new_content", out replacement);
        var display = editHasNewContent
            ? replacement : content;
        JsonElement currentContent = default;
        var validNewerEdit = hasNewerEdit && newerEdit.ValueKind == JsonValueKind.Object &&
            newerEdit.TryGetProperty("sender", out var newerSender) &&
            item.TryGetProperty("sender", out var originalSender) &&
            newerSender.ValueKind == JsonValueKind.String && originalSender.ValueKind == JsonValueKind.String &&
            newerSender.GetString() == originalSender.GetString() &&
            newerEdit.TryGetProperty("room_id", out var newerRoom) &&
            item.TryGetProperty("room_id", out var originalRoom) &&
            newerRoom.ValueKind == JsonValueKind.String && originalRoom.ValueKind == JsonValueKind.String &&
            newerRoom.GetString() == originalRoom.GetString() &&
            newerEdit.TryGetProperty("content", out var newerContent) &&
            newerContent.ValueKind == JsonValueKind.Object &&
            newerContent.TryGetProperty("m.relates_to", out var newerRelation) &&
            newerRelation.ValueKind == JsonValueKind.Object &&
            newerRelation.TryGetProperty("rel_type", out var newerRelationType) &&
            newerRelationType.ValueKind == JsonValueKind.String &&
            newerRelationType.GetString() == "m.replace" &&
            newerRelation.TryGetProperty("event_id", out var originalId) &&
            originalId.ValueKind == JsonValueKind.String &&
            originalId.GetString() == item.GetProperty("event_id").GetString() &&
            newerContent.TryGetProperty("m.new_content", out currentContent);
        if (validNewerEdit) display = currentContent;
        var plainText = !redacted && (!edit || editHasNewContent) &&
            (!hasNewerEdit || validNewerEdit) && type == "m.room.message" &&
            display.ValueKind == JsonValueKind.Object && display.TryGetProperty("msgtype", out var msgtype) &&
            msgtype.GetString() == "m.text" && display.TryGetProperty("body", out _);
        var text = plainText ? display.GetProperty("body").GetString() ?? "" : "";
        var safeMsgtype = !redacted && display.ValueKind == JsonValueKind.Object &&
            display.TryGetProperty("msgtype", out var rawMsgtype) &&
            rawMsgtype.ValueKind == JsonValueKind.String && rawMsgtype.GetString() is { Length: > 0 and <= 64 } textType &&
            !textType.Any(char.IsControl) ? textType : null;
        var timestamp = item.TryGetProperty("origin_server_ts", out var stamp) && stamp.TryGetInt64(out var ms)
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("O") : "";
        return new
        {
            event_id = item.GetProperty("event_id").GetString() ?? "",
            sender_id = item.TryGetProperty("sender", out var sender) ? sender.GetString() ?? "" : "",
            date = timestamp,
            type,
            msgtype = safeMsgtype,
            text,
            redacted,
            edited = edit || hasNewerEdit,
            unsupported = !plainText && !redacted
        };
    }
    private static bool EventInRoom(JsonElement item, string roomId) =>
        item.TryGetProperty("room_id", out var room) && room.ValueKind == JsonValueKind.String &&
        room.GetString() == roomId;
    private static bool Allowed(AppConfiguration configuration, string roomId) =>
        configuration.ElementReadAllowlist.Any(item => item.RoomId == roomId);
    private bool SameAccount(ElementCredentials expected) =>
        client.Credentials?.Identity == expected.Identity && configuration().ElementIdentity == expected.Identity;
    private async Task<bool> StillAllowedAsync(ElementCredentials expected, string roomId, CancellationToken token) =>
        SameAccount(expected) && Allowed(configuration(), roomId) &&
        (await client.ListRoomsAsync(token).ConfigureAwait(false)).Any(room => room.RoomId == roomId) &&
        SameAccount(expected) && Allowed(configuration(), roomId);
    private static bool ValidRoom(JsonElement args) => args.TryGetProperty("room_id", out var room) &&
        room.ValueKind == JsonValueKind.String && room.GetString() is { Length: > 2 and <= 255 } id &&
        id.StartsWith('!') && id.IndexOf(':') >= 2 && id.LastIndexOf(':') < id.Length - 1 &&
        !id.Any(char.IsWhiteSpace);
    private static bool ValidLimit(JsonElement args) => !args.TryGetProperty("limit", out var limit) ||
        limit.ValueKind == JsonValueKind.Number && limit.TryGetInt32(out var count) && count is >= 1 and <= 100;
    private static bool ValidCursor(JsonElement args) => !args.TryGetProperty("cursor", out var cursor) ||
        cursor.ValueKind == JsonValueKind.Null || cursor.ValueKind == JsonValueKind.String &&
        Guid.TryParseExact(cursor.GetString(), "N", out _);
    private static string? ReadCursor(JsonElement args) => args.TryGetProperty("cursor", out var cursor) &&
        cursor.ValueKind == JsonValueKind.String ? cursor.GetString() : null;
    private static int ReadLimit(JsonElement args, int defaultLimit, int max) =>
        args.TryGetProperty("limit", out var value) ? value.GetInt32() <= max ? value.GetInt32() : -1 : defaultLimit;
    private bool TryCursor(string token, string identity, string clientId, string? roomId,
        int limit, out Cursor cursor)
    {
        if (_cursors.TryGetValue(token, out cursor!) && cursor.Identity == identity &&
            cursor.ClientId == clientId && cursor.RoomId == roomId && cursor.Limit == limit &&
            cursor.ExpiresAt > DateTimeOffset.UtcNow)
            return true;
        cursor = null!;
        return false;
    }
    private string SaveCursor(Cursor cursor)
    {
        if (_cursors.Count > 256)
            foreach (var key in _cursors.Keys.Take(_cursors.Count - 256).ToArray()) _cursors.TryRemove(key, out _);
        var token = Guid.NewGuid().ToString("N");
        _cursors[token] = cursor;
        return token;
    }
    private sealed record Cursor(string Identity, string ClientId, string? RoomId, string? ServerToken,
        IReadOnlyList<ElementRoom>? Rooms, int Index, int Limit, DateTimeOffset ExpiresAt);
    public ValueTask DisposeAsync() { client.Dispose(); return ValueTask.CompletedTask; }
}
