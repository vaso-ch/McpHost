using System.Text.Json;
using System.Text.RegularExpressions;
using McpHost.Contracts.Modules;
using McpHost.Core.Settings;

namespace McpHost.Core.Modules;

public sealed partial class VideoModule
{
    private sealed record Source(string SourceId, string Camera, string Root, string Relative, string RootHash);
    private sealed record Project(string ProjectId, string Owner, Source[] Sources);
    private static readonly HashSet<string> Formats = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mov", ".mkv", ".m4v", ".avi", ".webm", ".mts", ".m2ts" };
    private static string VersionOf(string path)
    {
        var f = new FileInfo(path);
        return $"{f.Length}-{f.LastWriteTimeUtc.Ticks}";
    }
    private static string Safe(string path)
    {
        var full = Path.GetFullPath(path);
        for (var dir = new DirectoryInfo(full); dir != null; dir = dir.Parent)
            StorePermissions.RejectLink(dir.FullName);
        return full;
    }
    private static bool Inside(string root, string path) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(
            Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private string Imports(string group) => Safe(Path.Combine(home, "imports-" + Hash(group)));
    private string Root(string group, string id) => id == "imports" ? Imports(group) :
        Safe(config.Roots.SingleOrDefault(r => r.Id == id)?.Path ?? throw new Problem("unknown_root"));
    private string Resolve(string group, string id, string relative, bool file = false)
    {
        var root = Root(group, id);
        if (relative.Length > 0 && (Path.IsPathRooted(relative) || relative.Split('/','\\').Any(part =>
            part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            Regex.IsMatch(part, @"^(CON|PRN|NUL|AUX|COM\d|LPT\d)(\.|$)", RegexOptions.IgnoreCase))))
            throw new Problem("invalid_relative_path");
        var path = Safe(Path.Combine(root, relative));
        if (!Inside(root, path) || id != "imports" && Inside(ToolStorageService.ResolveRoot(settings), path))
            throw new Problem("outside_root");
        if (file && (!Formats.Contains(Path.GetExtension(path)) || !File.Exists(path))) throw new Problem("source_unavailable");
        return path;
    }
    private string PathFor(Project p, Source s)
    {
        if (Hash(Root(p.Owner, s.Root)) != s.RootHash) throw new Problem("root_changed");
        return Resolve(p.Owner, s.Root, s.Relative, true);
    }
    private static Source Find(Project p, string id) => p.Sources.SingleOrDefault(s => s.SourceId == id) ?? throw new Problem("unknown_source");
    private string Data(string name) => Safe(Path.Combine(home, name));
    private static string Id(string id) => Regex.IsMatch(id, @"\A[0-9a-fA-F]{24,32}\z") ? id : throw new Problem("invalid_id");
    private static T Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllBytes(Safe(path)), Json) ?? throw new Problem("invalid_cache");
    private static void Save<T>(string path, T value, bool replace = true)
    {
        var tmp = Safe(path) + "." + NewId() + ".tmp";
        try
        {
            using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
                JsonSerializer.Serialize(f, value, Json);
            File.Move(tmp, path, replace);
        }
        finally { File.Delete(tmp); }
    }
    private object Sources(string group, JsonElement a)
    {
        var id = a.S("root_id");
        if (id == "") return Page(config.Roots.Select(r => new { root_id = r.Id, available = Directory.Exists(r.Path) })
            .Append(new { root_id = "imports", available = Directory.Exists(Imports(group)) }), a);
        var dir = Resolve(group, id, a.S("folder"));
        return Page(Entries(dir, false, id == "imports")
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).Select(path => new
            {
                relative = Path.GetRelativePath(Root(group,id), path),
                kind = Directory.Exists(path) ? "folder" : "video"
            }), a);
    }
    private IEnumerable<string> Entries(string dir, bool recurse, bool imports)
    {
        foreach (var item in Directory.EnumerateFileSystemEntries(dir, "*", new EnumerationOptions
            { AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System, IgnoreInaccessible = true }))
        {
            if (!imports && Inside(ToolStorageService.ResolveRoot(settings), item)) continue;
            if (Directory.Exists(item))
            {
                if (!recurse) yield return item;
                else foreach (var file in Entries(item, true, imports)) yield return file;
            }
            else if (Formats.Contains(Path.GetExtension(item))) yield return item;
        }
    }
    private Project Open(string group, JsonElement a)
    {
        var id = a.S("project_id");
        if (id == "" && a.S("selection_id") is { Length: > 0 } sel)
            id = Read<Selection>(Data("selection-" + Id(sel) + ".json")).ProjectId;
        var file = Data("project-" + Id(id) + ".json");
        if (!File.Exists(file)) throw new Problem("unknown_project");
        var project = Read<Project>(file);
        if (project.Owner != group || project.Sources.Any(s => Hash(Root(group,s.Root)) != s.RootHash))
            throw new Problem("unknown_project");
        return project;
    }
    private async Task<ModuleResult> Projects(string group, JsonElement a, CancellationToken ct)
    {
        Project? p;
        switch (a.S("action","info"))
        {
            case "list":
                return Ok(Page(Directory.GetFiles(home, "project-*.json").Order().Select(Read<Project>)
                    .Where(p => p.Owner == group).Select(p => new { p.ProjectId, count = p.Sources.Length }), a));
            case "create":
                var sources = new List<Source>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int index = 0;
                foreach (var spec in a.Get("sources").EnumerateArray())
                {
                    var id = spec.S("root_id");
                    var camera = spec.S("camera", index < 26 ? ((char)('A'+index)).ToString() : $"C{index}");
                    if (!Regex.IsMatch(camera, @"\A[\p{L}\d _-]{1,24}\z")) throw new Problem("invalid_camera");
                    index++;
                    var path = Resolve(group,id,spec.S("folder"));
                    var root = Root(group,id);
                    foreach (var f in Directory.Exists(path) ? Entries(path,true,id == "imports").Order().AsEnumerable() : [path])
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!seen.Add(f)) continue;
                        var rel = Path.GetRelativePath(root,f);
                        Resolve(group,id,rel,true);
                        sources.Add(new(Hash($"{id}/{rel.ToUpperInvariant()}"),camera,id,rel,Hash(root)));
                        if (sources.Count > 5000) throw new Problem("too_many_sources");
                    }
                }
                if (sources.Count == 0) throw new Problem("no_video_files");
                p = new(NewId(),group,[.. sources]);
                Save(Data($"project-{p.ProjectId}.json"), p, false);
                break;
            case "info": p = a.S("project_id") == "" ? null : Open(group,a); break;
            default: return Error("video_project — в action укажите list, info или create.");
        }
        var tools = await Diagnostics(ct);
        var ai = a.S("action") == "create" ? null : await ModelStatus(a.B("probe_models"), ct);
        return Ok(new { project_id = p?.ProjectId, total = p?.Sources.Length, tools, lemonade = ai,
            budget = p == null ? null : BudgetInfo(p), sources = p == null ? null :
                Page(p.Sources.Select(s => new { s.SourceId, s.Camera, name = Path.GetFileName(s.Relative),
                    media = Capabilities(p,s) }),a) });
    }
    private async Task<object> Copy(string group, JsonElement a, CancellationToken ct)
    {
        var path = Resolve(group, a.S("root_id"), a.S("file"), true);
        var target = Imports(group);
        Directory.CreateDirectory(target);
        var name = NewId() + Path.GetExtension(path);
        var tmp = Safe(Path.Combine(target,name+".part"));
        await using var src = File.OpenRead(path);
        CheckSpace(src.Length);
        try
        {
            await using (var dest = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
                await src.CopyToAsync(dest,ct);
            if (new FileInfo(tmp).Length != src.Length) throw new Problem("copy_incomplete");
            ct.ThrowIfCancellationRequested();
            File.Move(tmp, Safe(Path.Combine(target,name)));
            return new { root_id = "imports", file = name, bytes = src.Length };
        }
        finally { File.Delete(tmp); }
    }
}
