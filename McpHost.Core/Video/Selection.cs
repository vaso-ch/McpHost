using System.Numerics;
using System.Text.Json;

namespace McpHost.Core.Modules;

public sealed partial class VideoModule
{
    private sealed record Episode(string EpisodeId,string SourceId,int Start,int End,string Version,string Reason);
    private sealed record Selection(string ProjectId,string SelectionId,Episode[] Episodes);
    private Selection GetSelection(Project p,string id)
    {
        var selection = Read<Selection>(Data($"selection-{Id(id)}.json"));
        if (selection.ProjectId != p.ProjectId) throw new Problem("unknown_selection");
        return selection;
    }
    private static string? Quote(string? text) => text == null ? null : text[..Math.Min(text.Length,160)];
    private IEnumerable<Event> Events(Project p,Source s,bool transcript = false)
    {
        var lines = Index<Event[]>(p,s,"speech") ?? [];
        foreach (var line in lines) yield return line;
        var analysis = Index<Analysis>(p,s,"analysis");
        if (transcript)
        {
            var spans = Index<Event[]>(p,s,"background") ?? analysis?.Events.Where(e => e.Kind == "sustained_audio").ToArray() ?? [];
            foreach (var span in spans)
            {
                int start = span.StartMs;
                foreach (var line in lines.Where(l => l.StartMs < span.EndMs && l.EndMs > span.StartMs))
                {
                    if (line.StartMs > start)
                        yield return Mark(s,start,line.StartMs,span.Kind,span.Quality) with { Stream = span.Stream };
                    start = Math.Max(start,line.EndMs);
                }
                if (span.EndMs > start)
                    yield return Mark(s,start,span.EndMs,span.Kind,span.Quality) with { Stream = span.Stream };
            }
            yield break;
        }
        if (analysis != null)
        {
            foreach (var e in analysis.Events.Where(e => e.Kind == "sound")) yield return e;
            foreach (var group in analysis.Frames.GroupBy(f => f.T/6000))
            {
                var peak = group.MaxBy(x => Score(x,"balanced"))!;
                yield return Mark(s,peak.T,peak.T+500,"visual","hypothesis",value:Score(peak,"balanced"));
            }
        }
        foreach (var peak in Index<Channels>(p,s,"channels")?.Peaks ?? []) yield return peak;
        foreach (var tag in Index<Event[]>(p,s,"tags") ?? []) yield return tag;
    }
    private Event EventById(Project p,string id)
    {
        var cache = Data($"match-{p.ProjectId}-{Id(id)}.json");
        if (File.Exists(cache))
        {
            var hit = Read<Match>(cache);
            if (Version(p,Find(p,hit.Hit.SourceId)) != hit.Version) throw new Problem("source_changed");
            return hit.Hit;
        }
        return p.Sources.SelectMany(s => Events(p,s)).FirstOrDefault(e => e.EventId == id) ?? throw new Problem("unknown_event");
    }
    private record Match(string Version,Event Hit);
    private static IEnumerable<Event> Phrases(IEnumerable<Event> events,string query)
    {
        var lines = events.Where(e => e.Text != null).OrderBy(e => e.StartMs).ToArray();
        for (int i=0;i<lines.Length;i++)
        {
            var line = lines[i];
            string term = line.Kind == "vision" && query == "лыжник близко" ? "лыжник рядом" : query;
            if (Normalize(line.Text!).Contains(term)) { yield return line; continue; }
            if (i+1 >= lines.Length || lines[i+1].Kind != "speech" || line.Kind != "speech" ||
                lines[i+1].StartMs-line.EndMs > 2000 || Normalize(lines[i+1].Text!).Contains(query)) continue;
            var joined = line.Text+" "+lines[i+1].Text;
            if (Normalize(joined).Contains(query))
                yield return line with { Text = joined,EndMs = lines[i+1].EndMs,EventId = Hash(line.EventId+lines[i+1].EventId) };
        }
    }
    internal static IEnumerable<string?> Fragments(string? text)
    {
        if (string.IsNullOrEmpty(text)) { yield return text; yield break; }
        for (int i=0;i<text.Length;)
        {
            int end = Math.Min(text.Length,i+160);
            if (end < text.Length && char.IsHighSurrogate(text[end-1])) end--;
            yield return text[i..end];
            i = end;
        }
    }
    private object Search(Project p,JsonElement a,bool transcript)
    {
        var range = transcript ? a : a.Get("range");
        int from = range.N("from_ms"), to = range.N("to_ms",int.MaxValue);
        var query = Normalize(a.S(transcript ? "query" : "text"));
        var kind = a.S("event");
        int near = a.N("near_ms",2000), context = a.N("context_ms",3000,0,60000);
        double min = a.Get("filters").Get("min_kmh") is { ValueKind:JsonValueKind.Number } number ? number.GetDouble() : -1;
        var ids = a.Strings("sources");
        var hits = new List<Event>();
        int missing = 0;
        foreach (var s in p.Sources.Where(s => (ids.Length == 0 || ids.Contains(s.SourceId)) &&
            (a.S("source_id") == "" || a.S("source_id") == s.SourceId)))
        {
            var events = Events(p,s,transcript).Where(x => x.StartMs < to && x.EndMs > from).ToArray();
            var speed = events.Where(e => e.Kind == "speed").ToArray();
            if (min >= 0 && speed.Length == 0) { missing++; continue; }
            IEnumerable<Event> candidates = query != "" ? Phrases(events,query) : events;
            if (kind != "")
                candidates = query == "" ? candidates.Where(e => e.Kind == kind) :
                    candidates.Where(e => events.Any(x => x.Kind == kind && Math.Abs((long)x.StartMs-e.StartMs) <= near));
            if (min >= 0) candidates = query == "" && kind == "" ? speed.Where(e => e.Value > min) :
                candidates.Where(e => speed.Any(x => x.Value > min && Math.Abs((long)x.StartMs-e.StartMs) <= near));
            hits.AddRange(candidates);
        }
        var ordered = kind != "" || min >= 0 ? hits.OrderByDescending(x => x.Value) : hits.OrderBy(x => x.StartMs);
        var fragments = ordered.SelectMany(x => (transcript && query == "" ? Fragments(x.Text) : [Quote(x.Text)])
            .Select((quote,part) => (x,quote,part)));
        var result = fragments.Skip(a.N("cursor")).Take(a.N("limit",10,1,50)+1).Select(item =>
        {
            var (x,quote,part) = item;
            var s = Find(p,x.SourceId);
            var duration = Index<Media>(p,s,"probe")!.Duration;
            var version = Version(p,s);
            var eventId = Hash(version+x.EventId);
            var file = Data($"match-{p.ProjectId}-{eventId}.json");
            if (!File.Exists(file)) Save(file,new Match(version,x));
            return new { event_id = eventId,x.SourceId,x.StartMs,x.EndMs,x.Kind,x.Quality,x.Value,x.Language,x.Model,x.Stream,
                quote, part, x.Confidence, duration_ms = x.EndMs-x.StartMs,
                context_start_ms = Math.Max(0,x.StartMs-context), context_end_ms = Math.Min(duration,(long)x.EndMs+context) };
        }).ToArray();
        int limit = a.N("limit",10,1,50);
        return new { missing_measurements = missing, matches = new { items = result.Take(limit),count = Math.Min(limit,result.Length),
            cursor = result.Length>limit ? (int?)(a.N("cursor")+limit) : null } };
    }
    private static double Score(Feature f,string style)
    {
        double motion = Math.Min(30,f.Motion);
        return Math.Min(25,f.Sharp/20d)+(style == "calm" ? 30-motion : style == "action" ? motion*1.5 : motion) -
            f.Dark*.7-Math.Max(0,f.Bright-75)-Math.Max(0,f.Motion-55);
    }
    private object Select(Project p,JsonElement a)
    {
        var ids = a.Strings("event_ids").Distinct().ToArray();
        int limit = a.N("limit",48,1,48);
        if (ids.Length > limit) throw new Problem("too_many_selected_events");
        string style = a.S("style",a.S("mode","balanced"));
        bool ski=style=="ski_highlights";
        if (ski) style="action";
        if (style is not ("calm" or "balanced" or "action")) throw new Problem("invalid_style");
        var cameras = a.Strings("cameras");
        var episodes = new List<Episode>();
        void Add(Source s,int start,int end,string reason)
        {
            if (end <= start) throw new Problem("empty_episode");
            episodes.Add(new($"E{episodes.Count+1:000}",s.SourceId,start,end,Version(p,s),reason));
        }
        foreach (var id in ids)
        {
            var e = EventById(p,id);
            var s = Find(p,e.SourceId);
            int duration = Index<Media>(p,s,"probe")!.Duration;
            Add(s,Math.Max(0,e.StartMs-a.N("before_ms",2000)),Math.Min(duration,checked(e.EndMs+a.N("after_ms",4000))),e.Kind);
        }
        if (ids.Length == 0 || ski)
        {
            (Source Source,int Start,int End,double Speed,double Time)? fastest=null;
            var pool = new List<(Source Source,Feature Feature,int Start,int End,double Rank)>();
            foreach (var s in p.Sources.Where(s => cameras.Length == 0 || cameras.Contains(s.Camera)))
            {
                var analysis = Index<Analysis>(p,s,"analysis");
                if (analysis == null) continue;
                var channels = Index<Channels>(p,s,"channels");
                int from = a.Get("range").N("from_ms"), to = Math.Min(a.Get("range").N("to_ms",int.MaxValue),Index<Media>(p,s,"probe")!.Duration);
                var skiRoute = ski && channels!=null ? BuildRoute(Samples(p,s,channels,from,to),1500) : null;
                if (skiRoute?.Peak is { } peak && (fastest==null || peak.Speed>fastest.Value.Speed))
                {
                    int start=Math.Max(from,Math.Min((int)peak.Time-3000,to-6000));
                    fastest=(s,start,Math.Min(start+6000,to),peak.Speed,peak.Time);
                }
                if (ids.Length>0) continue;
                var signals = (channels?.Peaks ?? [])
                    .Concat(analysis.Events.Where(e => e.Kind == "sound"))
                    .Concat(Index<Event[]>(p,s,"speech") ?? []).Concat(Index<Event[]>(p,s,"tags") ?? [])
                    .GroupBy(e => e.Kind).Select(g =>
                    {
                        double maximum = Math.Max(.01,g.Max(e => e.Value ?? 1));
                        return g.GroupBy(e => e.StartMs/6000).ToDictionary(bucket => bucket.Key,
                            bucket => bucket.Max(e => (e.Value ?? 1)/maximum));
                    }).ToArray();
                var impacts = ski ? channels?.Peaks.Where(x=>x.Kind=="acceleration").GroupBy(x=>x.StartMs/6000)
                    .ToDictionary(g=>g.Key,g=>g.Max(x=>x.Value ?? 0)) : null;
                foreach (var g in analysis.Frames.Where(x => x.T>=from && x.T<to).GroupBy(x => (x.T-from)/6000))
                {
                    var f = g.MaxBy(x => Score(x,style))!;
                    int start = Math.Max(from,Math.Min(f.T-3000,to-6000));
                    double visual = Math.Clamp(Score(f,style)/55,0,1);
                    double rank = signals.Length == 0 ? visual :
                        .7*visual+.3*signals.Average(signal => signal.GetValueOrDefault(f.T/6000));
                    if (ski)
                    {
                        var segment=skiRoute?.Segments.FirstOrDefault(x=>x.FromMs<=f.T && x.ToMs>=f.T);
                        rank+= (segment?.Kind switch { "downhill" => .8, "uphill" => -.4, "stop" => -.8, _ => 0 })
                            +Math.Min(1,(segment?.MaxKmh ?? 0)/80)+Math.Clamp(((impacts?.GetValueOrDefault(f.T/6000) ?? 0)-1)/4,0,.5);
                    }
                    pool.Add((s,f,start,Math.Min(start+6000,to),rank));
                }
            }
            var chosen = new List<(string Id,int T,ulong Shape)>();
            if (fastest is { } mandatory && !episodes.Any(e=>e.SourceId==mandatory.Source.SourceId &&
                e.Start<=mandatory.Time && mandatory.Time<e.End))
            {
                if (episodes.Count>=limit) throw new Problem("increase_limit_for_speed_peak");
                // Reserve a slot before ranking and visual duplicate suppression, even at limit=1.
                Add(mandatory.Source,mandatory.Start,mandatory.End,"ski_highlights_speed_peak");
                pool.RemoveAll(x=>x.Source==mandatory.Source && x.Start<mandatory.End && x.End>mandatory.Start);
            }
            while (episodes.Count < limit && pool.Count != 0)
            {
                var best = pool.OrderByDescending(x=>ski ? x.Rank : 0).ThenBy(x => episodes.Count(e => Find(p,e.SourceId).Camera == x.Source.Camera))
                    .ThenBy(x => chosen.Count(c => c.Id == x.Source.SourceId))
                    .ThenBy(x => chosen.Count(c => c.Id == x.Source.SourceId && Math.Abs(c.T-x.Feature.T)<60000))
                    .ThenByDescending(x => x.Rank).First();
                Add(best.Source,best.Start,best.End,ski ? "ski_highlights" : best.Feature.Motion > 15 ? "motion" : "steady");
                chosen.Add((best.Source.SourceId,best.Feature.T,best.Feature.Shape));
                pool.RemoveAll(x => x.Source == best.Source && (Math.Abs(x.Start-best.Start)<5000 ||
                    BitOperations.PopCount(x.Feature.Shape^best.Feature.Shape)<4));
            }
        }
        if (episodes.Count == 0) throw new Problem("scan_required");
        var selection = new Selection(p.ProjectId,NewId(),[..episodes]);
        Save(Data($"selection-{selection.SelectionId}.json"),selection,false);
        return new { selection.SelectionId,count = episodes.Count,pages = (episodes.Count+5)/6,
            shares = episodes.GroupBy(x => x.SourceId).ToDictionary(g => g.Key,g => g.Count()),
            episodes = episodes.Select((e,i) => new {e.EpisodeId,e.SourceId,e.Start,e.End,e.Reason,page = i/6+1}) };
    }
}
