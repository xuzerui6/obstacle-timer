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
        reportInfo=info;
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
        previewFormat=null;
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

    private bool ConfirmRoster(Athlete[] data,List<RosterImport.DivisionReview> reviews)
    {
        var empty=RosterImport.EmptyDivisions(picks.Select(p=>p.Athlete).Concat(data));
        var summary=string.Join("　",data.GroupBy(a=>a.Division).Select(g=>$"{g.Key} {g.Count()} 人"));
        if(empty.Length>0) summary+="\n"+string.Join("、",empty)+"无人报名，不生成场次。";
        var panel=new StackPanel{Margin=new Thickness(20)};
        panel.Children.Add(new TextBlock{Text=summary,TextWrapping=TextWrapping.Wrap});
        if(reviews.Count>0)
        {
            panel.Children.Add(new TextBlock{Margin=new Thickness(0,14,0,6),TextWrapping=TextWrapping.Wrap,
                Text=$"{reviews.Count} 人年龄推算与公示表不一致。按公示表组别导入，如需更正请取消并修改原表。"});
            panel.Children.Add(new DataGrid{ItemsSource=reviews,IsReadOnly=true,AutoGenerateColumns=false,
                ColumnWidth=new DataGridLength(1,DataGridLengthUnitType.Star),MinColumnWidth=110,
                CanUserAddRows=false,MaxHeight=Math.Min(280,SystemParameters.WorkArea.Height*.36),
                Columns={
                    new DataGridTextColumn{Header="原表行号",Binding=new System.Windows.Data.Binding("Row")},
                    new DataGridTextColumn{Header="姓名",Binding=new System.Windows.Data.Binding("Name")},
                    new DataGridTextColumn{Header="公示组别（采用）",Binding=new System.Windows.Data.Binding("Listed")},
                    new DataGridTextColumn{Header="年龄推算",Binding=new System.Windows.Data.Binding("Estimated")}
                }});
        }
        panel.Children.Add(new TextBlock{Margin=new Thickness(0,12,0,8),Text="空号码将自动分配。取消后不写入选手。"});
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        var accept=new Button{Content=$"确认导入 {data.Length} 人",IsDefault=reviews.Count==0};
        buttons.Children.Add(new Button{Content="取消",IsCancel=true,Style=(Style)FindResource("WorkspaceSecondaryButton")});
        buttons.Children.Add(accept);
        panel.Children.Add(buttons);
        var dialog=new Window{Owner=this,ShowInTaskbar=false,Background=System.Windows.Media.Brushes.White,
            Foreground=Foreground,FontFamily=FontFamily,FontSize=FontSize,Title="核对选手名单",Width=Math.Min(660,SystemParameters.WorkArea.Width*.92),
            SizeToContent=SizeToContent.Height,WindowStartupLocation=WindowStartupLocation.CenterOwner,
            MaxHeight=SystemParameters.WorkArea.Height*.92,Content=new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto}};
        dialog.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source=new Uri("/ObstacleTimer;component/RaceWorkspaceStyles.xaml",UriKind.Relative)
        });
        accept.Click+=(_,_)=>dialog.DialogResult=true;
        return dialog.ShowDialog()==true;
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
            var reviews=new List<RosterImport.DivisionReview>();
            var data=RosterImport.Read(file.FileName,picks.Select(p=>p.Athlete),date.Year-(date.Month<7?1:0),reviews:reviews);
            if(!ConfirmRoster(data,reviews)) return;
            hub.ImportRoster(data);
            Refresh();
            WorkspaceTabs.SelectedItem=PlanningTab;
            UpdatePlanningPreview();
        }
        catch(Exception e) { MessageBox.Show(this,e.Message,"名单未导入"); }
    }

    private void ConfirmDraw(object sender,RoutedEventArgs args) => Act(()=>
    {
        if (PlanningProject.SelectedIndex is not (0 or 1) || draftProject!=PlanningProject.SelectedIndex) return;
        var ids=picks.ToDictionary(p=>p.Athlete.Bib,p=>p.Athlete.Id);
        var draft=plannedStarts[PlanningProject.SelectedIndex];
        hub.SaveDraw(draft.Select(r=>ids[r.Bib]).ToArray(),true);
        draftProject=-1;
        SaveDrawButton.IsEnabled=false;
        Refresh();
        FieldFlight.SelectedItem=draft[0].Division;
        WorkspaceTabs.SelectedItem=FieldTab;
    });

    private void FlightChanged(object sender,SelectionChangedEventArgs args)
    {
        if (syncingFlight || sender is not ComboBox {SelectedItem:string name}) return;
        syncingFlight=true;
        if(sender!=FlightList && !InDraw(name))
        {
            settingFilters=true;
            DrawAge.SelectedIndex=DrawSex.SelectedIndex=0;
            settingFilters=false;
            FlightList.ItemsSource=flights.Select(d=>d.Name).ToArray();
            draftProject=-1;
            SaveDrawButton.IsEnabled=false;
            UpdatePlanningPreview();
        }
        FieldFlight.SelectedItem=FlightList.SelectedItem=HistoryFlight.SelectedItem=name;
        syncingFlight=false;
        if (Flight is {} d) selectedHeat=d.Next?.HeatId??d.Matches.LastOrDefault()?.HeatId??d.Qualifiers.LastOrDefault();
        Refresh();
    }

    private (int Size,int Count,bool Confirmed)? previewFormat;

    private int FieldCount(Division d) => d.Seeds.Length>0 ? d.Seeds.Length :
        RoundsClosed(d) ? Table(d).Length : d.OriginalStarts.Length;

    private void RefreshFlight(JsonElement snapshot)
    {
        RefreshRosterActions();
        if (reportInfo.SnowboardMixedTeam || picks.Any(p=>p.Athlete.Division!="")) ShowTeams(snapshot.GetProperty("teams").Deserialize<MixedEntry[]>(Wire.Json)!);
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
            FieldFlight.ItemsSource=HistoryFlight.ItemsSource=names;
            FlightList.ItemsSource=names.Where(InDraw).ToArray();
            FlightList.SelectedItem=FieldFlight.SelectedItem=HistoryFlight.SelectedItem=chosen;
            syncingFlight=false;
            if (running!=null || active?.Phase==HeatPhase.MixedTeam) selectedHeat=active!.Id;
            else if (first && active==null) selectedHeat=Flight?.Matches.LastOrDefault()?.HeatId??Flight?.Qualifiers.LastOrDefault();
            if (!OverviewTab.IsSelected && previous!=null && flights.Any(f=>f.Matches.Any(m=>m.HeatId==previous && m.Order.Length>0)))
                WorkspaceTabs.SelectedItem=FieldTab;
        }
        if (Flight is not {} d) return;
        int countForDraw=FieldCount(d);
        int size=d.Format(countForDraw);
        if(previewFormat!=(size,countForDraw,d.Seeds.Length>0))
        {
            previewFormat=(size,countForDraw,d.Seeds.Length>0);
            BracketTitle.Text=(d.Seeds.Length==0?"推荐 · ":"已确认 · ")+Division.Describe(size,countForDraw);
            BracketPreviewGrid.ItemsSource=size==0 ? Array.Empty<PreviewBracketRow>() :
                Division.UsesQhr(size)?new[]{new PreviewBracketRow(1,3,4,5,size==6?6:null)}:
                Division.Bracket(size).Select((r,i)=>new PreviewBracketRow(i+1,r[0],r[1],
                    r[2]<=countForDraw?r[2]:null,r[3]<=countForDraw?r[3]:null)).ToArray();
        }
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
            DrawPreviewHeading.Text=$"已确认出发单 · {rows.Count(r=>InDraw(r.Division))} 人{(d.TwoRuns?" · 单板两轮取最佳，打印和导出含两轮顺序":"")}";
        }
        UpdateDrawButtons();
        ShowBracket.IsEnabled=InDraw(d.Name);
        BracketPreviewGrid.Visibility=InDraw(d.Name)?Visibility.Visible:Visibility.Hidden;
        if(!InDraw(d.Name)) { BracketTitle.Text="请选择已抽签的小项"; previewFormat=null; }
        FlightBar.Visibility=PlanningProject.SelectedIndex!=2 && FlightList.Items.Count>0?Visibility.Visible:Visibility.Collapsed;
        var pk=d.Seeds.Length>0;
        var current=running==d && !pk;
        var done=d.Qualifiers.Count-(current?1:0);
        int slot=current?d.Qualifiers.IndexOf(active!.Id):done;
        int count=d.TwoRuns?d.OriginalStarts.Length:d.Starts.Length;
        string progress=slot<done?$"{d.StartLabel(slot)} 重跑":d.TwoRuns?$"第 {(slot<count?1:2)} 轮 · 完成 {Math.Clamp(done-(slot<count?0:count),0,count)}/{count}":$"完成 {done}/{count}";
        RepeatFlight.Visibility=!pk && done>0 && active==null?Visibility.Visible:Visibility.Collapsed;
        DrawFilters.IsEnabled=FieldFlight.IsEnabled=FlightList.IsEnabled=running==null;
        if (running!=null) HistoryFlight.IsEnabled=false;
        else HistoryFlight.IsEnabled=true;
        string Person(string id) => $"{all[id].Bib} {all[id].Name}";
        FlightStatus.ToolTip=current && d.Paused?"暂停期间仍保留硬件信号":null;
        FlightStart.Content=pk?"进入 PK 赛":current?"继续本组":"开始资格赛";
        FlightStart.IsEnabled=(active==null || running==d) && (pk?d.Next!=null:done<d.Starts.Length);
        PauseRotation.Visibility=scheduled && current?Visibility.Visible:Visibility.Collapsed;
        PauseRotation.Content=d.Paused?"恢复轮转":"暂停轮转";
        ReviewSeeds.Content=pk?"PK 晋级对阵树":"核对晋级与编排";
        FlightStatus.Text=pk ? d.Next is {} m ? $"{m.Label}　"+string.Join("　",m.Ids.Select(Person)):"比赛完成，点击「PK 晋级对阵树」查看最终排名"
            : $"{progress}　"+(slot<d.Starts.Length?$"当前 {Person(d.Starts[slot])} {all[d.Starts[slot]].Team}　":Division.Describe(size,countForDraw)+"　")+
            (done+1<d.Starts.Length?$"下一位 {(d.TwoRuns && done+1==count?"第 2 轮 ":"")}{Person(d.Starts[done+1])}　":"")+
            (done>0 && runs.FirstOrDefault(r=>r.HeatId==d.Qualifiers[done-1]) is {} last ?
                $"上一位 {Person(last.Athlete.Id)} "+(last.ElapsedUs is long us?last.Profile!.Display(us)+" 秒":StateName(last.State)):"");
    }

    private void RepeatStart(object sender,RoutedEventArgs args)
    {
        if (Flight is not {} d) return;
        var list=new ListBox();
        var items=d.Qualifiers.Select(id=>runs.Single(r=>r.HeatId==id)).ToArray();
        list.ItemsSource=items.Select((r,i)=>$"{d.StartLabel(i)}　{r.Athlete.Bib}　{r.Athlete.Name}　{StateName(r.State)}").ToArray();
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
        detailedTiming=false;
        selectedHeat=hub.StartFlight(d.Name,new TimingProfile(((PrecisionChoice)PrecisionList.SelectedItem).Unit,
            ((RoundingChoice)RoundingList.SelectedItem).Mode,ProfileConfirmed.IsChecked==true));
        WorkspaceTabs.SelectedItem=FieldTab;
    });
    private void PauseFlight(object sender,RoutedEventArgs args) => Act(()=>hub.ToggleRotation(Flight!.Name));

    private bool RoundsClosed(Division d) => d.Qualifiers.Count==d.Starts.Length &&
        !d.Qualifiers.Except(heats.Where(h=>!h.Deleted && h.State==HeatState.Closed).Select(h=>h.Id)).Any();

    private QualificationPlace[] Table(Division d) => QualificationPlace.Calculate(heats.Where(h=>d.Qualifiers.Contains(h.Id)),runs,d.Quota,d);

    private void CheckSeeds(object sender,RoutedEventArgs args)
    {
        if (Flight is not {} d) return;
        if (d.Seeds.Length>0) { OpenBracket(sender,args); return; }
        var table=Table(d);
        if(!RoundsClosed(d))
        { MessageBox.Show(this,"请完成本小项全部资格赛后再确认晋级。"); return; }
        var options=d.Options(table.Length);
        if(options.Length==0)
        { MessageBox.Show(this,$"{d.Name} 仅有 {table.Length} 人取得有效成绩，暂不生成对阵，请交赛事方裁定。"); return; }
        int size=options[0];
        var order=table.ToList();
        var list=new ListBox { FontSize=16 };
        var panel=new DockPanel { Margin=new Thickness(16) };
        var bar=new WrapPanel();
        DockPanel.SetDock(bar,Dock.Bottom);
        panel.Children.Add(bar);
        var header=new StackPanel { Margin=new Thickness(0,0,0,12) };
        DockPanel.SetDock(header,Dock.Top);
        header.Children.Add(new TextBlock {Text=$"{d.Name} · 有效成绩 {table.Length} 人",FontSize=20,FontWeight=FontWeights.Bold});
        var selector=new ComboBox {FontSize=16,Margin=new Thickness(0,10,0,6),
            ItemsSource=options.Select((n,i)=>(i==0?"推荐　":"备选　")+Division.Describe(n,table.Length)).ToArray(),
            SelectedIndex=0, Visibility=options.Length>1?Visibility.Visible:Visibility.Collapsed};
        header.Children.Add(selector);
        var detail=new TextBlock {FontSize=15,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,6,0,0)};
        header.Children.Add(detail);
        panel.Children.Add(header);
        panel.Children.Add(list);
        var dialog=new Window { Owner=this, Title="核对晋级与编排 · 并列由赛事方裁定",
            Width=720,Height=Math.Min(740,SystemParameters.WorkArea.Height),WindowStartupLocation=WindowStartupLocation.CenterOwner,Content=panel };
        void Add(string text,Action action)
        {
            var button=new Button { Content=text,Margin=new Thickness(4) };
            button.Click+=(_,_)=>action();
            bar.Children.Add(button);
        }
        {
            void Render()
            {
                bool qhr=Division.UsesQhr(size);
                int places=Math.Min(table.Length,size);
                var heats=qhr?Array.Empty<int[]>():Division.Bracket(size);
                detail.Text=(options.Length==1?"推荐 · "+Division.Describe(size,table.Length)+"　":"")+
                    (qhr?"计时资格赛后加赛一场 QHR，前两名晋级。":
                    size==4?"按决赛过线顺序排名。":
                    "首轮各组人数　"+string.Join(" / ",heats.Select(h=>h.Count(n=>n<=places)))+"　每组前两名晋级。"+
                    (size==16 && places<12?"两人组仍须比赛并确认名次。":""));
                string Route(int i)=>i>=places?"未晋级":qhr?(i<2?"直通决赛":"参加 QHR"):
                    size==4?"决赛":$"第 {Array.FindIndex(heats,h=>h.Contains(i+1))+1} 组";
                list.ItemsSource=order.Select((p,i)=>$"{i+1}　{Route(i)}　原第 {p.Rank} 名　{p.Run.Athlete.Bib}　{p.Run.Athlete.Name}　{p.Run.Athlete.Team}　{p.Run.Profile!.Display(p.Run.ElapsedUs!.Value)} 秒"+(d.TwoRuns?$"　第一轮 {QualificationPlace.Display(p.First)}　第二轮 {QualificationPlace.Display(p.Second)}":"")).ToArray();
            }
            selector.SelectionChanged+=(_,_)=>{if(selector.SelectedIndex>=0){size=options[selector.SelectedIndex];Render();}};
            void Move(int diff)
            {
                int i=list.SelectedIndex,j=i+diff;
                if (i<0||j<0||j>=order.Count) return;
                (order[i],order[j])=(order[j],order[i]); Render(); list.SelectedIndex=j; list.ScrollIntoView(list.SelectedItem);
            }
            Render();
            Add("上移",()=>Move(-1)); Add("下移",()=>Move(1));
            Add("确认并生成对阵树",()=>
            {
                if (order.GroupBy(p=>p.Rank).Any(g=>g.Count()>1 && g.Key<=size) &&
                    MessageBox.Show(dialog,"有并列成绩，赛事方已确认当前种子顺序？","裁定",MessageBoxButton.YesNo)!=MessageBoxResult.Yes) return;
                try
                {
                    hub.SeedDivision(d.Name,order.Take(size).Select(p=>p.Run.Athlete.Id).ToArray(),
                        table.Select(p=>p.Fingerprint).ToArray(),size);
                    dialog.Close(); Refresh(); WorkspaceTabs.SelectedItem=FieldTab; OpenBracket(sender,args);
                }
                catch(Exception e){MessageBox.Show(dialog,e.Message);}
            });
        }
        Add("关闭",()=>dialog.Close());
        dialog.ShowDialog();
    }

    private IEnumerable<PreviewStartRow> ScheduleRows()
    {
        var preview=DrawPreviewGrid.Items.OfType<PreviewStartRow>();
        if(SaveDrawButton.IsEnabled || !flights.Any(d=>d.TwoRuns) || PlanningProject.SelectedIndex!=1)
            return preview;
        var all=picks.ToDictionary(p=>p.Athlete.Id,p=>p.Athlete);
        return flights.Where(d=>InDraw(d.Name)).SelectMany(d=>d.Starts.Select((id,i)=>
        {
            int n=d.OriginalStarts.Length;
            var a=all[id];
            return new PreviewStartRow(i%n+1,a.Bib,a.Name,a.Team,$"{d.Name} 第 {i/n+1} 轮");
        }));
    }

    private void PrintDraw(object sender,RoutedEventArgs args) => Act(()=>
    {
        var rows=ScheduleRows().ToArray();
        if (rows.Length==0) throw new DomainException("请先抽签");
        bool preview=SaveDrawButton.IsEnabled || flights.Length==0;
        ShowLists(rows.Select(r=>new SheetRow(r.Division,"资格赛出发顺序",r.Order.ToString(),r.Bib,r.Name,r.Team,"","")),
            false,preview?"出发顺序（预览）":"出发顺序");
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
            foreach (var r in ScheduleRows()) Row(r.Division,r.Order.ToString(),r.Bib,r.Name,r.Team);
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
            if(d.TwoRuns)
                foreach(var r in runs.Where(r=>r.HeatId!=null && d.Qualifiers.Contains(r.HeatId)))
                    Row(d.Name,d.StartLabel(d.Qualifiers.IndexOf(r.HeatId!)),"",r.Athlete.Bib,r.Athlete.Name,r.Athlete.Team,QualificationPlace.Display(r),"","");
            foreach (var p in table)
            {
                var a=p.Run.Athlete;
                int seed=Array.IndexOf(d.Seeds,a.Id);
                Row(d.Name,d.TwoRuns?"资格赛最佳":"资格赛",p.Rank.ToString(),a.Bib,a.Name,a.Team,p.Run.Profile!.Display(p.Run.ElapsedUs!.Value),seed<0?"":(seed+1).ToString(),"");
            }
            if(!d.TwoRuns) foreach (var r in runs.Where(r=>r.HeatId!=null && d.Qualifiers.Contains(r.HeatId) && RaceEngine.RankOf(r,[])==null))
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
