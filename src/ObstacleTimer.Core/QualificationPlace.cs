namespace ObstacleTimer.Core;

public enum QualificationStatus { Qualified, CutoffTie, Outside }

public sealed record QualificationPlace(RaceRun Run, int Rank, QualificationStatus Status)
{
    public RaceRun? First { get; init; }
    public RaceRun? Second { get; init; }
    public string Fingerprint => First==null && Second==null ? $"{Run.Id}:{Run.Revision}" :
        $"{First?.Id}:{First?.Revision}/{Second?.Id}:{Second?.Revision}";

    private static long? Time(RaceRun? r) => r is {TimingMethod:"timy-device"} && RaceEngine.RankOf(r,[])!=null
        ? r.Profile!.Round(r.ElapsedUs!.Value) : null;

    public static string Display(RaceRun? r) => Time(r) is long t ? r!.Profile!.Display(t) :
        r?.State switch {RunState.Dnf=>"DNF",RunState.Dns=>"DNS",RunState.Dsq=>"DSQ",RunState.Cancelled=>"取消",_=>"—"};

    private static QualificationPlace[] BestOfTwo(Division d, IEnumerable<RaceRun> source,int places,HashSet<string> excluded)
    {
        var byHeat=source.ToDictionary(r=>r.HeatId!);
        int n=d.OriginalStarts.Length;
        var legs=new Dictionary<string,RaceRun>[2] {new(),new()};
        for(int i=0;i<d.Qualifiers.Count;i++)
            if(byHeat.TryGetValue(d.Qualifiers[i],out var run))
                legs[i/n][run.Athlete.Id]=run;
        // Compare published times. The first draw defines the final start-order tiebreak.
        var pairs=d.OriginalStarts.Select((id,i)=>
        {
            var a=legs[0].GetValueOrDefault(id);
            var b=legs[1].GetValueOrDefault(id);
            var t1=Time(a);
            var t2=Time(b);
            bool first=t1.HasValue && (!t2.HasValue || t1<=t2);
            var other=first?b:a;
            return new {First=a,Second=b,Best=first?a:b,Score=first?t1:t2,Total=t1+t2,
                Missing=other?.State==RunState.Dnf?0:1,Start=i};
        }).Where(p=>p.Score.HasValue && !excluded.Contains(p.Best!.Athlete.Id));
        bool complete=d.Qualifiers.Count==2*n && byHeat.Count==2*n && byHeat.Values.All(r=>r.IsTerminal);
        var result=new List<QualificationPlace>();
        var ordered=pairs.OrderBy(p=>p.Score).ThenBy(p=>p.Total??long.MaxValue)
            .ThenBy(p=>p.Missing).ThenByDescending(p=>complete?p.Start:0);
        foreach(var group in ordered.GroupBy(p=>(p.Score,Order:complete?p.Start:-1)))
        {
            int rank=result.Count+1;
            var status=rank>places?QualificationStatus.Outside:
                result.Count+group.Count()>places?QualificationStatus.CutoffTie:QualificationStatus.Qualified;
            foreach(var p in group)
                result.Add(new(p.Best!,rank,status){First=p.First,Second=p.Second});
        }
        return result.ToArray();
    }

    public static QualificationPlace[] Calculate(IEnumerable<Heat> heats, IEnumerable<RaceRun> runs, int places, Division? division=null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(places);
        var slots = heats.Where(h => !h.Deleted && h.Phase == HeatPhase.Qualification &&
            (division==null || division.Qualifiers.Contains(h.Id))).ToArray();
        var ids = slots.Select(h => h.Id).ToHashSet();
        var entries = runs.Where(r=>r.HeatId!=null && ids.Contains(r.HeatId)).ToArray();
        bool closed=division!=null && slots.Length==division.Starts.Length && entries.Length==slots.Length &&
            slots.All(h=>h.State==HeatState.Closed) && entries.All(r=>r.IsTerminal);
        // Keep the historical timed-only classification for previously locked draws.
        bool custom=division is {Seeds.Length:0} or {CustomDraw:true};
        var excluded=entries.Where(r=>custom && r.State==RunState.Dsq)
            .Select(r=>r.Athlete.Id).ToHashSet();
        QualificationPlace[] AddDnf(List<QualificationPlace> rows)
        {
            if(!closed || division==null || !custom) return rows.ToArray();
            var ranked=rows.Select(p=>p.Run.Athlete.Id).ToHashSet();
            var byHeat=entries.ToDictionary(r=>r.HeatId!);
            var dnfs=division.Qualifiers.Where(byHeat.ContainsKey).Select(id=>byHeat[id])
                .Where(r=>!ranked.Contains(r.Athlete.Id) && !excluded.Contains(r.Athlete.Id))
                .GroupBy(r=>r.Athlete.Id).Where(g=>g.Any(r=>r.State==RunState.Dnf) &&
                    g.All(r=>r.State is RunState.Dnf or RunState.Dns)).ToArray();
            int rank=rows.Count+1;
            var status=rank>places?QualificationStatus.Outside:
                rows.Count+dnfs.Length>places?QualificationStatus.CutoffTie:QualificationStatus.Qualified;
            foreach(var g in dnfs)
                rows.Add(new(g.First(r=>r.State==RunState.Dnf),rank,status)
                    {First=division.TwoRuns?g.First():null,Second=division.TwoRuns?g.Last():null});
            return rows.ToArray();
        }
        if (division?.TwoRuns==true)
        {
            return AddDnf(BestOfTwo(division,entries,places,excluded).ToList());
        }
        var scores = entries.Where(r => !excluded.Contains(r.Athlete.Id)
                && r.TimingMethod == "timy-device" && RaceEngine.RankOf(r, []) != null)
            .Select(r => (Run: r, Score: r.Profile!.Round(r.ElapsedUs!.Value)))
            .OrderBy(x => x.Score)
            .DistinctBy(x => x.Run.Athlete.Bib)
            .GroupBy(x => x.Score);
        var result = new List<QualificationPlace>();
        foreach (var group in scores)
        {
            int rank = result.Count + 1;
            var status = rank > places ? QualificationStatus.Outside
                : result.Count + group.Count() > places ? QualificationStatus.CutoffTie
                : QualificationStatus.Qualified;
            foreach (var entry in group)
                result.Add(new(entry.Run, rank, status));
        }
        return AddDnf(result);
    }
}
