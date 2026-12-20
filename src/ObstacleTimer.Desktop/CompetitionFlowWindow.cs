using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public partial class MainWindow
{
    private Division[] flights=[];
    private Division? Flight => flights.FirstOrDefault(d=>d.Name==FieldFlight.SelectedItem as string);
    private string? activeFlightHeat, replayedHeat;
    private bool syncingFlight;
    private int quota=16;
    private bool smallFinal;

    private void ApplyCompetition(CompetitionInformation info)
    {
        quota=info.Quota;
        smallFinal=info.SmallFinal;
        if (info.SnowboardCross || info.SkiCross)
        {
            PlanningProject.SelectedIndex=info.SnowboardCross?1:0;
            ((ComboBoxItem)PlanningProject.Items[0]).IsEnabled=info.SkiCross;
            ((ComboBoxItem)PlanningProject.Items[1]).IsEnabled=info.SnowboardCross;
            ((ComboBoxItem)PlanningProject.Items[2]).IsEnabled=info.SnowboardMixedTeam;
            ((ComboBoxItem)PlanningProject.Items[2]).Content="混合团体";
        }
        BracketTitle.Text=$"{quota} 人 PK 首轮签表";
        BracketPreviewGrid.ItemsSource=Division.Bracket(quota).Select((r,i)=>new PreviewBracketRow(i+1,r[0],r[1],r[2],r[3])).ToArray();
        QualificationQuota.SelectedIndex=quota==16?2:3;
        UpdateBracket();
    }

    private void SaveRosterTemplate(object sender, RoutedEventArgs args)
    {
        var dialog = new SaveFileDialog
        {
            Title = "下载选手导入模板", FileName = "选手导入模板.xlsx",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx", DefaultExt = ".xlsx", OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            RosterImport.SaveTemplate(dialog.FileName);
            MessageLabel.Text = "模板已保存到 " + dialog.FileName;
        }
        catch (Exception error) { MessageBox.Show(this, error.Message, "模板保存失败"); }
    }

    private void ImportSheet(object sender,RoutedEventArgs args)
    {
        if (flights.Length>0)
        {
            MessageBox.Show(this,"本赛事已确认抽签，请在新建赛事中导入新名单。","出发名单已锁定");
            return;
        }
        var file=new OpenFileDialog {Title="导入选手", Filter="选手名单 (*.xlsx, *.csv)|*.xlsx;*.csv"};
        if (file.ShowDialog(this)!=true) return;
        try
        {
            var info=hub.ReadCompetitionInformation();
            var date=info.Date??DateOnly.FromDateTime(DateTime.Today);
            var data=RosterImport.Read(file.FileName,picks.Select(p=>p.Athlete),date.Year-(date.Month<7?1:0));
            var summary=string.Join("\n",data.GroupBy(a=>a.Division).Select(g=>$"{g.Key}　{g.Count()} 人"));
            if (MessageBox.Show(this,summary+"\n请核对号码，空号将自动分配。确认导入？","导入运动员",MessageBoxButton.OKCancel)!=MessageBoxResult.OK) return;
            hub.ImportRoster(data);
            Refresh();
            WorkspaceTabs.SelectedItem=PlanningTab;
            UpdatePlanningPreview();
        }
        catch(Exception e) { MessageBox.Show(this,e.Message,"名单未导入"); }
    }

    private void ConfirmDraw(object sender,RoutedEventArgs args) => Act(()=>
    {
        if (PlanningProject.SelectedIndex is not (0 or 1)) return;
        var ids=picks.ToDictionary(p=>p.Athlete.Bib,p=>p.Athlete.Id);
        hub.SaveDraw(plannedStarts[PlanningProject.SelectedIndex].Select(r=>ids[r.Bib]).ToArray());
        SaveDrawButton.IsEnabled=false;
        WorkspaceTabs.SelectedItem=FieldTab;
    });

    private void FlightChanged(object sender,SelectionChangedEventArgs args)
    {
        if (syncingFlight || sender is not ComboBox {SelectedItem:string name}) return;
        syncingFlight=true;
        FieldFlight.SelectedItem=FlightList.SelectedItem=HistoryFlight.SelectedItem=name;
        syncingFlight=false;
        if (Flight is {} d) selectedHeat=d.Next?.HeatId??d.Matches.LastOrDefault()?.HeatId??d.Qualifiers.LastOrDefault();
        Refresh();
    }

    private void RefreshFlight(JsonElement snapshot)
    {
        EmptyRosterActions.Visibility=picks.Count==0?Visibility.Visible:Visibility.Collapsed;
        if (picks.Any(p=>p.Athlete.Division!="")) ShowTeams(snapshot.GetProperty("teams").Deserialize<MixedEntry[]>(Wire.Json)!);
        var first=flights.Length==0;
        flights=snapshot.GetProperty("divisions").Deserialize<Division[]>(Wire.Json)!;
        if (flights.Length==0)
        {
            if (heats.LastOrDefault(h=>h.State!=HeatState.Closed) is {Mixed:not null} mixed && activeFlightHeat!=mixed.Id)
                selectedHeat=activeFlightHeat=mixed.Id;
            return;
        }
        var active=heats.LastOrDefault(h=>!h.Deleted && h.State!=HeatState.Closed);
        var running=flights.FirstOrDefault(d=>active!=null && (d.Qualifiers.Contains(active.Id)||d.Next?.HeatId==active.Id));
        var changed=activeFlightHeat!=active?.Id;
        var previous=activeFlightHeat;
        activeFlightHeat=active?.Id;
        if (first || changed || !FieldFlight.Items.Cast<string>().SequenceEqual(flights.Select(d=>d.Name)))
        {
            syncingFlight=true;
            var names=flights.Select(d=>d.Name).ToArray();
            var chosen=running?.Name??Flight?.Name??flights.FirstOrDefault(x=>x.Seeds.Length==0||x.Next!=null)?.Name??names[0];
            FlightList.ItemsSource=FieldFlight.ItemsSource=HistoryFlight.ItemsSource=names;
            FlightList.SelectedItem=FieldFlight.SelectedItem=HistoryFlight.SelectedItem=chosen;
            syncingFlight=false;
            if (running!=null || active?.Phase==HeatPhase.MixedTeam) selectedHeat=active!.Id;
            else if (first && active==null) selectedHeat=Flight?.Matches.LastOrDefault()?.HeatId??Flight?.Qualifiers.LastOrDefault();
            if (previous!=null && flights.Any(f=>f.Matches.Any(m=>m.HeatId==previous && m.Order.Length>0)))
                WorkspaceTabs.SelectedItem=FieldTab;
        }
        if (Flight is not {} d) return;
        UpdateBracket();
        FlightBar.Visibility=PlanningProject.SelectedIndex==2?Visibility.Collapsed:Visibility.Visible;
        QualificationQuota.IsEnabled=false;
        HistoryFlight.Visibility=Visibility.Visible;
        bool scheduled=Current?.Phase!=HeatPhase.MixedTeam;
        FlowControls.Visibility=scheduled?Visibility.Visible:Visibility.Collapsed;
        ManualHeatControls.Visibility=PrepareButton.Visibility=scheduled?Visibility.Collapsed:Visibility.Visible;
        var all=picks.ToDictionary(p=>p.Athlete.Id,p=>p.Athlete);
        if ((first || !SaveDrawButton.IsEnabled) && PlanningProject.SelectedIndex is 0 or 1)
        {
            int index=PlanningProject.SelectedIndex;
            var rows=flights.SelectMany(x=>(x.OriginalStarts.Length>0?x.OriginalStarts:x.Starts).Select((id,i)=>new PreviewStartRow(i+1,all[id].Bib,all[id].Name,all[id].Team,x.Name))).ToArray();
            if (!rows.SequenceEqual(plannedStarts[index])) { plannedStarts[index]=rows; UpdatePlanningPreview(); }
            DrawPreviewHeading.Text=$"已确认出发单 · {rows.Length} 人";
        }
        DrawPreviewButton.IsEnabled=flights.All(x=>x.Qualifiers.Count==0);
        var pk=d.Seeds.Length>0;
        var current=running==d && !pk;
        var done=d.Qualifiers.Count-(current?1:0);
        RepeatFlight.Visibility=!pk && done>0 && active==null?Visibility.Visible:Visibility.Collapsed;
        FieldFlight.IsEnabled=FlightList.IsEnabled=running==null;
        if (running!=null) HistoryFlight.IsEnabled=false;
        else HistoryFlight.IsEnabled=true;
        string Person(string id) => $"{all[id].Bib} {all[id].Name}";
        FlightStatus.ToolTip=current && d.Paused?"暂停期间仍保留硬件信号":null;
        FlightStart.Content=pk?"进入 PK 赛":current?"继续本组":"开始资格赛";
        FlightStart.IsEnabled=(active==null || running==d) && (pk?d.Next!=null:done<d.Starts.Length);
        PauseRotation.Visibility=current?Visibility.Visible:Visibility.Collapsed;
        PauseRotation.Content=d.Paused?"恢复轮转":"暂停轮转";
        ReviewSeeds.Content=pk?"PK 晋级对阵树":"核对晋级";
        FlightStatus.Text=pk ? d.Next is {} m ? $"{m.Label}　"+string.Join("　",m.Ids.Select(Person)):"比赛完成，点击「PK 晋级对阵树」查看最终排名"
            : $"完成 {done}/{d.Starts.Length}　"+(done<d.Starts.Length?$"当前 {Person(d.Starts[done])} {all[d.Starts[done]].Team}　":"请核对晋级　")+
            (done+1<d.Starts.Length?$"下一位 {Person(d.Starts[done+1])}　":"")+
            (done>0 && runs.FirstOrDefault(r=>r.HeatId==d.Qualifiers[done-1]) is {} last ?
                $"上一位 {Person(last.Athlete.Id)} "+(last.ElapsedUs is long us?last.Profile!.Format(us)+" 秒":StateName(last.State)):"");
    }

    private void RepeatStart(object sender,RoutedEventArgs args)
    {
        if (Flight is not {} d) return;
        var list=new ListBox();
        var items=d.Qualifiers.Select(id=>runs.Single(r=>r.HeatId==id)).ToArray();
        list.ItemsSource=items.Select(r=>$"{r.Athlete.Bib}　{r.Athlete.Name}　{StateName(r.State)}").ToArray();
        var panel=new DockPanel();
        var confirm=new Button {Content="保留原记录，安排重跑"};
        DockPanel.SetDock(confirm,Dock.Bottom);
        panel.Children.Add(confirm); panel.Children.Add(list);
        var dialog=new Window {Owner=this,Title="资格赛重跑 · 新成绩替代原出发位",Content=panel,
            Width=430,Height=480,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        confirm.Click+=(_,_)=>{
            if (list.SelectedIndex<0) return;
            var r=items[list.SelectedIndex];
            try { selectedHeat=hub.RepeatStart(d.Name,r.HeatId!,r.Revision);dialog.Close();Refresh(); }
            catch(Exception ex){MessageBox.Show(dialog,ex.Message);}
        };
        dialog.ShowDialog();
    }

    private void StartFlight(object sender,RoutedEventArgs args) => Act(()=>
    {
        if (Flight is not {} d) return;
        selectedHeat=hub.StartFlight(d.Name,new TimingProfile(((PrecisionChoice)PrecisionList.SelectedItem).Unit,
            ((RoundingChoice)RoundingList.SelectedItem).Mode,ProfileConfirmed.IsChecked==true));
        WorkspaceTabs.SelectedItem=FieldTab;
    });
    private void PauseFlight(object sender,RoutedEventArgs args) => Act(()=>hub.ToggleRotation(Flight!.Name));

    private QualificationPlace[] Table(Division d) => QualificationPlace.Calculate(heats.Where(h=>d.Qualifiers.Contains(h.Id)),runs,d.Quota);

    private void CheckSeeds(object sender,RoutedEventArgs args)
    {
        if (Flight is not {} d) return;
        if (d.Seeds.Length>0) { OpenBracket(sender,args); return; }
        var table=Table(d);
        var order=table.ToList();
        var list=new ListBox { FontSize=16 };
        var panel=new DockPanel { Margin=new Thickness(16) };
        var bar=new WrapPanel();
        DockPanel.SetDock(bar,Dock.Bottom);
        panel.Children.Add(bar);
        panel.Children.Add(list);
        var dialog=new Window { Owner=this, Title=d.Name+" · 前 "+d.Quota+" 人晋级 · 并列由赛事方裁定",
            Width=720,Height=Math.Min(740,SystemParameters.WorkArea.Height),WindowStartupLocation=WindowStartupLocation.CenterOwner,Content=panel };
        void Add(string text,Action action)
        {
            var button=new Button { Content=text,Margin=new Thickness(4) };
            button.Click+=(_,_)=>action();
            bar.Children.Add(button);
        }
        {
            void Render()=>list.ItemsSource=order.Select((p,i)=>$"{i+1}　{(i<d.Quota?"晋级":"候补")}　原第 {p.Rank} 名　{p.Run.Athlete.Bib}　{p.Run.Athlete.Name}　{p.Run.Athlete.Team}　{p.Run.Profile!.Format(p.Run.ElapsedUs!.Value)} 秒").ToArray();
            void Move(int diff)
            {
                int i=list.SelectedIndex,j=i+diff;
                if (i<0||j<0||j>=order.Count) return;
                (order[i],order[j])=(order[j],order[i]); Render(); list.SelectedIndex=j; list.ScrollIntoView(list.SelectedItem);
            }
            Render();
            Add("上移",()=>Move(-1)); Add("下移",()=>Move(1));
            Add("确认晋级并生成 PK 分组",()=>
            {
                if (order.GroupBy(p=>p.Rank).Any(g=>g.Count()>1 && g.Key<=d.Quota) &&
                    MessageBox.Show(dialog,"有并列成绩，赛事方已确认当前种子顺序？","裁定",MessageBoxButton.YesNo)!=MessageBoxResult.Yes) return;
                try
                {
                    hub.SeedDivision(d.Name,order.Take(d.Quota).Select(p=>p.Run.Athlete.Id).ToArray(),
                        table.Select(p=>p.Run.Id+":"+p.Run.Revision).ToArray());
                    dialog.Close(); Refresh(); WorkspaceTabs.SelectedItem=FieldTab;
                }
                catch(Exception e){MessageBox.Show(dialog,e.Message);}
            });
        }
        Add("关闭",()=>dialog.Close());
        dialog.ShowDialog();
    }

    private void PrintDraw(object sender,RoutedEventArgs args) => Act(()=>
    {
        var rows=DrawPreviewGrid.Items.OfType<PreviewStartRow>().ToArray();
        if (rows.Length==0) throw new DomainException("请先抽签");
        var print=new PrintDialog();
        if (print.ShowDialog()!=true) return;
        var doc=new System.Windows.Documents.FlowDocument
        {
            PagePadding=new Thickness(36), ColumnWidth=double.PositiveInfinity,
            PageWidth=print.PrintableAreaWidth, PageHeight=print.PrintableAreaHeight, FontSize=15
        };
        foreach (var g in rows.GroupBy(r=>r.Division))
        {
            var title=new System.Windows.Documents.Paragraph(new System.Windows.Documents.Run(
                CurrentCompetitionLabel.Text+"　"+g.Key+" 资格赛出发名单"))
                {FontSize=20,BreakPageBefore=doc.Blocks.Count>0};
            doc.Blocks.Add(title);
            foreach (var r in g)
                doc.Blocks.Add(new System.Windows.Documents.Paragraph(new System.Windows.Documents.Run(
                    $"{r.Order,3}　　号码 {r.Bib}　　{r.Name}　　{r.Team}")){Margin=new Thickness(0,4,0,4)});
        }
        print.PrintDocument(((System.Windows.Documents.IDocumentPaginatorSource)doc).DocumentPaginator,"资格赛出发名单");
    });

    private void ExportSchedule(object sender,RoutedEventArgs args) => Act(()=>
    {
        bool starts=(sender as Button)?.Tag as string=="starts";
        var file=new SaveFileDialog { Filter="Excel CSV|*.csv",FileName=starts?"资格赛出发单.csv":"分项成绩.csv" };
        if (file.ShowDialog(this)!=true) return;
        using var output=new StreamWriter(file.FileName,false,new UTF8Encoding(true));
        void Row(params string[] fields)=>output.WriteLine(string.Join(",",fields.Select(x=>"\""+("=+-@".Contains(x.FirstOrDefault())?"'":"")+x.Replace("\"","\"\"")+"\"")));
        if (starts)
        {
            Row("小项","出发顺序","号码","姓名","单位");
            foreach (var r in DrawPreviewGrid.Items.OfType<PreviewStartRow>()) Row(r.Division,r.Order.ToString(),r.Bib,r.Name,r.Team);
            return;
        }
        Row("小项","轮次","名次","号码","姓名","单位","用时","晋级种子","排名依据");
        foreach (var d in flights)
        {
            var table=Table(d);
            foreach (var place in d.Standings(table,runs))
            {
                var a=picks.Single(x=>x.Athlete.Id==place.AthleteId).Athlete;
                int seed=Array.IndexOf(d.Seeds,a.Id);
                Row(d.Name,"最终排名",place.Label,a.Bib,a.Name,a.Team,"",seed<0?"":(seed+1).ToString(),place.Basis);
            }
            foreach (var p in table)
            {
                var a=p.Run.Athlete;
                int seed=Array.IndexOf(d.Seeds,a.Id);
                Row(d.Name,"资格赛",p.Rank.ToString(),a.Bib,a.Name,a.Team,p.Run.Profile!.Format(p.Run.ElapsedUs!.Value),seed<0?"":(seed+1).ToString(),"");
            }
            foreach (var r in runs.Where(r=>r.HeatId!=null && d.Qualifiers.Contains(r.HeatId) && RaceEngine.RankOf(r,[])==null))
                Row(d.Name,"资格赛",StateName(r.State),r.Athlete.Bib,r.Athlete.Name,r.Athlete.Team,"","","");
            foreach (var m in d.Matches.OrderBy(m=>m.IsSmallFinal))
                for (int i=0;i<m.Order.Length;i++)
                {
                    var a=picks.Single(x=>x.Athlete.Id==m.Order[i]).Athlete;
                    var r=runs.Single(x=>x.HeatId==m.HeatId && x.Athlete.Id==a.Id);
                    Row(d.Name,m.Label,r.Placement?.ToString()??StateName(r.State),a.Bib,a.Name,a.Team,"","","");
                }
        }
    });
}
