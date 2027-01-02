using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using McpHost.Core.Modules;
using McpHost.Core.Settings;
using Xunit;

namespace McpHost.Tests;

public sealed partial class VideoTests
{
    public sealed class LiveSpeechAttribute : FactAttribute
    {
        public LiveSpeechAttribute()
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MCPHOST_VIDEO_LIVE_ASR")))
                Skip="Requires a local ASR model and the Windows Russian SAPI voice.";
        }
    }

    [LiveSpeech]
    public async Task Video_live_russian_phrase_across_windows()
    {
        if (!OperatingSystem.IsWindows()) return;
        string speech=Path.Combine(root,"voice.wav");
        dynamic speaker=Activator.CreateInstance(Type.GetTypeFromProgID("SAPI.SpVoice",true)!)!;
        dynamic voice=speaker.GetVoices("Language=419").Item(0);
        dynamic wave=Activator.CreateInstance(Type.GetTypeFromProgID("SAPI.SpFileStream",true)!)!;
        wave.Open(speech,3,false);
        try
        {
            speaker.Voice=voice;
            speaker.Rate=-2;
            speaker.AudioOutputStream=wave;
            speaker.Speak("Смотри, давай ещё один раз!",0);
        }
        finally { wave.Close(); }
        await using var host=await Start(asr:Environment.GetEnvironmentVariable("MCPHOST_VIDEO_LIVE_ASR")!);
        string file=Path.Combine(Folder("Карта 1"),"фраза.mp4");
        await Cli("ffmpeg","-v","error","-f","lavfi","-i","color=s=160x90:r=25:d=34","-i",speech,
            "-af","adelay=27200:all=1,apad","-c:v","libx264","-c:a","aac","-t","34",file);
        var project_id=(await Create()).S("project_id");
        await Job("transcribe",new {project_id,language="ru"});
        var transcript=(await Call("transcript",new {project_id})).Get("matches").Get("items");
        foreach (var line in transcript.EnumerateArray())
            output.WriteLine($"{line.N("start_ms")}..{line.N("end_ms")} {line.S("quality")} {line.S("quote")}");
        var result=(await Call("transcript",new {project_id,query="давай еще"})).Get("matches");
        Assert.Equal(1,result.N("count"));
        var hit=result.Get("items")[0];
        Assert.InRange(hit.N("start_ms"),26000,29000);
        Assert.InRange(hit.N("end_ms"),28000,32000);
    }

    [Fact]
    public async Task Audio_alignment_seven_seconds_without_gps_clock_drift_and_pauses()
    {
        var clocks=VideoModule.FitClocks(Enumerable.Range(0,40).Select(i=>
            (1000d*i,i==30 ? (double?)null : 1001d*i+(i>=20 ? 7000 : 0)))).ToArray();
        Assert.Equal(3,clocks.Length);
        Assert.Equal(1.001,clocks[0].Rate,6);
        Assert.Equal(7000,clocks[1].Origin,6);
        Assert.Equal(19000,clocks[0].End);
        Assert.ThrowsAny<Exception>(()=>VideoModule.AudioOffset(new double[800],new double[800],0,1));
        var periodic=Enumerable.Range(0,800).Select(i=>(double)(i%8)).ToArray();
        Assert.ThrowsAny<Exception>(()=>VideoModule.AudioOffset(periodic,periodic,0,1));
        await using var host=await Start();
        var rng=new Random(195);
        byte[] signal=new byte[16000*2*12];
        for (int i=0;i<1200;i++)
        {
            int level=rng.Next(500,25000);
            for (int j=0;j<160;j++)
                BinaryPrimitives.WriteInt16LittleEndian(signal.AsSpan(320*i+2*j),(short)rng.Next(-level,level));
        }
        string audio=Path.Combine(root,"fixture.pcm");
        foreach (bool second in new[]{false,true})
        {
            File.WriteAllBytes(audio,second ? [..new byte[7*32000],..signal] : signal);
            await Cli("ffmpeg","-v","error","-f","lavfi","-i","color=s=160x90:r=25:d=19",
                "-f","s16le","-ar","16000","-ac","1","-i",audio,"-c:v","libx264","-c:a","pcm_s16le",
                Path.Combine(Folder(second ? "Карта 2" : "Карта 1"),second ? "B.mkv" : "A.mkv"));
        }
        var project=await Create();
        var items=project.Get("sources").Get("items").EnumerateArray().OrderBy(x=>x.S("name")).ToArray();
        var project_id=project.S("project_id");
        string source_id=items.First().S("source_id"),other_id=items.Last().S("source_id");
        var unknown=await Run("sync",new {project_id,source_id,other_id,delivery="local"});
        Assert.Equal("need_common_anchor",unknown.Error?.Reason);
        var board=await LocalSheet("sync",new {project_id,source_id,other_id,refine_audio=true,delivery="local"});
        Assert.Equal("audio",board.S("basis"));
        Assert.Equal("unknown",board.S("accuracy"));
        Assert.Equal(7000,board.Get("shift_ms").GetDouble());
        Assert.Equal(8,board.N("count"));
        Assert.DoesNotContain("lat_deg",board.ToString());
    }

    [Fact]
    public async Task Alternating_cuts_keep_frame_and_audio_grid_after_partial_scan()
    {
        await using var host=await Start();
        var first=Path.Combine(Folder("Карта 1"),"один файл.mp4");
        var second=Path.Combine(Folder("Карта 2"),"один файл.mp4");
        await Cli("ffmpeg","-v","error","-f","lavfi","-i","color=white:s=320x180:r=50:d=2",
            "-f","lavfi","-i","sine=frequency=880:duration=2:sample_rate=48000","-c:a","aac","-c:v","libx264",first);
        await Cli("ffmpeg","-v","error","-f","lavfi","-i","color=black:s=256x224:r=30000/1001:d=2","-c:v","libx264",second);
        var before=File.ReadAllBytes(first);
        var other=File.ReadAllBytes(second);
        File.WriteAllBytes(Path.Combine(Folder("Карта 2"),"обрыв.mp4"),other[..(other.Length/2)]);
        var p=await Create();
        var project_id=p.S("project_id");
        var scan=await Finish((await Call("scan",new {project_id})).S("job_id"),expected:"partial");
        Assert.Equal(1,scan.N("errors"));
        var info=await Call("project",new {project_id});
        var white=info.Get("sources").Get("items").EnumerateArray().Single(s=>s.Get("media").N("audio_streams")==1).S("source_id");
        var pick=await Call("select",new {project_id});
        var episodes=pick.Get("episodes").EnumerateArray().OrderByDescending(e=>e.S("source_id")==white).ToArray();
        Assert.Equal(2,episodes.Length);
        int[] lengths=[1013,1029,1009,1017,1021,1031,1013,1017];
        var cuts=lengths.Select((duration,i)=>new {episode_id=episodes[i%2].S("episode_id"),in_ms=0,out_ms=duration}).ToArray();
        var saved=await Call("edit",new {project_id,action="save",plan=new {schema=1,project_id,selection_id=pick.S("selection_id"),cuts}});
        var result=await Job("render",new {project_id,edit_id=saved.S("edit_id"),revision=1,fps="25"});
        string path=Path.Combine(Home,result.Get("result").S("file")),gray=Path.Combine(root,"gray"),pcm=Path.Combine(root,"pcm");
        await Cli("ffmpeg","-v","error","-i",path,"-vf","scale=2:2,format=gray","-f","rawvideo",gray,
            "-ac","1","-ar","48000","-f","s16le",pcm);
        var pixels=File.ReadAllBytes(gray);
        var samples=File.ReadAllBytes(pcm);
        int[] boundaries=Enumerable.Range(1,lengths.Length).Select(i=>(int)Math.Round(lengths.Take(i).Sum()/40d)).ToArray();
        int frames=boundaries[^1];
        Assert.Equal(frames*4,pixels.Length);
        Assert.InRange(samples.Length/2,frames*1920-1024,frames*1920+1024);
        bool Lit(int i)=>pixels[i*4]>128;
        bool Audible(int i)
        {
            long energy=0;
            for (int j=240;j<1680;j++) energy+=Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(samples.AsSpan((i*1920+j)*2)));
            return energy>1440*500;
        }
        foreach (Func<int,bool> state in new Func<int,bool>[] { Lit,Audible })
        {
            Assert.True(state(0));
            int[] changes=Enumerable.Range(1,frames-1).Where(i=>state(i-1)!=state(i)).ToArray();
            Assert.Equal(boundaries.Length-1,changes.Length);
            for (int i=0;i<changes.Length;i++) Assert.InRange(changes[i],boundaries[i]-1,boundaries[i]+1);
        }
        Assert.Equal(before,File.ReadAllBytes(first));
        Assert.Equal(other,File.ReadAllBytes(second));
    }

    [Fact]
    public async Task Audio_preference_and_explicit_override()
    {
        using var mock=new Mock();
        await using var host=await Start(handler:mock,pilot:new VideoSettings
        {
            Roots=[new("card",Folder("Карта 1")),new("B",Folder("Карта 2"))],
            AsrModel="test",AudioStream=1
        });
        await Cli("ffmpeg","-v","error","-f","lavfi","-i","color=s=128x72:d=4",
            "-f","lavfi","-i","sine=duration=4","-itsoffset","1","-f","lavfi","-i","sine=duration=3",
            "-map","0:v","-map","1:a","-map","2:a","-c:v","libx264","-c:a","pcm_s16le",Path.Combine(Folder("Карта 1"),"two.mkv"));
        var project_id=(await Create()).S("project_id");
        var first=(await Job("transcribe",new {project_id})).Get("result").Get("audio")[0];
        Assert.Equal(1,first.N("stream"));
        Assert.Equal(1000,first.N("start_ms"));
        var second=(await Job("transcribe",new {project_id,audio_stream=0})).Get("result").Get("audio")[0];
        Assert.Equal(0,second.N("stream"));
        Assert.Equal(0,second.N("start_ms"));
        var line=(await Call("transcript",new {project_id})).Get("matches").Get("items")[0];
        Assert.Equal(0,line.Get("stream").GetInt32());
        Assert.Equal(3000,line.N("end_ms"));
    }

    [Fact]
    public async Task Timed_wave_keeps_delayed_start_and_internal_gap()
    {
        await using var host=await Start();
        string path=Path.Combine(root,"gap.mkv");
        await Cli("ffmpeg","-v","error","-f","lavfi","-i","color=s=128x72:d=6",
            "-itsoffset","1","-f","lavfi","-i","sine=duration=5:sample_rate=16000",
            "-af",@"aselect=not(between(t\,2\,3))","-c:a","pcm_s16le","-c:v","libx264",path);
        foreach (int start in new[]{0,1000,1800})
        {
            var wave=await module.Wave(path,0,start,6000-start,default);
            int pos=wave.AsSpan().IndexOf("data"u8)+8;
            Assert.Equal((6000-start)*32,wave.Length-pos);
            bool Sound(int ms)=>wave.AsSpan(pos+(ms-start)*32,3200).ContainsAnyExcept((byte)0);
            if (start==0) Assert.False(Sound(400));
            if (start<1500) Assert.True(Sound(1500));
            Assert.False(Sound(2500));
            Assert.True(Sound(3400));
        }
    }

    private sealed class UntimedMock : HttpMessageHandler
    {
        public int Calls;
        public string Phrase { get; }=new string('а',159)+"🎿 "+new string('б',175);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            if (request.Method==HttpMethod.Get)
                return new(HttpStatusCode.OK){ Content=new StringContent("""{"data":[{"id":"test","downloaded":true}]}""") };
            Calls++;
            var form=Assert.IsType<MultipartFormDataContent>(request.Content);
            Assert.DoesNotContain(form,x=>x.Headers.ContentDisposition?.Name?.Trim('"')=="language");
            var format=await form.Single(x=>x.Headers.ContentDisposition?.Name?.Trim('"')=="response_format").ReadAsStringAsync(ct);
            if (format is "srt" or "vtt") return new(HttpStatusCode.BadRequest) { Content=new StringContent("") };
            return new(HttpStatusCode.OK) {Content=new StringContent(JsonSerializer.Serialize(new {text=Calls>=6 ? "конец" : Phrase}))};
        }
    }
    [Fact]
    public async Task Untimed_asr_fallback_full_pages_no_audio_and_repeat()
    {
        using var mock=new UntimedMock();
        await using var host=await Start(handler:mock);
        await Clip("Карта 1",true,seconds:12);
        await Clip("Карта 2",false,seconds:1);
        var project_id=(await Create()).S("project_id");
        var task=(await Job("transcribe",new {project_id,language="auto"})).Get("result");
        Assert.Contains("no_audio",task.ToString());
        Assert.Equal(2,task.Get("audio").GetArrayLength());
        Assert.Equal(6,mock.Calls);
        await Job("transcribe",new {project_id,language="auto"});
        Assert.Equal(6,mock.Calls);
        string text="";
        int cursor=0;
        do
        {
            var page=(await Call("transcript",new {project_id,cursor,limit=1})).Get("matches");
            var item=page.Get("items")[0];
            Assert.Equal("approximate",item.S("quality"));
            Assert.Equal("auto",item.S("language"));
            Assert.True(item.N("duration_ms")<=8000);
            text+=item.S("quote");
            cursor=page.Get("cursor").ValueKind==JsonValueKind.Number ? page.N("cursor") : -1;
        } while (cursor>=0);
        Assert.Equal(mock.Phrase+"конец",text);
        Assert.Empty(Directory.GetFiles(Home,"*.wav"));
        var list=new List<VideoModule.Line>();
        VideoModule.Merge(list,VideoModule.ParseLines("""{"segments":[{"text":"да","start":0,"end":1,"confidence":0.9},{"text":"да","start":0.9,"end":2}]}""",0,3000));
        VideoModule.Merge(list,[new(2000,3000,"да","segment")]);
        Assert.Equal(3,list.Count);
        Assert.Equal(.9,list[0].Confidence);
        Assert.Null(list[1].Confidence);
        VideoModule.Merge(list,[new(950,2000,"да","segment"),new(2000,3000,"да","segment")]);
        Assert.Equal(3,list.Count);
        Assert.Equal(500,VideoModule.ParseLines("WEBVTT\n\n00:00.500 --> 00:01.000\nтекст",0,2000).Single().Start);
    }
}
