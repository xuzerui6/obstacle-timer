using System.IO;
using System.Net;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public partial class MainWindow
{
    private CompetitionInformation reportInfo=CompetitionInformation.Empty;
    private string ReportSport => reportInfo.SnowboardCross ? "单板障碍追逐 · SBX" :
        reportInfo.SkiCross ? "自由式障碍追逐 · SX" : "障碍追逐";
    private string ReportTitle => string.Join(" · ",new[]{Flight?.Name,
        QualifiedOnly.IsChecked==true?"资格赛晋级名单":"资格赛成绩",
        Flight?.Seeds.Length>0?"晋级已确认":"暂定"}.Where(s=>!string.IsNullOrEmpty(s)));

    private void ReportGridResized(object sender,SizeChangedEventArgs args)=>FitReportColumns();

    private void FitReportColumns()
    {
        if(SheetHeader?.Visibility!=Visibility.Visible || ResultsGrid.ActualWidth<1) return;
        double free=ResultsGrid.ActualWidth-28-ResultsGrid.Columns
            .Where(c=>c.Visibility==Visibility.Visible && c!=SheetName && c!=SheetTeam).Sum(c=>c.MinWidth);
        SheetName.Width=new DataGridLength(Math.Max(130,Math.Floor(free*.48)));
        SheetTeam.Width=new DataGridLength(Math.Max(130,Math.Floor(free*.52)));
    }

    private void UpdateQualificationSheet(ResultRow[] rows,bool replaced)
    {
        bool show=QualificationOnly.IsChecked==true;
        if(replaced || show!=(SheetHeader.Visibility==Visibility.Visible))
        {
            int split=ResultsGrid.Columns.IndexOf(QualificationColumn);
            for(int i=0;i<ResultsGrid.Columns.Count;i++)
                ResultsGrid.Columns[i].Visibility=(i<=split)==show?Visibility.Visible:Visibility.Collapsed;
            SheetHeader.Visibility=ReportButton.Visibility=show?Visibility.Visible:Visibility.Collapsed;
            ResultsGrid.CanUserReorderColumns=!show;
            var groups=CollectionViewSource.GetDefaultView(ResultsGrid.ItemsSource)?.GroupDescriptions;
            if(groups!=null)
            {
                if(show && groups.Count==0) groups.Add(new PropertyGroupDescription(nameof(ResultRow.Advancement)));
                if(!show && groups.Count>0) groups.Clear();
            }
        }
        if(!show) return;
        SheetOne.Visibility=SheetTwo.Visibility=Flight?.TwoRuns==true?Visibility.Visible:Visibility.Collapsed;
        SheetBest.Header=Flight?.TwoRuns==true?"最佳 / 秒":"用时 / 秒";
        SheetYear.Visibility=rows.Any(r=>r.Year!="")?Visibility.Visible:Visibility.Collapsed;
        SheetCode.Visibility=rows.Any(r=>r.FisCode!="")?Visibility.Visible:Visibility.Collapsed;
        if(replaced) FitReportColumns();
        ReportButton.IsEnabled=rows.Length>0;
        SheetEvent.Text=CurrentCompetitionLabel.Text;
        SheetTitle.Text=ReportTitle;
        SheetDiscipline.Text=ReportSport;
        SheetVenue.Text=reportInfo.Venue;
        SheetDate.Text=string.Join("  ",new[]{reportInfo.Date?.ToString("yyyy-MM-dd"),reportInfo.StartTime?.ToString("HH:mm")});
        SheetCount.Text=$"{rows.Length} 人   {rows.Select(r=>r.Team).Where(s=>!string.IsNullOrWhiteSpace(s)).Distinct().Count()} 个单位";
    }

    private void ShowQualificationReport(object sender,RoutedEventArgs e)
    {
        Act(()=>
        {
            var rows=ResultsGrid.ItemsSource.Cast<ResultRow>().ToArray();
            if(rows.Length==0) throw new DomainException("暂无可打印的资格赛成绩");
            new QualificationPreview(ReportTitle,QualificationHtml(rows)){Owner=this}.ShowDialog();
        });
    }

    private string QualificationHtml(ResultRow[] rows)
    {
        var report=new CompetitionPrint(reportInfo);
        var people=picks.ToDictionary(p=>p.Athlete.Bib,p=>p.Athlete);
        var ties=rows.GroupBy(r=>r.Rank).Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet();
        report.Qualification(Flight?.Name??"",ReportTitle,Flight?.TwoRuns==true,
            rows.Select(r=>new CompetitionPrint.Qualifier(people.GetValueOrDefault(r.Bib)??new Athlete(r.Id,r.Bib,r.Name,r.Team),
            r.Advancement,r.Rank,r.RoundOne,r.RoundTwo,r.Time,r.Gap,ties.Contains(r.Rank) && int.TryParse(r.Rank,out _)?"*":"")));
        return report.Html();
    }
}

public sealed class QualificationPreview : Window
{
    private readonly WebView2 browser=new();
    private readonly Button pdf=new(){Content="导出 PDF",IsEnabled=false};
    private readonly Button print=new(){Content="打印",IsEnabled=false};

    public QualificationPreview(string title,string html)
    {
        Title=title;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        Width=Math.Min(940,SystemParameters.WorkArea.Width);
        Height=Math.Min(990,SystemParameters.WorkArea.Height);
        var panel=new DockPanel();
        var tools=new StackPanel {Orientation=Orientation.Horizontal,Margin=new Thickness(10)};
        tools.Children.Add(pdf);
        tools.Children.Add(print);
        tools.Children.Add(new TextBlock {Text="A4 纵向   ·   预览保留打开时的排名和筛选",VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(14,0,0,0)});
        DockPanel.SetDock(tools,Dock.Top);
        panel.Children.Add(tools);
        panel.Children.Add(browser);
        Content=panel;
        Closed+=(_,_)=>browser.Dispose();
        Loaded+=async (_,_) =>
        {
            try
            {
                string profile=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ObstacleTimer","ReportWebView");
                var env=await CoreWebView2Environment.CreateAsync(userDataFolder:profile);
                if(!IsVisible)return;
                await browser.EnsureCoreWebView2Async(env);
                if(!IsVisible)return;
                browser.CoreWebView2.Settings.IsScriptEnabled=false;
                browser.NavigationCompleted+=(_,args)=>pdf.IsEnabled=print.IsEnabled=args.IsSuccess;
                browser.NavigateToString(html);
            }
            catch(Exception ex){if(IsVisible)MessageBox.Show(this,ex.Message,"无法打开成绩单");}
        };
        print.Click+=(_,_)=>browser.CoreWebView2.ShowPrintUI(CoreWebView2PrintDialogKind.Browser);
        pdf.Click+=async (_,_) =>
        {
            var save=new SaveFileDialog {FileName=title.Replace(" · ","-"),Filter="PDF 文件|*.pdf",DefaultExt=".pdf"};
            if(save.ShowDialog(this)!=true)return;
            try
            {
                pdf.IsEnabled=print.IsEnabled=false;
                await SavePdf(save.FileName);
                if(IsVisible) MessageBox.Show(this,"已保存到 "+save.FileName,Title);
            }
            catch(Exception ex){if(IsVisible)MessageBox.Show(this,ex.Message,"导出失败");}
            finally{pdf.IsEnabled=print.IsEnabled=true;}
        };
    }

    public async Task SavePdf(string path)
    {
        var settings=browser.CoreWebView2.Environment.CreatePrintSettings();
        settings.PageWidth=210/25.4;
        settings.PageHeight=297/25.4;
        settings.MarginTop=settings.MarginBottom=settings.MarginLeft=settings.MarginRight=0;
        settings.ShouldPrintHeaderAndFooter=false;
        settings.ShouldPrintBackgrounds=true;
        if(!await browser.CoreWebView2.PrintToPdfAsync(path,settings))
            throw new IOException("无法保存 PDF，请检查文件是否已打开。");
    }
}
