using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public partial class MainWindow
{
    private void ImportExcel(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter="Excel 分组名单 (*.xlsx)|*.xlsx", Title="导入名单 · 组次、号码、姓名、单位（选填）" };
        if (dialog.ShowDialog(this)!=true) return;
        try
        {
            using var file = dialog.OpenFile();
            var groups = ExcelRoster.Read(file);
            string preview = string.Join("\n",groups.Take(10).Select(g=>g.Label+"    "+
                string.Join("、",g.Entries.Take(3).Select(r=>r.Bib+" "+r.Name))+(g.Entries.Length>3?" …":"")));
            if (MessageBox.Show(this,$"共 {groups.Length} 组，{groups.Sum(g=>g.Entries.Length)} 人\n\n{preview}\n\n导入名单后选择组次，核对人员再准备比赛。",
                "名单预览", MessageBoxButton.OKCancel,MessageBoxImage.Information)!=MessageBoxResult.OK) return;
            hub.ImportRoster(groups);
            Refresh();
            RosterGroups.ItemsSource=groups;
            RosterGroups.Visibility=Visibility.Visible;
            RosterGroups.SelectedIndex=0;
            UpdateActionButtons();
        }
        catch(Exception ex) { MessageBox.Show(this,ex.Message,"请检查名单",MessageBoxButton.OK,MessageBoxImage.Warning); }
    }

    private void SelectRoster(object sender, SelectionChangedEventArgs e)
    {
        if (RosterGroups.SelectedItem is not RosterGroup group) return;
        var selected = group.Entries.Select(r=>r.Bib).ToHashSet();
        AthleteSearch.Clear();
        foreach (var pick in picks) pick.Selected=selected.Contains(pick.Athlete.Bib);
        HeatName.Text=group.Name;
        UpdateAthleteSelectionCount();
        MessageLabel.Text=heats.Any(h=>!h.Deleted && h.Name==group.Name)
            ? "已有同名组次，请核对并修改新组名称" : $"已选 {group.Label}，请核对名单";
    }

    private void PrepareNextRoster(object sender, RoutedEventArgs e) => Act(() =>
    {
        var current=RequireHeat();
        var group=RosterGroups.SelectedItem as RosterGroup ?? throw new DomainException("请选择下一组名单");
        var ids=picks.Where(p=>p.Selected).Select(p=>p.Athlete.Id).ToArray();
        var name=HeatName.Text;
        if (current.Name==name && RosterGroups.SelectedIndex+1<RosterGroups.Items.Count)
        {
            group=(RosterGroup)RosterGroups.Items[RosterGroups.SelectedIndex+1];
            var bibs=group.Entries.Select(r=>r.Bib).ToHashSet();
            ids=picks.Where(p=>bibs.Contains(p.Athlete.Bib)).Select(p=>p.Athlete.Id).ToArray();
            name=group.Name;
        }
        if (current.Name==name || string.IsNullOrWhiteSpace(name)) throw new DomainException("请选择下一组名单");
        var profile=new TimingProfile(((PrecisionChoice)PrecisionList.SelectedItem).Unit,
            ((RoundingChoice)RoundingList.SelectedItem).Mode, ProfileConfirmed.IsChecked==true);
        selectedHeat=hub.PrepareNextGroup(current.Id,current.Version,ids,name,profile).Id;
        RosterGroups.SelectedItem=group;
        FieldTab.IsSelected=true;
    });
}
