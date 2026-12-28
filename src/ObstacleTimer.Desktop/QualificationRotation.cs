using System.Windows;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed partial class TimingHub
{
    private static Division BuildFlight(string name,string[] order,CompetitionInformation info) => new()
    {
        Name=name==""?"未分组":name,TwoRuns=info.SnowboardCross,OriginalStarts=order,
        Starts=info.SnowboardCross?order.Concat(info.ReverseSecondRun ? order.Reverse() : order.Take(info.FirstSeedCount).Reverse()
            .Concat(order.Skip(info.FirstSeedCount))).ToArray():order,
        Quota=info.Quota,SmallFinal=info.SmallFinal
    };

    // Only adopt a complete, unambiguous prefix of a single ungrouped qualification.
    public Division RotationPlan()
    {
        lock(gate)
        {
            if(Engine.Divisions.Count!=0 || Engine.ActiveHeat!=null || Engine.Athletes.Count==0 ||
               Engine.Athletes.Any(a=>a.Division!=""))
                throw new DomainException("请先结束当前组，分组名单请在竞赛编排中确认抽签");
            var history=Engine.Heats.Where(h=>!h.Deleted && h.Phase==HeatPhase.Qualification).ToArray();
            var past=history.Select(h=>Engine.Members(h).Single()).ToArray();
            if(past.Any(r=>!r.IsTerminal || r.State==RunState.Cancelled || r.HeatDeleted))
                throw new DomainException("请先核对未出成绩或取消的资格赛组次");
            var ids=past.Select(r=>r.Athlete.Id).ToArray();
            var first=ids.Take(Engine.Athletes.Count).ToArray();
            var order=first.Concat(Engine.Athletes.Select(a=>a.Id).Except(first)).ToArray();
            var d=BuildFlight("",order,store.ReadCompetitionInformation());
            if(order.Length!=Engine.Athletes.Count || !order.ToHashSet().SetEquals(Engine.Athletes.Select(a=>a.Id))
                || !ids.SequenceEqual(d.Starts.Take(ids.Length)))
                throw new DomainException("已有出发记录含重复或顺序不一致，无法自动接续，请核对");
            d.Qualifiers.AddRange(history.Select(h=>h.Id));
            return d;
        }
    }

    public void EnableRotation(Division preview)=>Mutate("qualificationRotationEnabled",()=>
    {
        var d=RotationPlan();
        if(!preview.Starts.SequenceEqual(d.Starts) || !preview.Qualifiers.SequenceEqual(d.Qualifiers))
            throw new DomainException("出发记录已更新，请重新核对");
        if(d.Qualifiers.Count>0) BackupWorkspace();
        Engine.Divisions.Add(d);
        return true;
    });
}

public partial class MainWindow
{
    private void EnableRotation(object sender,RoutedEventArgs e)
    {
        if(picks.Any(p=>p.Athlete.Division!="") || draftProject>=0 &&
           !heats.Any(h=>!h.Deleted && h.Phase==HeatPhase.Qualification))
        {
            WorkspaceTabs.SelectedItem=PlanningTab;
            MessageLabel.Text="请确认抽签出发名单后开始资格赛";
            return;
        }
        try
        {
            var d=hub.RotationPlan();
            var people=picks.ToDictionary(p=>p.Athlete.Id,p=>p.Athlete);
            string Label(string id)=>people[id].Bib+" "+people[id].Name;
            int done=d.Qualifiers.Count;
            string next=done==d.Starts.Length?"所有出发位已完成":$"下一位　{Label(d.Starts[done])}";
            int extra=heats.Where(h=>d.Qualifiers.Contains(h.Id)).Sum(h=>h.Finishes.Count(f=>!f.Ignored && f.RunId==null));
            string text=(d.TwoRuns?"单板两轮取最佳":"双板一轮计时")+$"　已完成 {done}/{d.Starts.Length}\n"+
                "保留已完成的出发顺序，其余按名单顺序接续，不重新抽签。确认后锁定名单。\n"+
                string.Join(" → ",d.Starts.Skip(done).Take(8).Select(Label))+(d.Starts.Length-done>8?"…":"")+
                (extra>0?$"\n已有 {extra} 条未匹配终点记录，保持原状，请另行核对。":"")+
                $"\n{next}\n确认开启自动轮转？";
            if(MessageBox.Show(this,text,"确认资格赛出发顺序",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
            Act(()=>{hub.EnableRotation(d);draftProject=-1;SaveDrawButton.IsEnabled=false;});
        }
        catch(Exception ex){MessageBox.Show(this,ex.Message,"自动轮转");}
    }
}
