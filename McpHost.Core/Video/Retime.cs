using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace McpHost.Core.Modules;

public sealed partial class VideoModule
{
    private readonly SemaphoreSlim mutations = new(1, 1);

    private async Task<object> Retime(string group, JsonElement a, CancellationToken ct)
    {
        if (!DateTimeOffset.TryParseExact(a.S("utc"), "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc) || utc.Year < 1970)
            throw new Problem("invalid_utc");
        string root = a.S("root_id","imports"), relative = a.S("file");
        if (a.S("project_id") != "" || a.S("source_id") != "")
        {
            if (a.S("root_id") != "" || relative != "") throw new Problem("ambiguous_target");
            var project = Open(group,a);
            var source = Find(project,a.S("source_id"));
            root = source.Root;
            relative = source.Relative;
        }
        bool externalOnly = a.S("mode","both") switch
        {
            "filesystem" => true, "both" => false, _ => throw new Problem("invalid_mode")
        };
        if (!externalOnly && Path.GetExtension(relative).ToLowerInvariant() is not (".mp4" or ".mov" or ".m4v"))
            throw new Problem("container_not_supported_use_filesystem");
        await mutations.WaitAsync(ct);
        try
        {
            var path = Resolve(group,root,relative,true);
            if (new FileInfo(path).IsReadOnly) throw new Problem("read_only");
            var version = VersionOf(path);
            if (!externalOnly) await Probe(path,ct);
            ct.ThrowIfCancellationRequested();
            using var file = new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None,bufferSize:1);
            if (Resolve(group,root,relative,true) != path || VersionOf(path) != version)
                throw new Problem("source_changed");

            // Validate the complete box layout before touching a byte. Keep only the fields
            // needed to undo an interrupted operation while we still own this same handle.
            List<TimeField> fields = externalOnly ? [] : MovieTimeFields(file,utc,ct);
            var handles = new List<FileStream> { file };
            try
            {
                foreach (string ext in new[]{".lrv",".thm"})
                {
                    var matches = Companions(path,ext);
                    if (matches.Length > 1) throw new Problem("ambiguous_companion");
                    if (matches.Length==0) continue;
                    var other = Safe(matches[0]);
                    if (new FileInfo(other).IsReadOnly) throw new Problem("read_only_companion");
                    handles.Add(new FileStream(other,FileMode.Open,FileAccess.ReadWrite,FileShare.None,bufferSize:1));
                }
                var before = handles.Select(f => (File:f,Created:File.GetCreationTimeUtc(f.SafeFileHandle),
                    Modified:File.GetLastWriteTimeUtc(f.SafeFileHandle))).ToArray();
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (fields.Count>0) WriteTimes(file,fields,false,ct);
                    foreach (var target in handles)
                    {
                        ct.ThrowIfCancellationRequested();
                        SetDates(target,utc.UtcDateTime,utc.UtcDateTime);
                    }
                }
                catch
                {
                    bool failed = false;
                    try { if (fields.Count>0) WriteTimes(file,fields,true,CancellationToken.None); }
                    catch { failed = true; }
                    foreach (var entry in before)
                        try { SetDates(entry.File,entry.Created,entry.Modified); }
                        catch { failed = true; }
                    if (failed) throw new Problem("retime_restore_failed");
                    throw;
                }
                return new { root_id=root,file=relative,utc,container_updated=!externalOnly,
                    companions=handles.Skip(1).Select(f=>Path.GetFileName(f.Name)).ToArray() };
            }
            finally { foreach (var extra in handles.Skip(1)) extra.Dispose(); }
        }
        finally { mutations.Release(); }
    }

    private static void SetDates(FileStream target, DateTime creation, DateTime modification)
    {
        var handle = target.SafeFileHandle;
        File.SetCreationTimeUtc(handle,creation);
        File.SetLastWriteTimeUtc(handle,modification);
        if (Math.Abs((File.GetCreationTimeUtc(handle)-creation).TotalSeconds)>2 ||
            Math.Abs((File.GetLastWriteTimeUtc(handle)-modification).TotalSeconds)>2)
            throw new Problem("timestamp_verification_failed");
    }

    internal sealed record TimeField(long Position,byte[] Original,byte[] Updated);

    internal static void WriteTimes(FileStream file,List<TimeField> fields,bool restore,CancellationToken ct)
    {
        var handle = file.SafeFileHandle;
        foreach (var field in fields)
        {
            ct.ThrowIfCancellationRequested();
            RandomAccess.Write(handle,restore ? field.Original : field.Updated,field.Position);
        }
        file.Flush(true);
        Span<byte> buffer = stackalloc byte[16];
        foreach (var field in fields)
        {
            byte[] expected = restore ? field.Original : field.Updated;
            var actual = buffer[..expected.Length];
            if (RandomAccess.Read(handle,actual,field.Position)!=actual.Length || !actual.SequenceEqual(expected))
                throw new Problem("retime_verification_failed");
        }
    }

    // ISO BMFF full boxes v0/v1 store creation and modification seconds from 1904-01-01 UTC.
    internal static List<TimeField> MovieTimeFields(Stream stream,DateTimeOffset utc,CancellationToken ct)
    {
        long seconds = (utc.UtcTicks-new DateTime(1904,1,1).Ticks)/TimeSpan.TicksPerSecond;
        var fields = new List<TimeField>();
        void Walk(long start,long end,string parent)
        {
            int headers=0, children=0;
            Span<byte> header = stackalloc byte[16];
            for (long pos=start;pos<end;)
            {
                ct.ThrowIfCancellationRequested();
                if (end-pos<8) throw new InvalidDataException();
                stream.Position=pos;
                stream.ReadExactly(header[..8]);
                string type=Encoding.ASCII.GetString(header[4..8]);
                long length=BinaryPrimitives.ReadUInt32BigEndian(header);
                int prefix=8;
                if (length==1)
                {
                    if (end-pos<16) throw new InvalidDataException();
                    stream.ReadExactly(header[..8]);
                    length=BinaryPrimitives.ReadInt64BigEndian(header);
                    prefix=16;
                }
                else if (length==0) length=end-pos;
                if (length<prefix || length>end-pos) throw new InvalidDataException();
                if ((parent,type) is ("","moov") or ("moov","trak") or ("trak","mdia"))
                {
                    children++;
                    Walk(pos+prefix,pos+length,type);
                }
                else if ((parent,type) is ("moov","mvhd") or ("trak","tkhd") or ("mdia","mdhd"))
                {
                    if (++headers>1 || fields.Count>=4096 || length<prefix+20) throw new InvalidDataException();
                    int width=stream.ReadByte() switch { 0=>4,1=>8,_=>throw new InvalidDataException() };
                    if (length<prefix+4+width*2+8) throw new InvalidDataException();
                    if (width==4 && seconds>uint.MaxValue) throw new Problem("timestamp_out_of_range");
                    if (width==4) BinaryPrimitives.WriteUInt32BigEndian(header,checked((uint)seconds));
                    else BinaryPrimitives.WriteInt64BigEndian(header,seconds);
                    long offset=pos+prefix+4;
                    stream.Position=offset;
                    byte[] original=new byte[2*width];
                    stream.ReadExactly(original);
                    fields.Add(new(offset,original,[..header[..width],..header[..width]]));
                }
                pos+=length;
            }
            if (parent!="" && headers!=1 || parent=="moov" && children==0 ||
                parent is "" or "trak" && children!=1) throw new Problem("invalid_movie_headers");
        }
        Walk(0,stream.Length,"");
        return fields;
    }
}
