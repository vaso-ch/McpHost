using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace McpHost.Core.Modules;

// Each sample description belongs to one STRM in one timed MP4 packet.
internal static class Gpmf
{
    internal record Sample(string Channel,double Time,string Axes,string Units,Dictionary<string,double?> Fields,
        string? Reason = null,DateTimeOffset? Utc = null,string? Datum = null,string? VerticalReason = null,
        string? Format = null);
    private sealed record Block(string Key,char Type,int Size,int Repeat,byte[] Data)
    {
        public string Text => Encoding.Latin1.GetString(Data).TrimEnd('\0');
        public double[] Numbers(string? description = null)
        {
            var values = new List<double>();
            static int Width(char type) => type switch { 's' or 'S' => 2, 'l' or 'L' or 'f' => 4, 'd' or 'j' or 'J' => 8,
                'b' or 'B' => 1, _ => throw new InvalidDataException() };
            string fields = Type != '?' ? new string(Type, Size / Width(Type)) :
                Expand(description ?? throw new InvalidDataException());
            if (fields.Length == 0 || fields.Sum(Width) != Size) throw new InvalidDataException();
            int i=0;
            for (int row=0;row<Repeat;row++)
            foreach (char field in fields)
            {
                var b = Data.AsSpan(i);
                i += Width(field);
                double v = field switch
                {
                    'l' => BinaryPrimitives.ReadInt32BigEndian(b), 'L' => BinaryPrimitives.ReadUInt32BigEndian(b),
                    's' => BinaryPrimitives.ReadInt16BigEndian(b), 'S' => BinaryPrimitives.ReadUInt16BigEndian(b),
                    'b' => (sbyte)b[0], 'B' => b[0], 'f' => BinaryPrimitives.ReadSingleBigEndian(b),
                    'j' => BinaryPrimitives.ReadInt64BigEndian(b), 'J' => BinaryPrimitives.ReadUInt64BigEndian(b),
                    _ => BinaryPrimitives.ReadDoubleBigEndian(b)
                };
                if (!double.IsFinite(v)) throw new InvalidDataException();
                values.Add(v);
            }
            return [..values];
        }
        private static string Expand(string description)
        {
            if (description.Length > 128) throw new InvalidDataException();
            var fields = new StringBuilder();
            for (int i=0;i<description.Length;i++)
            {
                char field = description[i];
                int count = 1;
                if (i+1 < description.Length && description[i+1] == '[')
                {
                    int end = description.IndexOf(']',i+2);
                    if (end < 0 || !int.TryParse(description.AsSpan(i+2,end-i-2), out count) || count is < 1 or > 255)
                        throw new InvalidDataException();
                    i = end;
                }
                if (fields.Length+count>255) throw new InvalidDataException();
                fields.Append(field,count);
            }
            return fields.ToString();
        }
    }
    private static IEnumerable<Block> Blocks(byte[] data)
    {
        for (int off=0;off<data.Length;)
        {
            if (data.Length-off<8) throw new InvalidDataException();
            string key = Encoding.ASCII.GetString(data,off,4);
            int size = data[off+5], repeat = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(off+6));
            int length = size*repeat, aligned = (length+3)&~3;
            if (aligned > data.Length-off-8) throw new InvalidDataException();
            yield return new(key,(char)data[off+4],size,repeat,data[(off+8)..(off+8+length)]);
            off += 8+aligned;
        }
    }
    public static IEnumerable<Sample> Parse(byte[] packet,double pts,double duration,Action? damaged = null)
    {
        foreach (var device in Blocks(packet).Where(b => b.Key == "DEVC"))
        {
            var points = new List<Sample>();
            foreach (var stream in Blocks(device.Data).Where(b => b.Key == "STRM"))
            {
                try
                {
                    var blocks=Blocks(stream.Data).ToArray();
                    points.AddRange(ParseStream(blocks,pts,duration).ToArray());
                    // A bad optional property (such as TMPC) must not erase the IMU in the same STRM.
                    points.AddRange(Extra(blocks,pts,duration).ToArray());
                }
                catch (InvalidDataException) when (damaged != null) { damaged(); }
            }
            // HERO11 may carry both representations of the same GPS measurements.
            bool preferNine = points.Any(x => x.Format == "GPS9" && x.Reason == null) ||
                !points.Any(x => x.Format == "GPS5" && x.Reason == null);
            bool both = points.Any(x => x.Format == "GPS9") && points.Any(x => x.Format == "GPS5");
            foreach (var point in points)
                if (!both || point.Format != (preferNine ? "GPS5" : "GPS9")) yield return point;
        }
    }

    private static IEnumerable<Sample> Extra(Block[] blocks,double pts,double duration)
    {
        string? type = blocks.FirstOrDefault(b => b.Key == "TYPE")?.Text;
        foreach (var group in blocks.Where(b => b.Key is "GRAV" or "CORI" or "IORI" or "TMPC" or "AALP" or "WNDM" or "FACE" or "SCEN").GroupBy(b => b.Key))
        {
            var frames = group.ToArray();
            for (int f=0;f<frames.Length;f++)
            {
                var b = frames[f];
                var time = pts+duration*f/frames.Length;
                if (b.Key == "SCEN")
                {
                    if (type != "Ff" || b.Size != 8) throw new InvalidDataException();
                    var scenes = new Dictionary<string,double?>();
                    for (int i=0;i<b.Repeat;i++)
                    {
                        string category = Encoding.ASCII.GetString(b.Data,8*i,4).Trim('\0',' ');
                        var probability = BinaryPrimitives.ReadSingleBigEndian(b.Data.AsSpan(8*i+4));
                        if (category.All(char.IsAsciiLetterOrDigit) && probability is >=0 and <=1)
                            scenes["scene_"+category] = probability;
                    }
                    yield return new("scene",time,"class","probability",scenes,Format:b.Key);
                    continue;
                }
                var raw = b.Numbers(type);
                int n = b.Repeat == 0 ? 0 : raw.Length/b.Repeat;
                // TMPC is a stream property, independent of the IMU's scale.
                double[] scale = b.Key == "TMPC" ? [1d] : blocks.FirstOrDefault(v => v.Key=="SCAL")?.Numbers() ?? [1d];
                if (n>0 && (scale.Length != 1 && scale.Length != n || scale.Any(x => x==0))) throw new InvalidDataException();
                double Value(int i,int k) => raw[i*n+k]/scale[k%scale.Length];
                if (b.Key == "FACE")
                {
                    var faces = new Dictionary<string,double?> { ["face_count"] = b.Repeat };
                    for (int i=0;i<Math.Min((int)b.Repeat,32);i++)
                        for (int k=0;k<n;k++) faces[$"face_{i}_{k}"] = Value(i,k);
                    yield return new("face",time,type ?? "native","scaled camera fields",faces,Format:b.Key);
                    continue;
                }
                var (channel,unit,keys) = b.Key switch
                {
                    "GRAV" => ("gravity","unit vector","gravity_x gravity_y gravity_z"),
                    "CORI" => ("camera_orientation","quaternion","camera_q0 camera_q1 camera_q2 camera_q3"),
                    "IORI" => ("image_orientation","quaternion","image_q0 image_q1 image_q2 image_q3"),
                    "AALP" => ("audio","dBFS","rms_dbfs peak_dbfs"),
                    "WNDM" => ("wind","flag,0–100",n==1 ? "wind_enabled" : "wind_enabled wind_meter"),
                    _ => ("temperature","°C","temperature_c")
                };
                var names = keys.Split(' ');
                if (n != names.Length && b.Repeat>0) throw new InvalidDataException();
                for (int i=0;i<b.Repeat;i++)
                    yield return new(channel,time+duration*i/frames.Length/b.Repeat,blocks.FirstOrDefault(z=>z.Key=="ORIN")?.Text ?? "native",
                        unit, names.Select((key,k) => (key,k)).ToDictionary(x=>x.key,x=>(double?)Value(i,x.k)),Format:b.Key);
            }
        }
    }

    private static IEnumerable<Sample> ParseStream(Block[] blocks,double pts,double duration)
    {
            Block? Field(string key) => blocks.FirstOrDefault(b => b.Key == key);
            foreach (var block in blocks.Where(b => b.Key is "ACCL" or "GYRO" or "GPS5" or "GPS9"))
            {
                int n = block.Key switch { "GPS5" => 5, "GPS9" => 9, _ => 3 };
                var scale = Field("SCAL")?.Numbers() ?? [1d];
                var raw = block.Numbers(Field("TYPE")?.Text);
                if (scale.Length != 1 && scale.Length != n || scale.Any(x => x == 0) || raw.Length != block.Repeat*n)
                    throw new InvalidDataException();
                var axes = Field("ORIN")?.Text ?? "unknown";
                var units = (Field("SIUN")?.Text ?? Field("UNIT")?.Text ?? "").Trim();
                var datum = Field("GPSA")?.Text switch { "MSLV" => "mean_sea_level", "WGS8" => "WGS84_ellipsoid", _ => "unspecified" };
                if (n == 3 && axes != "unknown" && (axes.Length != 3 || !axes.ToUpperInvariant().Order().SequenceEqual("XYZ")))
                    throw new InvalidDataException();
                var fix5 = Field("GPSF")?.Numbers().FirstOrDefault();
                var dop5 = Field("GPSP")?.Numbers().FirstOrDefault()/100;
                var utc5 = DateTimeOffset.TryParseExact(Field("GPSU")?.Text,"yyMMddHHmmss.fff",CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,out var u) ? u : (DateTimeOffset?)null;
                for (int i=0;i<block.Repeat;i++)
                {
                    double d = duration*i/block.Repeat;
                    double V(int k) => raw[i*n+k]/scale[k%scale.Length];
                    if (n == 3)
                    {
                        bool accel = block.Key == "ACCL";
                        string key = accel ? "accel" : "gyro";
                        double factor = !accel && (units.Contains("deg") || units.Contains('°')) ? Math.PI/180 :
                            accel && units == "g" ? 9.80665 : accel && units == "mg" ? .00980665 : 1;
                        if (units.Length != 0 && factor == 1 && !(accel ? units.StartsWith("m/s") : units.StartsWith("rad/s")))
                            throw new InvalidDataException();
                        var values = new Dictionary<string,double?>();
                        double sum = 0;
                        for (int k=0;k<3;k++)
                        {
                            var component = axes.Length == 3 ? axes[k] : (char)('1'+k);
                            double v = V(k)*factor*(char.IsLower(component) ? -1 : 1);
                            sum += v*v;
                            values[key+"_"+char.ToLowerInvariant(component)] = v;
                        }
                        values[key] = Math.Sqrt(sum);
                        if (accel) values["g"] = Math.Sqrt(sum)/9.80665;
                        yield return new(accel ? "accl" : "gyro",pts+d,axes,accel ? "m/s²" : "rad/s",values);
                    }
                    else
                    {
                        var fix = n == 9 ? V(8) : fix5;
                        var dop = n == 9 ? V(7) : dop5;
                        var utc = n == 9 && V(5) is >= 0 and < 80000 && V(6) is >=0 and <= 86401
                            ? new DateTimeOffset(2000,1,1,0,0,0,TimeSpan.Zero).AddDays(V(5)).AddSeconds(V(6))
                            : utc5?.AddMilliseconds(d);
                        var reason = fix is not (2 or 3) ? "no_fix" : dop is > 5 or < 0 ? "poor_dop" :
                            Math.Abs(V(0))>90 || Math.Abs(V(1))>180 || V(3) is < 0 or > 150 ? "outlier" : null;
                        bool ok = reason == null;
                        yield return new("gps",pts+d,"WGS84","deg,m,m/s",new()
                        {
                            ["lat_deg"] = ok ? V(0) : null, ["lon_deg"] = ok ? V(1) : null,
                            ["alt_m"] = ok && fix == 3 ? V(2) : null,
                            ["speed_mps"] = ok ? V(3) : null, ["speed_kmh"] = ok ? V(3)*3.6 : null,
                            ["speed_3d_mps"] = ok && fix == 3 && V(4) is >= 0 and <= 150 ? V(4) : null,
                            ["dop"] = dop, ["fix"] = fix
                        },reason,ok ? utc : null,datum,reason ?? (fix == 2 ? "2d_fix" :
                            V(4) is < 0 or > 150 ? "invalid_3d_speed" : null),block.Key);
                    }
                }
            }
    }
}
