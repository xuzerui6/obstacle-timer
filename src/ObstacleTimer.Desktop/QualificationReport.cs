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
        // Snapshot the filtered standings. Do not re-sort times or derive another cutoff for printing.
        var html=new StringBuilder("""
<!doctype html><html lang="zh-CN"><meta charset="utf-8">
<style>
@page{size:A4 portrait;margin:0}
*{box-sizing:border-box}body{background:#e6eaf1;margin:0;color:#10151c;font:10pt Arial,"Microsoft YaHei",sans-serif}
section{width:210mm;height:296mm;margin:12px auto;background:white;padding:13mm 11mm 10mm;display:flex;flex-direction:column}
header{text-align:center;border-top:1.5pt solid;border-bottom:1pt solid;padding:2.3mm 0;font-weight:bold}
h1{font-size:15pt;margin:0 0 1mm}h2{font-size:13pt;margin:0 0 1mm}
.head{display:grid;grid-template-columns:1fr 2.2fr 1fr;align-items:center;border-bottom:1pt solid;padding:2.5mm 0}
.center{text-align:center}small{font-size:8pt;letter-spacing:.65pt}
.right,td:nth-last-child(-n+2),th:nth-last-child(-n+2){text-align:right}
.info,footer{display:flex;justify-content:space-between;font-size:9pt;padding:2mm 0}
table{border-collapse:collapse;width:100%;table-layout:fixed;font-size:9.5pt}
thead{border:1pt solid}td,th{padding:0 1.5mm;text-align:left;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;height:6mm}
th{height:8mm}td:first-child,td.name,td.time{font-weight:bold}
td:first-child,th:first-child{text-align:center}
.group td{height:7mm;text-align:left;border-top:.7pt solid;letter-spacing:.25pt}
footer{border-top:1pt solid;margin-top:auto;font-size:8.5pt}
@media print{body{background:white}section{margin:0;break-after:page}section:last-child{break-after:auto}}
</style><body>
""");
        static string H(string s)=>WebUtility.HtmlEncode(s);
        var columns=new List<(string Title,string Width,Func<ResultRow,string> Get,string Style)>
        {
            ("排名","9%",r=>r.Rank,""),("号码","10%",r=>r.Bib,"")
        };
        if(rows.Any(r=>r.FisCode!=""))columns.Add(("FIS 编码","13%",r=>r.FisCode,""));
        columns.Add(("姓名","",r=>r.Name,"name"));
        columns.Add(("参赛单位","",r=>r.Team,""));
        if(rows.Any(r=>r.Year!=""))columns.Add(("出生年","10%",r=>r.Year,""));
        if(Flight?.TwoRuns==true)
        {
            html.Append("<style>table{font-size:8.5pt}td,th{padding:0 .6mm}td:nth-last-child(-n+4),th:nth-last-child(-n+4){text-align:right}</style>");
            columns.Add(("第一轮","11%",r=>r.RoundOne,""));
            columns.Add(("第二轮","11%",r=>r.RoundTwo,""));
            columns.Add(("最佳 / 秒","11%",r=>r.Time,"time"));
            columns[0]=("排名","6%",r=>r.Rank,"");
            columns[1]=("号码","7%",r=>r.Bib,"");
        }
        else columns.Add(("用时 / 秒","13%",r=>r.Time,"time"));
        columns.Add(("差距 / 秒","13%",r=>r.Gap,""));

        var pages=new List<StringBuilder>();
        int remaining=0;
        foreach(var group in rows.GroupBy(r=>r.Advancement))
        {
            int position=0;
            foreach(var r in group)
            {
                bool heading=position==0;
                if(remaining<(heading?2:1))
                {
                    pages.Add(new StringBuilder());
                    remaining=35;
                    heading=true;
                }
                var page=pages[^1];
                if(heading)
                {
                    string en=group.Key switch {"晋级"=>"Qualified","无有效成绩"=>"Not ranked","暂列"=>"Provisional","未晋级"=>"Not Qualified",_=>"Pending decision"};
                    page.Append($"<tr class=group><td colspan={columns.Count}>{H(group.Key)}　{en}　{group.Count()} 人{(position>0?"（续）":"")}</td></tr>");
                    remaining--;
                }
                page.Append("<tr>");
                foreach(var c in columns)
                {
                    var value=H(c.Get(r));
                    page.Append($"<td class='{c.Style}' title='{value}'>{value}</td>");
                }
                page.Append("</tr>");
                position++;
                remaining--;
            }
        }
        var now=DateTime.Now;
        for(int i=0;i<pages.Count;i++)
        {
            html.Append($"<section><header><h1>{H(SheetEvent.Text)}</h1>{H(reportInfo.Venue)}</header>");
            html.Append($"<div class=head><b>{H(ReportSport)}</b><div class=center><h2>{H(ReportTitle)}</h2><small>RESULTS QUALIFICATION</small></div>");
            html.Append($"<div class=right>{reportInfo.Date:yyyy-MM-dd}<br>{(reportInfo.StartTime.HasValue?"开始时间 "+reportInfo.StartTime.Value.ToString("HH:mm"):"")}</div></div>");
            html.Append($"<div class=info><b>{H(SheetCount.Text)}</b><span>差距按第一名计算　·　Timy3</span></div><table><thead><tr>");
            foreach(var c in columns)html.Append($"<th style='width:{c.Width}'>{c.Title}</th>");
            html.Append($"</tr></thead><tbody>{pages[i]}</tbody></table>");
            html.Append($"<footer><span>{H(reportInfo.Codex)}　Obstacle Timer</span><span>生成时间 {now:yyyy-MM-dd HH:mm}</span><span>第 {i+1} / {pages.Count} 页</span></footer></section>");
        }
        return html.Append("</body></html>").ToString();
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
                if(IsVisible) MessageBox.Show(this,"已保存到 "+save.FileName,"资格赛成绩单");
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
        if(!await browser.CoreWebView2.PrintToPdfAsync(path,settings))
            throw new IOException("无法保存 PDF，请检查文件是否已打开。");
    }
}
