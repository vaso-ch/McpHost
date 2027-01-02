using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace McpHost.Core.Modules;

public sealed partial class VideoModule
{
    private sealed record Picture(string Root,string Relative,bool Png,string Digest,int Start,int End,
        bool Full,string Position,int Scale,double Opacity,int Fade,bool Zoom);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdentity
    {
        public uint Attributes,CreatedLo,CreatedHi,AccessLo,AccessHi,WrittenLo,WrittenHi;
        public uint Volume,SizeHi,SizeLo,Links,IndexHi,IndexLo;
    }
    [DllImport("kernel32.dll",ExactSpelling=true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file,out FileIdentity info);

    private byte[] ReadPicture(Project p,string root,string relative,bool png)
    {
        var path=Resolve(p.Owner,root,relative);
        if (!File.Exists(path)) throw new Problem("image_unavailable");
        using var input=File.OpenRead(path);
        if (OperatingSystem.IsWindows() &&
            (!GetFileInformationByHandle(input.SafeFileHandle,out var id) || id.Links!=1))
            throw new Problem("image_link_not_allowed");
        if (input.Length is <=0 or >20000000) throw new Problem("image_size_limit_20_mb");
        var bytes=new byte[(int)input.Length];
        input.ReadExactly(bytes);
        if (!StillHeader(bytes,png)) throw new Problem("invalid_image_format");
        return bytes;
    }

    // Validate the container and dimensions before handing a still to a fixed decoder.
    internal static bool StillHeader(ReadOnlySpan<byte> data,bool png)
    {
        static bool Size(uint w,uint h) => w>0 && h>0 && w<=32768 && h<=32768 && (long)w*h<=64000000;
        if (png)
            return data.Length>=45 && data.StartsWith(new byte[]{137,80,78,71,13,10,26,10,0,0,0,13,73,72,68,82}) &&
                Size(BinaryPrimitives.ReadUInt32BigEndian(data[16..]),BinaryPrimitives.ReadUInt32BigEndian(data[20..])) &&
                data.EndsWith(new byte[]{0,0,0,0,73,69,78,68,174,66,96,130});
        if (data.Length<16 || data[0]!=255 || data[1]!=216 || data[^2]!=255 || data[^1]!=217) return false;
        for (int i=2;i+4<data.Length;)
        {
            if (data[i++]!=255) return false;
            while (i<data.Length && data[i]==255) i++;
            if (i+3>=data.Length) return false;
            int marker=data[i++];
            int len=BinaryPrimitives.ReadUInt16BigEndian(data[i..]);
            if (len<2 || i+len>data.Length) return false;
            if (marker is 192 or 193 or 194)
                return len>=8 && Size(BinaryPrimitives.ReadUInt16BigEndian(data[(i+5)..]),
                    BinaryPrimitives.ReadUInt16BigEndian(data[(i+3)..]));
            i+=len;
        }
        return false;
    }
    private Picture[] Pictures(Project p,JsonElement plan,int duration)
    {
        var images=plan.Get("images");
        if (images.ValueKind==JsonValueKind.Undefined) return [];
        if (images.ValueKind!=JsonValueKind.Array || images.GetArrayLength()>60) throw new Problem("invalid_images");
        var result=new List<Picture>();
        foreach (var image in images.EnumerateArray())
        {
            string root=image.S("root_id"),relative=image.S("file");
            bool png=Path.GetExtension(relative).ToLowerInvariant() switch
            {
                ".png"=>true, ".jpg" or ".jpeg"=>false, _=>throw new Problem("png_or_jpeg_required")
            };
            int start=image.N("start_ms",-1,0,duration-1),end=image.N("end_ms",-1,1,duration);
            if (start<0 || end<=start) throw new Problem("invalid_image_interval");
            string position=image.S("position","center").Replace('-','_');
            if (position is not ("top_left" or "top_right" or "bottom_left" or "bottom_right" or "center"))
                throw new Problem("invalid_image_position");
            bool full=image.S("mode","overlay") switch
            {
                "fullscreen"=>true, "overlay"=>false, _=>throw new Problem("invalid_image_mode")
            };
            bool zoom=image.B("ken_burns");
            if (zoom && !full) throw new Problem("ken_burns_requires_fullscreen");
            var digest=Convert.ToHexString(SHA256.HashData(ReadPicture(p,root,relative,png)));
            if (image.S("sha256",digest)!=digest) throw new Problem("image_changed");
            result.Add(new(root,relative,png,digest,start,end,full,position,
                image.N("scale_percent",full ? 100 : 30,1,100),Fraction(image,"opacity",1,0,1),
                image.N("fade_ms",0,0,(end-start)/2),zoom));
        }
        return [..result];
    }
    private static JsonElement BindImages(JsonElement plan,Picture[] images)
    {
        if (images.Length==0) return plan;
        var node=JsonNode.Parse(plan.GetRawText())!.AsObject();
        for (int i=0;i<images.Length;i++) node["images"]![i]!["sha256"]=images[i].Digest;
        return JsonSerializer.SerializeToElement(node,Json);
    }

    private static string Position(string position,bool x,bool crop=false)
    {
        string diff=crop ? (x ? "(iw-ow)" : "(ih-oh)") : (x ? "(W-w)" : "(H-h)");
        if (position=="center") return diff+"/2";
        return position.Contains(x ? "right" : "bottom",StringComparison.Ordinal) ? diff : "0";
    }

    private string AddPictures(Project p,Picture[] images,string video,int w,int h,int fps,
        List<string> args,List<string> filters,List<string> cleanup,ref int extra,CancellationToken ct)
    {
        foreach (var image in images)
        {
            ct.ThrowIfCancellationRequested();
            // Open via the root guard again. FFmpeg receives only this verified snapshot,
            // never a caller-controlled path, pattern, filter or protocol.
            var data=ReadPicture(p,image.Root,image.Relative,image.Png);
            if (Convert.ToHexString(SHA256.HashData(data))!=image.Digest) throw new Problem("image_changed");
            string file="picture-"+NewId()+(image.Png ? ".png" : ".jpg");
            cleanup.Add(file);
            File.WriteAllBytes(Data(file),data);
            int n=extra++;
            args.AddRange([..InputOptions,"-f",image.Png ? "png_pipe" : "jpeg_pipe","-i",file]);
            int width=Math.Max(2,w*image.Scale/200*2),height=Math.Max(2,h*image.Scale/200*2);
            int first=(int)Math.Ceiling(image.Start*fps/1000d);
            int frames=(int)Math.Ceiling(image.End*fps/1000d)-first;
            if (frames<1) throw new Problem("image_shorter_than_frame");
            string pos=image.Position;
            var line=$"[{n}:v]trim=end_frame=1,format=rgba,scale={width}:{height}:force_original_aspect_ratio="+
                (image.Full ? "increase" : "decrease")+":force_divisible_by=2:reset_sar=1";
            if (image.Full)
            {
                line+=$",crop={width}:{height}:{Position(pos,true,true)}:{Position(pos,false,true)}";
                if (image.Scale!=100) line+=$",pad={w}:{h}:(ow-iw)/2:(oh-ih)/2";
            }
            if (image.Zoom)
                line+=$",format=yuva444p,zoompan=z='1+0.10*on/{Math.Max(1,frames-1)}':x='iw/2-iw/zoom/2':y='ih/2-ih/zoom/2':d={frames}:s={w}x{h}:fps={fps}";
            else line+=$",loop=loop=-1:size=1:start=0,trim=end_frame={frames}";
            line+=$",settb=1/{fps},setpts=N,format=rgba,colorchannelmixer=aa={image.Opacity.ToString("0.######",CultureInfo.InvariantCulture)}";
            if (image.Fade>0)
                line+=$",fade=in:st=0:d={Sec(image.Fade)}:alpha=1,fade=out:st={Sec(image.End-image.Start-image.Fade)}:d={Sec(image.Fade)}:alpha=1";
            filters.Add(line+$",setpts=PTS+{first}[still{n}]");
            filters.Add($"[{video}][still{n}]overlay=x={Position(pos,true)}:y={Position(pos,false)}:eof_action=pass:repeatlast=0:"+
                $"enable='gte(t,{Sec(image.Start)})*lt(t,{Sec(image.End)})'[image{n}]");
            video="image"+n;
        }
        return video;
    }
}
