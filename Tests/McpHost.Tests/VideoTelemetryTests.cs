using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using McpHost.Core.Modules;
using Xunit;

namespace McpHost.Tests;

public sealed partial class VideoTests
{
    [Fact]
    public async Task Truncated_gps_stream_keeps_accelerometer_coverage()
    {
        await using var host=await Start();
        await TimedTrack(false);
        string path=Path.Combine(Folder("Карта 1"),"GPS5.mp4");
        var bytes=File.ReadAllBytes(path);
        int start=bytes.AsSpan().IndexOf("GPS5l"u8);
        Assert.True(start>0);
        var point=Gpmf.Parse(Packet(false),0,3000).Single(x=>x.Channel=="gps");
        int scale=bytes.AsSpan(0,start).LastIndexOf("SCAL"u8)+8;
        double Raw(int pos)=>BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(pos));
        foreach (var (name,offset) in new[]{("lat_deg",0),("lon_deg",4),("speed_mps",12)})
            Assert.Equal(Raw(start+8+offset)/Raw(scale+offset),point.Fields[name]);
        bytes[start+7]=2; // Payload has only one row.
        File.WriteAllBytes(path,bytes);
        var project=await Create();
        var project_id=project.S("project_id");
        var source_id=project.Get("sources").Get("items")[0].S("source_id");
        await Job("scan",new {project_id});
        var data=await Call("telemetry",new {project_id,source_id,mode="samples",step_ms=0});
        Assert.True(data.Get("meta").B("partial"));
        var range=data.Get("meta").Get("coverage").Get("accl").Get("ranges")[0];
        Assert.Equal(0,range[0].GetDouble());
        Assert.Equal(3000,range[1].GetDouble());
        Assert.Equal(1500,data.Get("points")[1].Get("t_ms").GetDouble());
        Assert.InRange(data.Get("points")[0].Get("values").Get("g").GetDouble(),.999,1.001);
    }

    [Fact]
    public void Mixed_gps9_deduplicates_gps5_and_isolates_bad_stream()
    {
        byte[] Point(int lat,byte fix)=>[..Ints(lat,372500000,100000,12000,12500,9000,12345),0,150,0,fix];
        var gps9 = Block("STRM",'\0',1,[
            ..Block("TYPE",'c',1,"l[7]SS"u8.ToArray()),
            ..Block("GPSA",'F',4,"MSLV"u8.ToArray()),
            ..Block("SCAL",'l',4,Ints(10000000,10000000,1000,1000,1000,1,1000,100,1)),
            ..Block("GPS9",'?',32,[..Point(555000000,3),..Point(555000001,2),..Point(558000000,3),..Point(0,0)])]);
        var gyro=Block("STRM",'\0',1,[..Block("ORIN",'c',1,"ZxY"u8.ToArray()),
            ..Block("SIUN",'c',1,"deg/s"u8.ToArray()),..Block("GYRO",'s',6,[0,0,0,180,0,0])]);
        var broken=Block("STRM",'\0',1,[..Block("ACCL",'s',6,[0,0,0,0,0,0])[..^1]]);
        var packet=Block("DEVC",'\0',1,[..Packet(false)[8..],..gyro,..broken,..gps9]);
        int errors=0;
        var values=Gpmf.Parse(packet,400,800,()=>errors++).ToArray();
        Assert.Equal(1,errors);
        Assert.Equal(-Math.PI,values.Single(x=>x.Channel=="gyro").Fields["gyro_x"]!.Value,8);
        var points=values.Where(x=>x.Channel=="gps").ToArray();
        Assert.Equal(4,points.Length);
        Assert.All(points,x=>Assert.Equal("GPS9",x.Format));
        Assert.Equal(55.5,points[0].Fields["lat_deg"]);
        Assert.Equal(12,points[0].Fields["speed_mps"]);
        Assert.Equal(1.5,points[0].Fields["dop"]);
        Assert.Equal(12.5,points[0].Fields["speed_3d_mps"]);
        Assert.Equal("mean_sea_level",points[0].Datum);
        Assert.Equal(600,points[1].Time);
        Assert.Equal("2d_fix",points[1].VerticalReason);
        Assert.Null(points[1].Fields["alt_m"]);
        Assert.Null(points[1].Fields["speed_3d_mps"]);
        Assert.True(VideoModule.Implausible(points[1],points[2]));
        Assert.False(VideoModule.Implausible(points[1],points[2] with {Time=4000}));
        Assert.Equal("no_fix",points[3].Reason);
        Assert.Null(points[3].Utc);
        Assert.Null(points[3].Fields["speed_mps"]);
        var next=Gpmf.Parse(Block("DEVC",'\0',1,gps9),2100,400).ToArray();
        Assert.Equal(2200,next[1].Time);
        var peaks=VideoModule.Peaks(new[]{1d,2,1,4,1}.Select((v,i)=>new Gpmf.Sample("accl",i*5,"XYZ","m/s²",new(){{"g",v}})).ToArray(),"g");
        Assert.Equal(new double[]{5,15},peaks.Select(p=>p.Time));
    }

    [CameraPilot]
    [InlineData(15)]
    public async Task Camera_proxy_matching(int limit)
    {
        await using var host=await Start();
        var folder=Environment.GetEnvironmentVariable("MCPHOST_PILOT_VIDEO_ROOT")!;
        int found=0;
        foreach (var path in Directory.EnumerateFiles(folder,"*.mp4",new EnumerationOptions
            { RecurseSubdirectories=true, AttributesToSkip=FileAttributes.ReparsePoint }).Take(limit))
        {
            var info=await module.Probe(path,default);
            var result=await module.Proxy(path,info,default);
            if (result.Warning=="" && path==result.Path) continue;
            Assert.True(path!=result.Path,result.Warning);
            found++;
        }
        output.WriteLine($"LRV pairs verified={found}");
        Assert.True(found>0);
    }
    // Independent, fixed-layout cross-check for the card's lllllllSS GPS9 and signed 16-bit IMU.
    // No values, times, filenames or coordinates from the card are printed.
    [CameraPilot]
    [InlineData(3)]
    public async Task Camera_reference_points(int target)
    {
        int imu=0, gps=0, packets=0;
        var folder=Environment.GetEnvironmentVariable("MCPHOST_PILOT_VIDEO_ROOT")!;
        foreach (var path in Directory.EnumerateFiles(folder,"*.mp4",new EnumerationOptions
            { RecurseSubdirectories=true, AttributesToSkip=FileAttributes.ReparsePoint }).Take(15))
        {
            var probe=await Cli("ffprobe","-v","quiet","-protocol_whitelist","file","-format_whitelist","mov,mp4,m4a,3gp,3g2,mj2",
                "-select_streams","d","-read_intervals","%+6","-show_packets","-show_entries",
                "packet=pts_time,duration_time,pos,size","-of","json",path);
            using var doc=JsonDocument.Parse(probe);
            using var file=File.OpenRead(path);
            foreach (var row in doc.RootElement.Get("packets").EnumerateArray())
            {
                double Ms(string key)=>double.Parse(row.S(key),CultureInfo.InvariantCulture)*1000;
                int size=int.Parse(row.S("size"));
                if (size<64 || size>4194304) continue;
                file.Position=long.Parse(row.S("pos"));
                byte[] packet=new byte[size];
                file.ReadExactly(packet);
                if (!packet.AsSpan().StartsWith("DEVC"u8)) continue;
                int location=packet.AsSpan().IndexOf("GPS9?"u8), accel=packet.AsSpan().IndexOf("ACCLs"u8);
                if (location<0 || accel<0) continue;
                double time=Ms("pts_time"),duration=Ms("duration_time");
                var parsed=Gpmf.Parse(packet,time,duration).ToArray();
                foreach (string tag in new[]{"AALP","GRAV","TMPC","CORI","IORI","FACE","SCEN","WNDM"})
                    if (packet.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(tag))>=0)
                        Assert.True(parsed.Any(x=>x.Format==tag),tag);
                int I32(int pos)=>BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(pos));
                int U16(int pos)=>BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(pos));
                double I16(int pos)=>BinaryPrimitives.ReadInt16BigEndian(packet.AsSpan(pos));
                int Scale(int start)=>packet.AsSpan(0,start).LastIndexOf("SCAL"u8)+8;
                double Divisor(int offset)=>packet[offset-3]==2 ? I16(offset) : I32(offset);
                var measured=parsed.Where(x=>x.Channel=="accl").ToArray();
                int n=U16(accel+6);
                Assert.True(n==measured.Length && n>1);
                int peak=-1;
                double maximum=-1;
                for (int i=0;i<n;i++)
                {
                    int pos=accel+8+6*i;
                    double norm=Math.Sqrt(Math.Pow(I16(pos),2)+Math.Pow(I16(pos+2),2)+Math.Pow(I16(pos+4),2))/Divisor(Scale(accel));
                    if (norm>maximum) { maximum=norm; peak=i; }
                    Assert.True(Math.Abs(norm-measured[i].Fields["accel"]!.Value)<1e-6);
                    imu++;
                }
                var extreme=VideoModule.Peaks(measured,"g").MaxBy(x=>x.Fields["g"])!;
                Assert.True(Math.Abs(extreme.Time-(time+peak*duration/n))<.001);
                var fixes=parsed.Where(x=>x.Format=="GPS9").ToArray();
                for (int i=0;i<fixes.Length;i++)
                {
                    if (fixes[i].Reason!=null) continue;
                    double Ref(int k)=>I32(location+8+i*32+4*k)/(double)I32(Scale(location)+4*k);
                    var f=fixes[i];
                    Assert.True(f.Fields["lat_deg"]==Ref(0) && f.Fields["lon_deg"]==Ref(1) && f.Fields["speed_mps"]==Ref(3));
                    Assert.True(Math.Abs(f.Time-(time+duration*i/U16(location+6)))<.001);
                    Assert.True(f.Utc==DateTimeOffset.UnixEpoch.AddYears(30).AddDays(Ref(5)).AddSeconds(Ref(6)));
                    gps++;
                }
                packets++;
                if (packets>=target && gps>=target) break;
            }
            if (packets>=target && gps>=target) break;
        }
        output.WriteLine($"Reference packets={packets}, ACCL={imu}, GPS9={gps}");
        Assert.True(packets>=target && imu>=target && gps>=target);
    }
}
