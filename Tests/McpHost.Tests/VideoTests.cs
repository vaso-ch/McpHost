using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using McpHost.Contracts.Modules;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using McpHost.Core.Telegram;
using Xunit;
using Xunit.Abstractions;

namespace McpHost.Tests;

public sealed partial class VideoTests(ITestOutputHelper output) : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("McpHost-Video-").FullName;
    private readonly ApiKey parent = Key("parent"), child = Key("child"), other = Key("other");
    private readonly ApiKey statusKey = SettingsService.GenerateKey(KeyRole.Client, "status", [new("telegram_user", Operation.Read)]);
    private static ApiKey Key(string client) => SettingsService.GenerateKey(KeyRole.Client, client,
        [new("video", Operation.Read), new("video", Operation.Write)]);
    private SettingsService settings = null!;
    private VideoModule module = null!;
    private ModuleRegistry registry = null!;
    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
    private string Home => Path.Combine(root, "tool-storage", "video");
    public void Dispose()
    {
        if (Path.GetFileName(root).StartsWith("McpHost-Video-") && Path.GetDirectoryName(root) ==
            Path.TrimEndingDirectorySeparator(Path.GetTempPath())) Directory.Delete(root, true);
    }
    private async Task<ModuleRegistry> Start(int budget = 12, HttpMessageHandler? handler = null, bool missing = false, string asr = "", string vision = "",
        VideoSettings? pilot = null, Action<Process,bool>? observer = null, IAgentTriggerAdapter? hook = null,
        Func<VideoModule.SendRequest,CancellationToken,Task<bool>>? confirm=null, Func<string,long,Stream,CancellationToken,Task<int>>? upload=null)
    {
        settings = new SettingsService(new SettingsStore(root));
        var options = pilot ?? new VideoSettings
        {
            Roots = [new("card", Folder("Карта 1")), new("B", Folder("Карта 2"))],
            Groups = ImmutableDictionary<string, string>.Empty.Add("parent", "shared").Add("child", "shared"),
            ImageLimit = budget,
            AsrModel = handler == null ? asr : "test",
            VisionModel = vision,
            BinDirectory = missing ? Folder("missing") : ""
        };
        Assert.True(settings.SaveAndApply(new AppSettings
        {
            Keys = [confirm==null ? parent : parent with { Scopes=parent.Scopes.Add(new("telegram_bot",Operation.Write)) }, child, other, statusKey],
            Configuration = new() { Modules = new() { Video = true, WriteEnabled = true, Demo = true, TelegramUser = true, TelegramBot=confirm!=null }, Video = options,
                TelegramBot=confirm==null ? new() : new() { OwnerUserIds=[12345], NotifyChatId=23456,
                    DefaultTalkTarget="test", RelayAgentId="test", DecisionHandlerAgentId="test",
                    Agents=[new() {Id="test",Name="Test"}] } }
        }).Success);
        module = new VideoModule(settings) { ModelHandler = handler, ObserveMediaProcess = observer, CompletionHook = hook, ConfirmSend=confirm,
            BotGate=new TelegramApiGate(), UploadOverride=upload };
        var telegram = new TelegramSessionManager(new TelegramStore(Folder("synthetic")));
        registry = new ModuleRegistry(settings, [new(module,f => f.Video),new(new DemoReadModule(),f => f.Demo),
            new(new TelegramUserModule(telegram,()=>[],manageConnection:false),f => f.TelegramUser)]);
        await registry.InitializeAsync();
        return registry;
    }
    [Fact]
    public async Task Model_diagnostics_for_local_server()
    {
        // Set only for an explicit smoke test with an already installed model. Default CI uses a handler.
        string model = Environment.GetEnvironmentVariable("MCPHOST_VIDEO_LIVE_ASR") ?? "";
        using var mock = model == "" ? new Mock() : null;
        await using var host = await Start(handler: mock, asr: model);
        if (model!="")
        {
            var installed=await VideoModule.InstalledModels(settings.Current.Configuration.Video,default);
            Assert.Contains(model,installed.Speech);
            output.WriteLine($"Installed ASR={installed.Speech.Length} Vision={installed.Vision.Length}");
        }
        var result = (await Call("project", new { action = "info", probe_models = true })).Get("lemonade");
        output.WriteLine(result.ToString());
        Assert.Equal("responded", result.S("asr"));
        Assert.Equal("segments", result.S("timestamps"));
    }
    [Theory]
    [InlineData(401, "lemonade_unauthorized")]
    [InlineData(404, "lemonade_not_found")]
    [InlineData(507, "out_of_memory")]
    [InlineData(408, "lemonade_timeout")]
    [InlineData(0, "lemonade_unavailable")]
    [InlineData(200, "missing_model")]
    public async Task Lemonade_errors(int status, string expected)
    {
        using var handler = new ErrorHandler(status);
        await using var host = await Start(handler: handler);
        var result = (await Call("project", new { action = "info", probe_models = true })).Get("lemonade");
        Assert.Equal(expected, result.S(status == 200 ? "asr" : "server"));
    }
    private sealed class ErrorHandler(int status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            status == 0 ? throw new HttpRequestException() : Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            { Content = new StringContent("""{"data":[{"id":"test","downloaded":false}]}""") });
    }
    [Fact]
    public async Task Vision_cache_and_local_budget_with_static_frames()
    {
        using var handler = new VisionMock();
        await using var host = await Start(handler: handler, vision: "local");
        await TimedTrack(true);
        var project_id = (await Create()).S("project_id");
        await Job("scan", new { project_id, profile = "auto" });
        Assert.Equal(0, handler.Calls);
        var plan = new { project_id, profile = "speech+vision", speech = false };
        await Job("scan", plan);
        await Job("scan", plan);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(1, (await Call("find", new { project_id, text = "панорама" })).Get("matches").N("count"));
        Assert.Equal(12, (await Call("project", new { project_id })).Get("budget").N("remaining"));
    }
    private sealed class VisionMock : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string json = """{"data":[{"id":"local","downloaded":true}]}""";
            if (request.Method == HttpMethod.Post)
            {
                Calls++;
                Assert.Equal("/v1/chat/completions", request.RequestUri!.AbsolutePath);
                var parts = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct)).Get("messages")[0].Get("content");
                Assert.StartsWith("data:image/jpeg;base64,", parts[1].Get("image_url").S("url"));
                var id = parts[0].S("text").Split('\'')[1];
                string content = JsonSerializer.Serialize(new { id, tags = new[] { "панорама" } });
                json = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } });
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }
    private Task<ExecutionResult> Run(string name, object a, ApiKey? key = null) =>
        registry.ExecuteAsync("video_" + name, JsonSerializer.Serialize(a), registry.Authenticate((key ?? parent).Secret.Reveal()));
    private async Task<JsonElement> Call(string name, object a, ApiKey? key = null)
    {
        var r = await Run(name, a, key);
        Assert.False(r.IsError, name + " " + r.Error?.Reason + " " + r.Error?.Code + " " + r.ProtocolError?.Code);
        return r.Data!.Value;
    }
    private async Task<JsonElement> Finish(string id, ApiKey? key = null, string expected = "done")
    {
        for (int i = 0; i < 1200; i++)
        {
            var j = await Call("job", new { job_id = id }, key);
            if (j.S("phase") is "failed" or "cancelled" or "done" or "partial")
            {
                Assert.True(j.S("phase") == expected, j.ToString());
                return j;
            }
            await Task.Delay(100);
        }
        throw new TimeoutException();
    }
    private async Task<JsonElement> Job(string name, object a, ApiKey? key = null) =>
        await Finish((await Call(name, a, key)).S("job_id"), key);
    private async Task<JsonElement> LocalSheet(string name, object args)
    {
        var call = await Call(name, args);
        if (call.S("job_id") == "") return call;
        await Finish(call.S("job_id"));
        return await Call("job", new { job_id = call.S("job_id"), action = "result" });
    }
    private Task<JsonElement> Create() => Call("project", new { action = "create", sources = new[] { new { root_id = "card" }, new { root_id = "B" } } });
    private static async Task<string> Cli(string tool, params string[] args)
    {
        var start = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var proc = Process.Start(start)!;
        var log = proc.StandardError.ReadToEndAsync();
        var text = proc.StandardOutput.ReadToEndAsync();
        await proc.WaitForExitAsync();
        Assert.True(proc.ExitCode == 0, await log);
        return await text;
    }
    private async Task<string> Clip(string folder, bool audio, string name = "GX010001.MP4", int seconds = 3, bool vfr = false)
    {
        var path = Path.Combine(Folder(folder), name);
        string font = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf").Replace('\\', '/').Replace(":", @"\:");
        var args = new List<string> {"-v","error","-f","lavfi","-i",
            audio ? "testsrc2=size=320x180:rate=50" : "testsrc=size=256x224:rate=30000/1001"};
        if (audio) args.AddRange(["-f", "lavfi", "-i", "sine=frequency=523:sample_rate=48000", "-c:a", "aac"]);
        args.AddRange(["-vf",(vfr ? @"select='if(lt(t,1),1,mod(n,2))'," : "")+
            $"drawtext=fontfile='{font}':text='%{{n}} %{{pts}}':fontcolor=white:box=1:fontsize=18",
            "-fps_mode","vfr","-t",seconds.ToString(),"-pix_fmt","yuv420p","-c:v","libx264","-preset","ultrafast","-f","mp4",path]);
        await Cli("ffmpeg", [.. args]);
        return path;
    }
    [Fact]
    public async Task Permissions_disable_isolation_and_missing_binaries()
    {
        await using var host = await Start(missing: true);
        File.WriteAllBytes(Path.Combine(Folder("Карта 1"), "a.mp4"), []);
        var project = await Create();
        Assert.False(project.Get("tools").B("ffmpeg"));
        Assert.True((await Run("project", new { project_id = project.S("project_id") }, other)).IsError);
        foreach (var folder in new[] { "..", "C:\\Windows", "../escape", "a.mp4:stream", "https://example.invalid" })
            Assert.True((await Run("sources", new { root_id = "card", folder })).IsError);
        Assert.True((await Run("sources", new { url = "not_allowed" })).IsError);
        string link = Path.Combine(Folder("Карта 1"), "outside");
        await Cli("cmd.exe", "/d", "/c", "mklink", "/J", link, Folder("outside"));
        Assert.True((await Run("sources", new { root_id = "card", folder = "outside" })).IsError);
        Directory.Delete(link);
        try
        {
            Directory.CreateSymbolicLink(link, Folder("outside"));
            Assert.True((await Run("sources", new { root_id = "card", folder = "outside" })).IsError);
            Directory.Delete(link);
        }
        catch (UnauthorizedAccessException) { output.WriteLine("No symbolic link privilege"); }
        var status = host.ListTools(host.Authenticate(statusKey.Secret.Reveal()));
        var original = settings.Current;
        Assert.True(settings.SaveAndApply(original with
        {
            Configuration = original.Configuration with
            { Modules = original.Configuration.Modules with { Video = false } }
        }).Success);
        Assert.Empty(host.ListTools(host.Authenticate(parent.Secret.Reveal())));
        Assert.Equal(status.Select(t => t.Name), host.ListTools(host.Authenticate(statusKey.Secret.Reveal())).Select(t => t.Name));
        Assert.Equal(ToolErrorCode.MODULE_DISABLED, (await Run("sources", new { })).Error?.Code);
    }
    private async Task TimedTrack(bool nine,byte[]? packed=null,int seconds=3)
    {
        // Preserve MOV sample sizes, offsets and times. Replace the synthetic subtitle with a known binary sample.
        var packet = packed ?? Packet(nine);
        var srt = Path.Combine(root, "sample.srt");
        // FFmpeg's subtitle reader truncates a single long line at 4095 bytes.
        var padding=new string('x',packet.Length-2).ToCharArray();
        for (int i=500;i<padding.Length-1;i+=501) padding[i]='\n';
        string fill=new(padding);
        File.WriteAllText(srt, $"1\n00:00:00,000 --> 00:00:{seconds:00},000\n" + fill + "\n");
        var path = Path.Combine(Folder("Карта 1"), nine ? "GPS9.mp4" : "GPS5.mp4");
        await Cli("ffmpeg", "-v", "error", "-f", "lavfi", "-i", $"color=s=256x144:d={seconds}", "-i", srt,
            "-map", "0:v", "-map", "1:s", "-c:v", "libx264", "-c:s", "mov_text", path);
        var bytes = File.ReadAllBytes(path);
        var catalog = Encoding.ASCII.GetString(bytes);
        packet.CopyTo(bytes, catalog.IndexOf(fill, StringComparison.Ordinal) - 2);
        "gpmd"u8.CopyTo(bytes.AsSpan(catalog.LastIndexOf("tx3g", StringComparison.Ordinal)));
        "meta"u8.CopyTo(bytes.AsSpan(catalog.LastIndexOf("sbtl", StringComparison.Ordinal)));
        File.WriteAllBytes(path, bytes);
    }
    [Fact]
    public async Task Four_sources_GPS5_GPS9_VFR_and_speech_through_one_project()
    {
        using var mock = new Mock();
        await using var host = await Start(handler: mock);
        await TimedTrack(false);
        await TimedTrack(true);
        await Clip("Карта 2", true, "конвертация.mp4", 32);
        await Clip("Карта 2", false, "vfr.mp4", vfr: true);
        var project_id = (await Create()).S("project_id");
        var scan = await Call("scan", new { project_id });
        var job_id = scan.S("job_id");
        Assert.Equal(job_id, (await Call("scan", new { project_id })).S("job_id"));
        Assert.False((await registry.ExecuteAsync(TelegramUserModule.ConnectionStatusTool, "{}",
            registry.Authenticate(statusKey.Secret.Reveal()))).IsError);
        Assert.True((await Run("job", new { job_id }, child)).IsError);
        await Call("job", new { job_id, action = "cancel" });
        await Finish(job_id, expected: "cancelled");
        await Call("job", new { job_id, action = "resume" });
        await Finish(job_id);
        var info = await Call("project", new { project_id });
        var items = info.Get("sources").Get("items").EnumerateArray().ToArray();
        Assert.Equal(4, items.Length);
        Assert.DoesNotContain("lat_deg", info.ToString());
        Assert.Equal(2, items.Count(t => t.Get("media").B("gpmf")));
        foreach (var t in items.Where(t => t.Get("media").B("gpmf")))
        {
            var source_id = t.S("source_id");
            var summary = await Call("telemetry", new { project_id, source_id });
            Assert.DoesNotContain("lat_deg", summary.ToString());
            foreach (var key in new[] { parent, child })
            {
                var track = await Call("telemetry", new { project_id, source_id, mode = "track", step_ms = 0 }, key);
                Assert.Equal(55.5, track.Get("points")[0].Get("values").Get("lat_deg").GetDouble());
            }
        }
        var speeds = await Call("find", new { project_id, filters = new { min_kmh = 40 } });
        Assert.Equal(2, speeds.N("missing_measurements"));
        Assert.Equal(2, speeds.Get("matches").N("count"));
        var phrase = await Call("find", new { project_id, text = "давай еще" });
        Assert.Equal(1, phrase.Get("matches").N("count"));
        var pick = await Call("select", new { project_id });
        var episodes = pick.Get("episodes").EnumerateArray().ToArray();
        Assert.Equal(4, episodes.DistinctBy(e => e.S("source_id")).Count());
        var selection_id = pick.S("selection_id");
        var cuts = Enumerable.Range(0, 12).Select(i => new { episode_id = episodes[i % 4].S("episode_id"), in_ms = 0, out_ms = 2600 }).ToArray();
        var saved = await Call("edit", new { project_id, action = "save", plan = new { schema = 1, project_id, selection_id, cuts } });
        var edit_id = saved.S("edit_id");
        var result = (await Job("render", new { project_id, edit_id, revision = 1, fps = "25" })).Get("result");
        Assert.InRange(result.N("duration_ms"), 31160, 31240);
        Assert.Equal(2, mock.Calls);
        Assert.Equal(12, (await Call("project", new { project_id })).Get("budget").N("remaining"));
    }
    [Fact]
    public async Task Mixed_scan_cache_import_edit_render_budget_and_revisions()
    {
        await using var host = await Start(1);
        string a = await Clip("Карта 1", true), b = await Clip("Карта 2", false, vfr: true);
        await Cli("ffmpeg", "-v", "error", "-i", a, "-vf", "scale=160:90", "-an", "-f", "mp4", Path.Combine(Folder("Карта 1"), "GL010001.LRV"));
        await Clip("Карта 2", false, "GL010001.LRV", 1);
        var hashes = new[] { a, b }.Select(f => SHA256.HashData(File.ReadAllBytes(f))).ToArray();
        var project = await Create();
        var project_id = project.S("project_id");
        var items = project.Get("sources").Get("items");
        var source_id = items[0].S("source_id");
        Assert.NotEqual(source_id, items[1].S("source_id"));
        var tick = Stopwatch.StartNew();
        var cold = await Job("scan", new { project_id, profile = "off" });
        output.WriteLine($"Cold {tick.ElapsedMilliseconds} ms, decodes {cold.N("decodes")}");
        tick.Restart();
        var warm = await Job("scan", new { project_id, profile = "off" });
        output.WriteLine($"Warm {tick.ElapsedMilliseconds} ms, decodes {warm.N("decodes")}");
        Assert.Equal(2, cold.N("decodes"));
        Assert.Equal(2, warm.N("cache_hits"));
        var info = (await Call("project", new { project_id })).Get("sources").Get("items");
        Assert.Equal("lrv", info[0].Get("media").S("proxy"));
        Assert.Equal(150, info[0].Get("media").N("pts_count"));
        Assert.Equal("invalid_proxy", info[1].Get("media").S("warning"));
        var board = await Call("board", new { project_id, source_id, start_ms = 2501, step_ms = 300, count = 4, delivery = "local" });
        Assert.Equal(2, board.N("count"));
        Assert.InRange(board.Get("times")[0].GetInt32(), 2501, 2521);
        Assert.True(File.Exists(board.S("local")));
        Assert.Equal(1, (await Call("project", new { project_id })).Get("budget").N("remaining"));
        var contest = await Task.WhenAll(new[] { parent, child }.Select(k => Run("board", new { project_id, source_id, start_ms = 2501, step_ms = 300, count = 4 }, k)));
        Assert.Single(contest, r => r.Jpeg != null);
        Assert.Single(contest, r => r.Data?.S("reason") == "budget_exhausted");
        var selection = await Call("select", new { project_id });
        Assert.Equal(2, selection.N("count"));
        var selection_id = selection.S("selection_id");
        var match = await LocalSheet("sync", new
        {
            project_id,
            source_id,
            other_id = items[1].S("source_id"),
            anchors = new[] { new { a_ms = 0, b_ms = 0 } },
            error_ms = 40,
            delivery = "local"
        });
        Assert.Equal(8, match.N("count"));
        var angle = selection.Get("episodes").EnumerateArray().First(e => e.S("source_id") == source_id);
        var sport = new
        {
            schema = 1,
            project_id,
            selection_id,
            cuts = new[]{
            new {episode_id=angle.S("episode_id"),in_ms=0,out_ms=1000,speed_percent=50,mute=true,
                sync_id=match.S("sync_id"),confirm_angle=true}}
        };
        var slow = await Call("edit", new { action = "save", project_id, plan = sport });
        Assert.Equal(2000, slow.N("duration_ms"));
        var slowed = await Job("render", new { project_id, edit_id = slow.S("edit_id"), revision = 1, fps = "25" });
        Assert.InRange(slowed.Get("result").N("duration_ms"), 1960, 2040);
        Assert.Equal(8, (await LocalSheet("sheet", new { selection_id, delivery = "local" })).N("count"));
        var detail = await LocalSheet("detail", new { selection_id, episode_id = "E001", delivery = "local" });
        Assert.InRange(detail.N("count"), 10, 15);
        object Plan(string[] ids) => new
        {
            schema = 1,
            project_id,
            selection_id,
            cuts = ids.Select(episode_id =>
            new { episode_id, in_ms = 120, out_ms = 2120 })
        };
        var saved = await Call("edit", new { action = "save", project_id, plan = Plan(["E001", "E002"]) });
        var edit_id = saved.S("edit_id");
        Assert.Equal(4000, saved.N("duration_ms"));
        Assert.Equal(8, (await LocalSheet("sheet", new { project_id, edit_id, revision = 1, delivery = "local" })).N("count"));
        var portable = (await Call("edit", new { action = "export", project_id, edit_id, revision = 1 })).Get("plan");
        var dest = (await Create()).S("project_id");
        var mapped = await Call("edit", new { action = "import", project_id = dest, plan = portable }, child);
        Assert.Equal(4000, mapped.N("duration_ms"));
        var wrong = new Dictionary<string, string> { [source_id] = items[1].S("source_id") };
        Assert.True((await Run("edit", new { action = "import", project_id = dest, plan = portable, source_map = wrong }, child)).IsError);
        var render = await Job("render", new { project_id, edit_id, revision = 1, fps = "25" }, child);
        var path = Path.Combine(Home, render.Get("result").S("file"));
        Assert.True(File.Exists(path));
        var probe = JsonSerializer.Deserialize<JsonElement>(await Cli("ffprobe", "-v", "error", "-of", "json", "-show_streams", path));
        Assert.Equal("100", probe.Get("streams")[0].S("nb_frames"));
        Assert.Equal("4.000000", probe.Get("streams")[1].S("duration"));
        var second = await Call("edit", new { action = "save", project_id, edit_id, revision = 1, plan = Plan(["E002", "E001"]) }, child);
        Assert.Equal(2, second.N("revision"));
        Assert.True((await Run("edit", new { action = "save", project_id, edit_id, revision = 1, plan = Plan(["E001"]) })).IsError);
        await Call("edit", new { action = "save", project_id, edit_id, revision = 2, plan = Plan(["E002"]) }, child);
        Assert.Equal("E001", (await Call("edit", new { action = "get", project_id, edit_id, revision = 1 })).Get("plan").Get("cuts")[0].S("episode_id"));
        var copied = await Job("copy", new { root_id = "card", file = Path.GetFileName(a) });
        string file = copied.Get("result").S("file");
        await Job("retime", new { file, utc = "2026-07-03T12:11:10Z" });
        var copy = Directory.GetFiles(Home, file, SearchOption.AllDirectories).Single();
        Assert.Equal(new DateTime(2026, 7, 3, 12, 11, 10, DateTimeKind.Utc), File.GetCreationTimeUtc(copy));
        Assert.Equal(File.GetCreationTimeUtc(copy), File.GetLastWriteTimeUtc(copy));
        Assert.Equal(hashes[0], SHA256.HashData(File.ReadAllBytes(a)));
        Assert.Equal(hashes[1], SHA256.HashData(File.ReadAllBytes(b)));
        var changed = selection.Get("episodes")[1].S("source_id") == source_id ? a : b;
        File.SetLastWriteTimeUtc(changed, File.GetLastWriteTimeUtc(changed).AddSeconds(5));
        Assert.Equal(1, (await Job("scan", new { project_id })).N("decodes"));
        var stale = await Call("render", new { project_id, edit_id, revision = 3 });
        Assert.Equal("source_changed", (await Finish(stale.S("job_id"), expected: "failed")).S("reason"));
        await module.StopAsync(default);
        await module.StartAsync(default);
        Assert.Equal(0, (await Call("project", new { project_id })).Get("budget").N("remaining"));
    }
    [Fact]
    public async Task Speech_mock_handles_border_and_caches_windows()
    {
        using var mock = new Mock();
        await using var host = await Start(handler: mock);
        await Clip("Карта 1", true, seconds: 32);
        var project_id = (await Create()).S("project_id");
        await Job("transcribe", new { project_id });
        await Job("transcribe", new { project_id });
        Assert.Equal(2, mock.Calls);
        var result = (await Call("transcript", new { project_id, query = "ДАВАЙ, еще" })).Get("matches");
        Assert.Equal(1, result.N("count"));
        var e = result.Get("items")[0];
        Assert.Equal(27000, e.N("start_ms"));
        Assert.Equal(31000, e.N("end_ms"));
        var full=(await Call("transcript",new {project_id})).Get("matches").Get("items").EnumerateArray().ToArray();
        Assert.Single(full,item=>item.S("kind")=="speech");
        var background=full.Where(item=>item.S("kind")=="sustained_audio").ToArray();
        Assert.Equal(2,background.Length);
        Assert.Equal(27000,background[0].N("duration_ms"));
        Assert.Equal(31000,background[1].N("start_ms"));
        var selection = await Call("select", new { project_id, event_ids = new[] { e.S("event_id") }, before_ms = 2000, after_ms = 5000 });
        Assert.Equal(25000, selection.Get("episodes")[0].N("start"));
        Assert.Equal(12, (await Call("project", new { project_id })).Get("budget").N("remaining"));
    }
    private sealed class Mock : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.True(request.RequestUri!.IsLoopback);
            var json = request.RequestUri.AbsolutePath switch
            {
                "/v1/models" => """{"data":[{"id":"test","downloaded":true}]}""",
                "/v1/audio/transcriptions" when ++Calls == 1 => """{"segments":[{"start":27,"end":29,"text":"Смотри давай"}]}""",
                "/v1/audio/transcriptions" => """{"segments":[{"start":0,"end":3,"text":"давай ещё"}]}""",
                _ => throw new InvalidOperationException()
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
    [Fact]
    public void Untimed_segments_drift_and_pause()
    {
        Assert.Equal("approximate", VideoModule.ParseLines("""{"text":"смотри"}""", 0, 1000).Single().Timing);
        Assert.Equal(1240, VideoModule.ParseLines("1\n00:00:00,240 --> 00:00:00,990\nслово", 1000, 2000).Single().Start);
        Assert.Equal((1d, 7000d), VideoModule.FitAnchors([(0, 7000), (30000, 37000)]));
        Assert.ThrowsAny<Exception>(() => VideoModule.FitAnchors([(0, 7000), (30000, 40000)]));
    }
    private static byte[] Block(string tag, char type, int width, byte[] data) =>
        [..Encoding.ASCII.GetBytes(tag),(byte)type,(byte)width,(byte)(data.Length/width>>8),(byte)(data.Length/width),
            ..data,..new byte[(4-data.Length%4)%4]];
    private static byte[] Ints(params int[] data) => data.SelectMany(i => BitConverter.GetBytes(BinaryPrimitives.ReverseEndianness(i))).ToArray();
    private static byte[] Packet(bool gps9, bool gps = true)
    {
        var accel = Block("STRM", '\0', 1, [..Block("ORIN",'c',1,"XYZ"u8.ToArray()),..Block("SCAL",'l',4,Ints(10000)),
            ..Block("ACCL",'l',12,Ints(0,0,98067,0,98067,0))]);
        var location = Block("STRM", '\0', 1, [..Block("GPSF",'l',4,Ints(3)),..Block("GPSP",'l',4,Ints(150)),
            ..Block("GPSU",'U',16,"260703121110.000"u8.ToArray()),
            ..Block("SCAL",'l',4,gps9 ? Ints(10000000,10000000,1000,1000,1000,1,1000,100,1) : Ints(10000000,10000000,1000,1000,1000)),
            ..(gps9 ? Block("GPS9",'l',36,Ints(555000000,372500000,100000,12000,12500,9000,12345,150,3,0,0,0,0,0,9000,12400,900,0)) :
                Block("GPS5",'l',20,Ints(555000000,372500000,100000,12000,12500)))]);
        return Block("DEVC", '\0', 1, [.. accel, .. (gps ? location : Array.Empty<byte>())]);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Packet_time_scale_gps_and_acceleration(bool nine)
    {
        var data = Packet(nine);
        var samples = Gpmf.Parse(data, 100, 1000).ToArray();
        Assert.Equal(600, samples[1].Time);
        Assert.InRange(samples[1].Fields["g"]!.Value, .999, 1.001);
        Assert.Equal(55.5, samples[2].Fields["lat_deg"]);
        Assert.Equal(37.25, samples[2].Fields["lon_deg"]);
        Assert.Equal(43.2, samples[2].Fields["speed_kmh"]);
        Assert.NotNull(samples[2].Utc);
        if (nine) Assert.Null(samples[3].Fields["lat_deg"]);
        Assert.Equal(2, Gpmf.Parse(Packet(nine, false), 100, 1000).Count());
        Assert.Throws<InvalidDataException>(() => Gpmf.Parse(data[..^1], 100, 1000).ToArray());
    }
}
