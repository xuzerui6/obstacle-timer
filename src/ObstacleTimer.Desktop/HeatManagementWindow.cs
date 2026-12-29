using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Globalization;
using System.ComponentModel;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed class HeatManagementWindow : Window
{
    private readonly TimingHub hub;
    private readonly Action<string?> changed;
    private readonly Func<string, bool> confirm;
    private bool refreshing;
    private readonly DataGridTemplateColumn markColumn=new(){Header="选",Width=40};
    public Button SelectAll { get; }=new(){Content="全选"};
    public Button ClearAll { get; }=new(){Content="取消全选"};
    private readonly TextBlock selectedCount=new(){VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(8,0,0,0)};
    public DataGrid Groups { get; } = new() { SelectionMode = DataGridSelectionMode.Single, MinHeight = 150 };
    public TextBox GroupName { get; } = new() { MinWidth = 180, MaxLength = 80, ToolTip = "填写数字如3，或自定义名称如女子预赛" };
    public CheckBox DeletedOnly { get; } = new() { Content = "已删除组次", VerticalAlignment = VerticalAlignment.Center };
    public Button Rename { get; } = new() { Content = "保存组号/组名" };
    public Button Delete { get; } = new() { Content = "删除本组", Background = (System.Windows.Media.Brush)Application.Current.FindResource("StatusError"), Foreground = Brushes.White };
    public Button Restore { get; } = new() { Content = "恢复本组" };
    public TextBlock Status { get; } = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("StatusOk") };
    private Heat? Selected => (Groups.SelectedItem as HeatPick)?.Heat;

    public HeatManagementWindow(TimingHub hub, string? selectedId, Action<string?> changed, Func<string, bool>? confirm = null)
    {
        this.hub = hub; this.changed = changed;
        this.confirm = confirm ?? (text => MessageBox.Show(this, text, "删除组次", MessageBoxButton.YesNo,
            MessageBoxImage.Question) == MessageBoxResult.Yes);
        Title = "管理组次"; Width = 700; Height = 520; MinWidth = 540; MinHeight = 380;

        Style = (Style)Application.Current.FindResource(typeof(Window));
        FontFamily = new FontFamily("Microsoft YaHei UI"); FontSize = 13;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var layout = new Grid { Margin = new Thickness(14) };
        foreach (var height in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto })
            layout.RowDefinitions.Add(new RowDefinition { Height = height });
        var top = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var refresh = new Button { Content = "刷新列表", Padding = new Thickness(9, 5, 9, 5) };
        refresh.Click += (_, _) => Refresh(Selected?.Id, preserveName: true);
        top.Children.Add(refresh); top.Children.Add(SelectAll); top.Children.Add(ClearAll); top.Children.Add(DeletedOnly);top.Children.Add(selectedCount); layout.Children.Add(top);
        var checkbox=new FrameworkElementFactory(typeof(CheckBox));
        checkbox.SetBinding(CheckBox.IsCheckedProperty,new Binding(nameof(HeatPick.Checked)){Mode=BindingMode.TwoWay,UpdateSourceTrigger=UpdateSourceTrigger.PropertyChanged});
        checkbox.SetValue(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Center);
        markColumn.CellTemplate=new DataTemplate{VisualTree=checkbox};Groups.Columns.Add(markColumn);
        SelectAll.Click+=(_,_)=>{foreach(var pick in Groups.Items.OfType<HeatPick>())pick.Checked=true;UpdateMarks();};
        ClearAll.Click+=(_,_)=>{foreach(var pick in Groups.Items.OfType<HeatPick>())pick.Checked=false;UpdateMarks();};
        Groups.Columns.Add(new DataGridTextColumn { Header = "组号 / 组名", Binding = new Binding("Heat.Name"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        Groups.Columns.Add(new DataGridTextColumn { Header = "人数", Binding = new Binding("Heat.RunIds.Count"), Width = 65 });
        Groups.Columns.Add(new DataGridTextColumn { Header = "状态", Binding = new Binding("Heat.State") { Converter = new HeatStateLabel() }, Width = 85 });
        Groups.Columns.Add(new DataGridTextColumn { Header = "创建时间", Binding = new Binding("Heat.CreatedAt") { Converter = new LocalDateLabel() }, Width = 120 });
        Groups.Columns.Add(new DataGridTextColumn { Header = "自动清除", Binding = new Binding("PurgeLabel"), Width = 110 });
        Grid.SetRow(Groups, 1); layout.Children.Add(Groups);
        var editor = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var label = new TextBlock { Text = "组号 / 组名", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        editor.Children.Add(label); editor.Children.Add(GroupName); Grid.SetRow(editor, 2); layout.Children.Add(editor);
        var actions = new WrapPanel(); foreach (var button in new[] { Rename, Delete, Restore }) actions.Children.Add(button);
        Grid.SetRow(actions, 3); layout.Children.Add(actions); Grid.SetRow(Status, 4); layout.Children.Add(Status);
        Content = layout;
        Groups.SelectionChanged += (_, _) => { if (!refreshing) SelectionChanged(); };
        DeletedOnly.Checked += (_, _) => Refresh(null);
        DeletedOnly.Unchecked += (_, _) => Refresh(null);
        Rename.Click += (_, _) => Apply(heat => hub.RenameHeat(heat.Id, heat.Version, GroupName.Text), "组号 / 组名已保存");
        Delete.Click += (_, _) =>
        {
            var marked=Groups.Items.OfType<HeatPick>().Where(p=>p.Checked).Select(p=>p.Heat).ToArray();
            var targets=marked.Length>0?marked:Selected is {} one?[one]:[];
            if(targets.Length==0||!this.confirm($"确定删除所选的 {targets.Length} 组吗？\n{string.Join("、",targets.Take(8).Select(h=>h.Name))}\n\n原始成绩、录像和历史保留30天，可在“已删除组次”中恢复；30天后自动永久清除。"))return;
            try{hub.DeleteHeats(targets.Select(h=>new TimingHub.HeatSelection(h.Id,h.Version)).ToArray());changed(null);Refresh(null);Status.Text=$"{targets.Length}组已删除；可在已删除组次中恢复";Status.Foreground=(System.Windows.Media.Brush)Application.Current.FindResource("StatusOk");}
            catch(Exception error){Status.Text=error.Message;Status.Foreground=(System.Windows.Media.Brush)Application.Current.FindResource("StatusPending");}
        };
        Restore.Click += (_, _) => Apply(heat => hub.RestoreHeat(heat.Id, heat.Version, GroupName.Text), "本组已恢复，原成绩和原片保留");
        Refresh(selectedId);
    }

    private void Refresh(string? id, bool preserveName = false)
    {
        string draft = GroupName.Text;
        refreshing = true;
        var marked=Groups.Items.OfType<HeatPick>().Where(p=>p.Checked).Select(p=>p.Heat.Id).ToHashSet();
        var rows=hub.ManagedHeats().Where(h=>h.Deleted==(DeletedOnly.IsChecked==true)).Reverse().Select(h=>new HeatPick(h){Checked=marked.Contains(h.Id)}).ToArray();
        foreach(var row in rows)row.PropertyChanged+=(_,_)=>UpdateMarks();
        Groups.ItemsSource=rows;
        Groups.SelectedItem=rows.FirstOrDefault(p=>p.Heat.Id==id)??rows.FirstOrDefault();
        refreshing = false; SelectionChanged();
        if (preserveName) GroupName.Text = draft;
    }
    private void SelectionChanged()
    {
        var heat = Selected; GroupName.Text = heat?.Name ?? "";
        Rename.IsEnabled = Delete.IsEnabled = heat is { Deleted: false };
        Restore.IsEnabled = heat is { Deleted: true };
        Rename.Visibility = Delete.Visibility = DeletedOnly.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        Restore.Visibility = DeletedOnly.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SelectAll.Visibility=ClearAll.Visibility=markColumn.Visibility=DeletedOnly.IsChecked==true?Visibility.Collapsed:Visibility.Visible;
        UpdateMarks();
    }
    private void Apply(Action<Heat> action, string message)
    {
        if (Selected is not { } heat) return;
        try
        {
            action(heat); changed(heat.Id);
            Refresh(heat.Id); Status.Text = message;
        }
        catch (Exception error) { Status.Text = error.Message; }
    }
    private void UpdateMarks()
    {
        int count=Groups.Items.OfType<HeatPick>().Count(p=>p.Checked);
        selectedCount.Text=DeletedOnly.IsChecked==true?"":$"已选 {count} 组";
        Delete.Content=count>0?$"删除所选（{count}组）":"删除本组";
        Delete.IsEnabled=DeletedOnly.IsChecked!=true&&(count>0||Selected!=null);
    }
    private sealed class HeatPick(Heat heat):INotifyPropertyChanged
    {
        public Heat Heat{get;}=heat;private bool selected;
        public string PurgeLabel => Heat.DeletedAt is { } deleted
            ? $"{Math.Max(0, (int)Math.Ceiling((deleted + RaceEngine.DeletedHeatRetention - DateTimeOffset.UtcNow).TotalDays))} 天后清除"
            : "";
        public bool Checked{get=>selected;set{if(selected==value)return;selected=value;PropertyChanged?.Invoke(this,new(nameof(Checked)));}}
        public event PropertyChangedEventHandler? PropertyChanged;
    }
    private sealed class HeatStateLabel : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
        {
            HeatState.Preparing => "准备中", HeatState.Ready => "录像就绪", HeatState.Armed => "待发令",
            HeatState.Running => "正在比赛", HeatState.Pending => "待核查", _ => "已结束"
        };
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }
    private sealed class LocalDateLabel : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is DateTimeOffset time ? time.LocalDateTime.ToString("MM/dd HH:mm", culture) : "";
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
