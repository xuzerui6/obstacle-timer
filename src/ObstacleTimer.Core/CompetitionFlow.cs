namespace ObstacleTimer.Core;

public sealed record MixedEntry(string Unit,string Age,string Man,string Woman,int Group,int FinalSeed=0);

public sealed record FinalPlace(string AthleteId, int? Rank, string Basis, bool Tied = false)
{
    public string Label => Tied ? $"{Rank}（并列待裁定）" : Rank?.ToString() ?? "待裁定";
}

public sealed class Division
{
    public string Name { get; set; } = "";
    public string[] OriginalStarts { get; set; } = [];
    public string[] Starts { get; set; } = [];
    public int Quota { get; set; }
    public bool SmallFinal { get; set; }
    public List<string> Qualifiers { get; set; } = [];
    public string[] Seeds { get; set; } = [];
    public List<Match> Matches { get; set; } = [];
    public bool Paused { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Match? Next => Matches.FirstOrDefault(m => m.Order.Length == 0);

    public static int[][] Bracket(int size) => size switch
    {
        16 => [[1,8,9,16],[4,5,12,13],[3,6,11,14],[2,7,10,15]],
        32 => [[1,16,17,32],[8,9,24,25],[5,12,21,28],[4,13,20,29],
               [3,14,19,30],[6,11,22,27],[7,10,23,26],[2,15,18,31]],
        _ => throw new DomainException("请选择 16 人或 32 人制")
    };

    public void Seed(string[] ids, QualificationPlace[] table)
    {
        if (Seeds.Length != 0 || ids.Length != Quota || ids.Distinct().Count() != Quota ||
            ids.Except(table.Select(p => p.Run.Athlete.Id)).Any())
            throw new DomainException($"需确认 {Quota} 名不同的有效选手，不能重复编排");
        var template = Bracket(Quota);
        Seeds = ids.ToArray();
        Matches = template.Select((row,i) => new Match(Quota,i+1,row.Select(n => Seeds[n-1]).ToArray())).ToList();
    }

    // Derive overall places from confirmed heats without rewriting their local finish order.
    public FinalPlace[] Standings(QualificationPlace[] table, IEnumerable<RaceRun> runs)
    {
        if (Seeds.Length != Quota || Next != null || !Matches.Any(m => m.Size == 4 && !m.IsSmallFinal))
            return [];
        var results = runs.Where(r => r.HeatId != null).ToLookup(r => (r.HeatId,r.Athlete.Id));
        var qualification = table.ToDictionary(p => p.Run.Athlete.Id,p => p.Rank);
        var rows = new List<FinalPlace>();
        void Add(Match m,int index)
        {
            string id = m.Order[index];
            var run = results[(m.HeatId,id)].FirstOrDefault();
            string basis = m.Size == 4 ? m.Label : $"{m.Label} · 第 {index+1} 名";
            if (run != null && run.Placement == null)
                rows.Add(new(id,null,$"{m.Label} · {run.State.ToString().ToUpperInvariant()}"));
            else
                rows.Add(new(id,rows.Count+1,basis));
        }
        foreach (var final in Matches.Where(m => m.Size == 4).OrderBy(m => m.IsSmallFinal))
            for (int i=0;i<4;i++) Add(final,i);

        foreach (var round in Matches.Where(m => m.Size > (SmallFinal ? 8 : 4)).GroupBy(m => m.Size).OrderBy(g => g.Key))
            for (int i=2;i<4;i++)
                // Equal qualifying times use the seed order confirmed by the organiser.
                foreach (var m in round.OrderBy(m => qualification.GetValueOrDefault(m.Order[i],int.MaxValue))
                                       .ThenBy(m => Array.IndexOf(Seeds,m.Order[i])))
                    Add(m,i);

        foreach (var group in table.Where(p => !Seeds.Contains(p.Run.Athlete.Id)).GroupBy(p => p.Rank).OrderBy(g => g.Key))
        {
            int rank = rows.Count+1;
            foreach (var p in group)
                rows.Add(new(p.Run.Athlete.Id,rank,"资格赛",group.Count()>1));
        }
        foreach (var run in runs.Where(r => r.HeatId != null && Qualifiers.Contains(r.HeatId)).Reverse().DistinctBy(r=>r.Athlete.Id))
            if (!qualification.ContainsKey(run.Athlete.Id) && !Seeds.Contains(run.Athlete.Id))
                rows.Add(new(run.Athlete.Id,null,$"资格赛 · {run.State.ToString().ToUpperInvariant()}"));
        return rows.ToArray();
    }

    public void Advance(string[] order)
    {
        var m = Next ?? throw new DomainException("本小项已结束");
        if (order.Length != 4 || !order.ToHashSet().SetEquals(m.Ids))
            throw new DomainException("请按过线顺序选择本组四人");
        m.Order = order.ToArray();
        if (Next != null || m.Size == 4) return;
        var round = Matches.Where(x => x.Size == m.Size).ToArray();
        for (int i = 0; i < round.Length; i += 2)
        {
            string[] Pair(int offset) => round[i].Order.Skip(offset).Take(2)
                .Concat(round[i+1].Order.Skip(offset).Take(2))
                .OrderBy(id => Array.IndexOf(Seeds,id)).ToArray();
            // The schedule runs the consolation heat before the championship heat.
            if (m.Size == 8 && SmallFinal)
                Matches.Add(new Match(4, 1, Pair(2)) { IsSmallFinal = true });
            Matches.Add(new Match(m.Size/2, m.Size == 8 && SmallFinal ? 2 : i/2+1, Pair(0)));
        }
    }
}

public sealed record Match(int Size, int Number, string[] Ids)
{
    public string? HeatId { get; set; }
    public string[] Order { get; set; } = [];
    public bool IsSmallFinal { get; init; }
    public int Place(int position) => position + (IsSmallFinal ? 4 : 0);
    public string Label => Size != 4 ? $"{Size}进{Size/2} 第{Number}组"
        : IsSmallFinal ? "小决赛" : Number == 2 ? "大决赛" : "最终决赛";
}

public sealed partial class RaceEngine
{
    public List<MixedEntry> Teams { get; set; } = [];
    public List<Division> Divisions { get; set; } = [];
    private void EnsureScheduleEditable(string id)
    {
        if (GetHeat(id).Mixed is {Final:false} slot && Teams.Any(t=>t.Age==slot.Age && t.FinalSeed>0))
            throw new DomainException("预赛已用于团体晋级，不能直接改写");
        if (Divisions.Any(d=>d.Seeds.Length>0 && (d.Qualifiers.Contains(id) ||
            d.Matches.Any(m=>m.HeatId==id && m.Order.Length>0))))
            throw new DomainException("该成绩已用于晋级，不能直接改写");
    }

    public Division DivisionFor(string name) => Divisions.SingleOrDefault(d => d.Name == name)
        ?? throw new DomainException("请先确认出发名单");

    public Heat BeginDivision(Division d, TimingProfile profile)
    {
        if (d.Seeds.Length > 0)
        {
            var match = d.Next ?? throw new DomainException("本小项已结束");
            if (match.HeatId != null) throw new DomainException("该场已创建，请回到对应组次");
            var pk = PrepareHeat(match.Ids, $"{d.Name} {match.Label}", profile, phase: HeatPhase.Knockout);
            match.HeatId = pk.Id;
            return pk;
        }
        if (d.Qualifiers.Count >= d.Starts.Length) throw new DomainException("请核对资格赛排名");
        if (ActiveHeat != null || !TimyOnline) throw new DomainException("请先结束当前组次并连接 Timy3");
        var h = PrepareHeat([d.Starts[d.Qualifiers.Count]], $"{d.Name} 资格赛 {d.Qualifiers.Count+1}", profile, phase: HeatPhase.Qualification);
        d.Qualifiers.Add(h.Id);
        ArmHeat(h.Id);
        return h;
    }

    public void AutoFinish()
    {
        if (ActiveHeat is not {Phase: HeatPhase.Qualification, State: HeatState.Running, Interrupted:false,
            Finishes.Count:1, Start: {} start} h || h.Warning?.Length > 0) return;
        var d = Divisions.FirstOrDefault(x => x.Qualifiers.LastOrDefault() == h.Id);
        var f = h.Finishes[0];
        if (d == null || d.Paused || !TimyOnline || f.Issue.Length > 0 || f.RunId != null || f.Ignored ||
            start.Source != f.Impulse.Source || f.Impulse.DeviceTimeUs <= start.DeviceTimeUs ||
            f.Impulse.DeviceTimeUs - start.DeviceTimeUs >= 86_400_000_000L) return;
        AssignFinish(h.Id,f.Id,h.RunIds.Single(),h.Version,"资格赛自动确认");
        CompleteStart(d,h);
    }

    public void CompleteStart(Division d, Heat h)
    {
        if (d.Qualifiers.LastOrDefault() != h.Id || h != ActiveHeat) throw new DomainException("当前出发位已变化");
        CloseHeat(h.Id,h.Version);
        if (!d.Paused && d.Qualifiers.Count < d.Starts.Length && TimyOnline)
            BeginDivision(d,h.Profile);
    }

    public void ConfirmOrder(string heatId,int version,string recordingId,string[] order)
    {
        var d = Divisions.SingleOrDefault(x => x.Next?.HeatId == heatId) ?? throw new DomainException("当前对阵已变化");
        var match = d.Next!;
        var h = GetHeat(heatId);
        if (!h.OrderOnly || h.Deleted || h.Version != version || h.RecordingLive || !h.RecordingStopped ||
            string.IsNullOrEmpty(recordingId) || order.Length != 4 || !order.ToHashSet().SetEquals(h.RunIds))
            throw new DomainException("请核对当前组次、录像状态和四人名次");
        var runners = order.Select(Get).ToArray();
        int finishers=runners.Count(r=>!r.IsTerminal);
        if (finishers<2 || runners.Take(finishers).Any(r=>r.IsTerminal) ||
            runners.Skip(finishers).Any(r=>r.State is not (RunState.Dns or RunState.Dnf or RunState.Dsq)))
            throw new DomainException("请核对判罚，至少需要两名有效完赛者，未完赛者列在最后");
        for (int i=0;i<finishers;i++)
        {
            var r = runners[i];
            r.Placement = match.Place(i+1);
            r.Revisions.Add(new ResultRevision(r.Revision+1, Wire.Id(),"confirmed",null,null,null,recordingId,
                $"录像判定第{r.Placement}名",DateTimeOffset.UtcNow, TimingMethod:"video-order"));
            r.State = RunState.Confirmed;
            r.OfficialSource = "video-order";
        }
        CloseHeat(h.Id,h.Version);
        d.Advance(runners.Select(r=>r.Athlete.Id).ToArray());
        if (d.Next != null && OnlinePhone != null) BeginDivision(d,h.Profile);
    }
}
