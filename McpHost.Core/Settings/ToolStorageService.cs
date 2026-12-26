using System.Text.Json;
using System.Text.RegularExpressions;
using McpHost.Contracts.Modules;

namespace McpHost.Core.Settings;

public sealed record ToolStorageUsage(string Tool, string Folder, long PermanentBytes, long TemporaryBytes);
public sealed record ToolStorageSnapshot(string RootPath, bool Available, ToolStorageUsage[] Tools);

/// <summary>Creates one private permanent/temporary pair for each registered tool.</summary>
public sealed class ToolStorageService
{
    private readonly SettingsService _settings;
    private readonly Dictionary<string, string> _folders;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public ToolStorageService(SettingsService settings, IEnumerable<ToolDescriptor> tools)
    {
        _settings = settings;
        _folders = tools.ToDictionary(tool => tool.Name,
            tool => tool.StorageFolderName ?? tool.Name, StringComparer.Ordinal);
    }

    public static string ResolveRoot(SettingsService settings)
    {
        var configured = settings.Current.Configuration.Storage.RootPath;
        var basis = settings.StorageDirectory ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "McpHost");
        return Path.GetFullPath(configured.Length == 0 ? Path.Combine(basis, "tool-storage") : configured);
    }

    public bool EnsureAll()
    {
        try
        {
            var root = ResolveRoot(_settings);
            StorePermissions.PrepareDirectory(root);
            foreach (var folder in _folders.Values)
                Ensure(root, folder);
            var catalog = Path.Combine(root, "catalog.json");
            var temporary = Path.Combine(root, "catalog-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(_folders, Json));
                StorePermissions.ProtectFile(temporary);
                StorePermissions.RejectLink(catalog);
                File.Move(temporary, catalog, true);
                StorePermissions.ProtectFile(catalog);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            return true;
        }
        catch (Exception) { return false; }
    }

    public ToolStoragePaths? ForTool(string tool)
    {
        if (!_folders.TryGetValue(tool, out var folder)) return null;
        try
        {
            var root = ResolveRoot(_settings);
            StorePermissions.PrepareDirectory(root);
            return Ensure(root, folder);
        }
        catch (Exception) { return null; }
    }

    private static ToolStoragePaths Ensure(string root, string folder)
    {
        var path = Path.Combine(root, folder);
        var permanent = Path.Combine(path, "permanent");
        var temporary = Path.Combine(path, "temporary");
        StorePermissions.PrepareDirectory(path);
        StorePermissions.PrepareDirectory(permanent);
        StorePermissions.PrepareDirectory(temporary);
        return new(permanent, temporary);
    }

    public static ToolStorageSnapshot ReadSummary(SettingsService settings)
    {
        string root;
        try { root = ResolveRoot(settings); }
        catch (Exception) { return new("", false, []); }
        if (!Directory.Exists(root)) return new(root, true, []);
        try
        {
            StorePermissions.RejectLink(root);
            var catalog = Path.Combine(root, "catalog.json");
            Dictionary<string, string> known = [];
            if (File.Exists(catalog))
            {
                StorePermissions.RejectLink(catalog);
                try
                {
                    known = (JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(catalog), Json) ?? [])
                        .Where(pair => ValidFolder(pair.Key) && ValidFolder(pair.Value))
                        .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                }
                catch (JsonException) { }
            }
            var folders = Directory.EnumerateDirectories(root)
                .Where(path => !(File.GetAttributes(path) & FileAttributes.ReparsePoint).HasFlag(FileAttributes.ReparsePoint))
                .Select(Path.GetFileName).Where(name => ValidFolder(name))
                .Cast<string>().ToHashSet(StringComparer.Ordinal);
            folders.UnionWith(known.Values);
            var tools = folders.OrderBy(name => name, StringComparer.Ordinal)
                .Select(folder => new ToolStorageUsage(
                    known.FirstOrDefault(pair => pair.Value == folder).Key ?? folder, folder,
                    Measure(Path.Combine(root, folder, "permanent")),
                    Measure(Path.Combine(root, folder, "temporary")))).ToArray();
            return new(root, true, tools);
        }
        catch (Exception) { return new(root, false, []); }
    }

    private static long Measure(string path)
    {
        if (!Directory.Exists(path)) return 0;
        long total = 0;
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.TryPop(out var current))
        {
            StorePermissions.RejectLink(current);
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                else total = checked(total + new FileInfo(entry).Length);
            }
        }
        return total;
    }

    private static bool ValidFolder(string? name) => name is not null &&
        Regex.IsMatch(name, "^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$", RegexOptions.CultureInvariant) &&
        name is not "." and not "..";
}
