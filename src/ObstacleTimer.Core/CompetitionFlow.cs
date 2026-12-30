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
    public bool TwoRuns { get; set; }
    public string StartLabel(int index) => TwoRuns
        ? $"第{index/OriginalStarts.Length+1}轮 第{index%OriginalStarts.Length+1}位" : (index+1).ToString();
    public string[] Starts { get; set; } = [];
    public int Quota { get; set; }
    public bool CustomDraw { get; set; }
    public bool SmallFinal { get; set; }
    public List<string> Qualifiers { get; set; } = [];
    public string[] Seeds { get; set; } = [];
    public List<Match> Matches { get; set; } = [];
    public bool Paused { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Match? Next => Matches.FirstOrDefault(m => m.Order.Length == 0);

    public static int[][] Bracket(int size) => size switch
    {
        4 => [[1,2,3,4]],
        8 => [[1,4,5,8],[2,3,6,7]],
        16 => [[1,8,9,16],[4,5,12,13],[3,6,11,14],[2,7,10,15]],
        32 => [[1,16,17,32],[8,9,24,25],[5,12,21,28],[4,13,20,29],
               [3,14,19,30],[6,11,22,27],[7,10,23,26],[2,15,18,31]],
        _ => throw new DomainException("请选择 4、8、16 或 32 人签表")
    };

    // The first match size pins the format of existing draws.
    public static bool UsesQhr(int n) => n is 5 or 6 or (>=9 and <=11) or (>=17 and <=23);
    public static int MainSize(int n) => UsesQhr(n) ? (n<8 ? 4 : n<16 ? 8 : 16) : n;
    public static int QhrGroups(int n) => (n-MainSize(n)+1)/2;
    public static int Direct(int n) => MainSize(n)-2*QhrGroups(n);

    public static int[][] FirstRound(int format)
    {
        if(!UsesQhr(format)) return Bracket(format);
        int direct=Direct(format), size=MainSize(format), groups=QhrGroups(format);
        // Red and blue ascend, green and yellow descend. Odd fields leave heat 1 short.
        return Enumerable.Range(1,groups).Select(i=>
            new[]{direct+i,size+1-i,size+i,size+2*groups+1-i}.Where(seed=>seed<=format).ToArray()).ToArray();
    }

    public int Recommend(int count) => Math.Min(count,Quota==32?32:16) switch
    {
        <3 => 0,
        <=4 => 4,
        int n when UsesQhr(n) => n,
        <=8 => 8,
        <=16 => 16,
        _ => 32
    };

    public int[] Options(int count) => count<3 ? [] : [Recommend(count)];

    public int Format(int count) => Matches.FirstOrDefault()?.Size ?? Recommend(count);
    public int Places(int count) => Seeds.Length>0 ? Seeds.Length : Math.Min(count,Recommend(count));
    public static string Describe(int size,int count) => size switch
    {
        0 => "不足 3 人，待赛事方裁定",
        4 => count>4?"前 4 名直接决赛":$"{count} 人直接决赛",
        int n when UsesQhr(n) => $"QHR {QhrGroups(n)} 组 · {Direct(n)} 人直通，{n-Direct(n)} 人争 {2*QhrGroups(n)} 席 · {MainSize(n)} 人签表",
        _ => count<size?$"{size} 人签表 · {count} 人参赛，{size-count} 个空位":$"前 {size} 名进入 {size} 人签表"
    };

    public void Seed(string[] ids, QualificationPlace[] table, int? choice=null)
    {
        int size=choice??Recommend(table.Length);
        if (!Options(table.Length).Contains(size)) throw new DomainException("当前有效人数不适用此编排，请重新核对");
        int required=Math.Min(size,table.Length);
        if (Seeds.Length != 0 || ids.Length != required || ids.Distinct().Count() != required ||
            ids.Except(table.Select(p => p.Run.Athlete.Id)).Any())
            throw new DomainException($"需确认 {required} 名不同的有效选手，不能重复编排");
        var ranks=table.ToDictionary(p=>p.Run.Athlete.Id,p=>p.Rank);
        if(!ids.Select(id=>ranks[id]).SequenceEqual(table.Take(required).Select(p=>p.Rank)))
            throw new DomainException("请按计时排名晋级，仅同名次选手可调整种子顺序");
        var template = FirstRound(size);
        CustomDraw=true;
        Seeds = ids.ToArray();
        Matches = template.Select((row,i) => new Match(size,i+1,row.Where(n=>n<=required).Select(n => Seeds[n-1]).ToArray())).ToList();
    }

    // Derive overall places from confirmed heats without rewriting their local finish order.
    public FinalPlace[] Standings(QualificationPlace[] table, IEnumerable<RaceRun> runs)
    {
        if (Seeds.Length==0 || Next != null || !Matches.Any(m => m.Size == 4 && !m.IsSmallFinal))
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
            for (int i=0;i<final.Order.Length;i++) Add(final,i);

        // QHR eliminations follow all main rounds, including a possible small final.
        foreach (var round in Matches.Where(m => UsesQhr(m.Size) || m.Size > (SmallFinal ? 8 : 4))
                     .GroupBy(m => m.Size).OrderBy(g => g.Key))
            for (int i=2;i<4;i++)
                // Equal qualifying times use the seed order confirmed by the organiser.
                foreach (var m in round.Where(m=>m.Order.Length>i).OrderBy(m => qualification.GetValueOrDefault(m.Order[i],int.MaxValue))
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
        if (order.Length != m.Ids.Length || !order.ToHashSet().SetEquals(m.Ids))
            throw new DomainException($"请按过线顺序选择本组 {m.Ids.Length} 人");
        m.Order = order.ToArray();
        if (Next != null || m.Size == 4) return;
        if(UsesQhr(m.Size))
        {
            var winners=Matches.Where(x=>x.Size==m.Size).SelectMany(x=>x.Order.Take(2)).ToHashSet();
            var field=Seeds.Take(Direct(m.Size)).Concat(Seeds.Where(winners.Contains)).ToArray();
            int size=MainSize(m.Size);
            Matches.AddRange(Bracket(size).Select((row,i)=>new Match(size,i+1,row.Select(n=>field[n-1]).ToArray())));
            return;
        }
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
    public string Label => Division.UsesQhr(Size) ? $"QHR 资格淘汰轮 第{Number}组 · {Ids.Length} 进 2" : Size != 4 ? $"{Size}进{Size/2} 第{Number}组"
        : IsSmallFinal ? "小决赛" : Number == 2 ? "大决赛" : "最终决赛";
}

public sealed partial class RaceEngine
{
    public List<MixedEntry> Teams { get; set; } = [];
    public List<Division> Divisions { get; set; } = [];
    private void EnsureScheduleEditable(string id)
    {
        if (GetHeat(id).ReplacedByHeatId != null)
            throw new DomainException("本组已安排重跑，原记录只读，请选择重跑组");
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
        var h = PrepareHeat([d.Starts[d.Qualifiers.Count]], $"{d.Name} 资格赛 {d.StartLabel(d.Qualifiers.Count)}", profile, phase: HeatPhase.Qualification);
        d.Qualifiers.Add(h.Id);
        ArmHeat(h.Id);
        return h;
    }

    public void AutoFinish()
    {
        if (ActiveHeat is not {Phase: HeatPhase.Qualification, State: HeatState.Running, Interrupted:false,
            Finishes.Count:1, Start: {} start} h || h.Warning?.Length > 0) return;
        var d = Divisions.FirstOrDefault(x => x.Qualifiers.Contains(h.Id));
        var f = h.Finishes[0];
        if (d == null || d.Paused || !TimyOnline || f.Issue.Length > 0 || f.RunId != null || f.Ignored ||
            start.Source != f.Impulse.Source || f.Impulse.DeviceTimeUs <= start.DeviceTimeUs ||
            f.Impulse.DeviceTimeUs - start.DeviceTimeUs >= 86_400_000_000L) return;
        AssignFinish(h.Id,f.Id,h.RunIds.Single(),h.Version,"资格赛自动确认");
        CompleteStart(d,h);
    }

    public void CompleteStart(Division d, Heat h)
    {
        if (!d.Qualifiers.Contains(h.Id) || h != ActiveHeat) throw new DomainException("当前出发位已变化");
        CloseHeat(h.Id,h.Version);
        if (!d.Paused && d.Qualifiers.Count < d.Starts.Length && TimyOnline)
            BeginDivision(d,h.Profile);
    }

    public void EnterTime(string heatId,int version,string runId,int revision,long us,string reason)
    {
        var h=EditableHeat(heatId,version);
        var r=Get(runId);
        if(h.Phase is not (HeatPhase.Qualification or HeatPhase.MixedTeam) || h.RecordingLive ||
           r.HeatId!=h.Id || r.Revision!=revision || r.HeatDeleted || !h.RunIds.Contains(runId) ||
           r.Start?.Source=="simulation" || r.State is RunState.Cancelled or RunState.Dnf or RunState.Dsq or RunState.Dns)
            throw new DomainException("请核对组次、录像及选手状态。判罚需先撤销再补录。");
        if(us is <=0 or >=86400000000L || string.IsNullOrWhiteSpace(reason))
            throw new DomainException("请填写有效用时和原因");
        r.Revisions.Add(new(r.Revision+1,Wire.Id(),"confirmed",us,null,null,null,reason.Trim(),
            DateTimeOffset.UtcNow,"","manual-entry"));
        r.OfficialSource="manual-entry";
        r.SourceReviewRequired=false;
        r.State=RunState.Confirmed;
        h.Version++;
        Audit(h,"manual-entry",r.Id+" "+reason.Trim());
        var d=Divisions.SingleOrDefault(x=>x.Qualifiers.Contains(h.Id));
        if(d!=null && ActiveHeat==h && !h.Finishes.Any(f=>!f.Ignored && f.RunId==null)
            && !h.VisionEvents.Any(v=>!v.Ignored && v.RunId==null)) CompleteStart(d,h);
    }

    public void ConfirmOrder(string heatId,int version,string recordingId,string[] order) =>
        SaveOrder(heatId,version,recordingId,order,null);

    public void EnterOrder(string heatId,int version,string[] order,string reason)
    {
        if(string.IsNullOrWhiteSpace(reason)) throw new DomainException("请填写补录原因");
        SaveOrder(heatId,version,null,order,reason.Trim());
    }

    private void SaveOrder(string heatId,int version,string? recordingId,string[] order,string? reason)
    {
        var d = Divisions.SingleOrDefault(x => x.Next?.HeatId == heatId) ?? throw new DomainException("当前对阵已变化");
        var match = d.Next!;
        var h = GetHeat(heatId);
        if (!h.OrderOnly || h.Deleted || h.Version != version || h.RecordingLive || !h.RecordingStopped ||
            (reason==null && string.IsNullOrEmpty(recordingId)) || order.Length != match.Ids.Length || order.Length != h.RunIds.Count || !order.ToHashSet().SetEquals(h.RunIds))
            throw new DomainException($"请核对当前组次、录像状态和本组 {match.Ids.Length} 人名次");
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
                reason==null?$"录像判定第{r.Placement}名":$"手动第{r.Placement}名 · {reason}",DateTimeOffset.UtcNow,
                TimingMethod:reason==null?"video-order":"manual-entry"));
            r.State = RunState.Confirmed;
            r.OfficialSource = reason==null?"video-order":"manual-entry";
        }
        CloseHeat(h.Id,h.Version);
        d.Advance(runners.Select(r=>r.Athlete.Id).ToArray());
        if (d.Next != null && OnlinePhone != null) BeginDivision(d,h.Profile);
    }
}
