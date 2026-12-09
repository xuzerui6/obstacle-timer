using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Globalization;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed class HeatManagementWindow : Window
{
    private readonly TimingHub hub;
    private readonly Action<string?> changed;
    private readonly Func<string, bool> confirm;
    private bool refreshing;
    public DataGrid Groups { get; } = new() { SelectionMode = DataGridSelectionMode.Single, MinHeight = 150 };
    public TextBox GroupName { get; } = new() { MinWidth = 180, MaxLength = 80, ToolTip = "填写数字如3，或自定义名称如女子预赛" };
    public CheckBox DeletedOnly { get; } = new() { Content = "已删除组次", VerticalAlignment = VerticalAlignment.Center };
    public Button Rename { get; } = new() { Content = "保存组号/组名" };
    public Button Delete { get; } = new() { Content = "删除本组", Background = Brushes.DarkSlateGray, Foreground = Brushes.White };
    public Button Restore { get; } = new() { Content = "恢复本组" };
    public TextBlock Status { get; } = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Foreground = Brushes.LightGreen };
    private Heat? Selected => Groups.SelectedItem as Heat;

    public HeatManagementWindow(TimingHub hub, string? selectedId, Action<string?> changed, Func<string, bool>? confirm = null)
    {
        this.hub = hub; this.changed = changed;
        this.confirm = confirm ?? (text => MessageBox.Show(this, text, "删除组次", MessageBoxButton.YesNo,
            MessageBoxImage.Question) == MessageBoxResult.Yes);
        Title = "管理组次"; Width = 700; Height = 520; MinWidth = 540; MinHeight = 380;
        Background = new SolidColorBrush(Color.FromRgb(11, 20, 28)); Foreground = Brushes.White;
        FontFamily = new FontFamily("Microsoft YaHei UI"); FontSize = 13;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var layout = new Grid { Margin = new Thickness(14) };
        foreach (var height in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto })
            layout.RowDefinitions.Add(new RowDefinition { Height = height });
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var refresh = new Button { Content = "刷新列表", Padding = new Thickness(9, 5, 9, 5) };
        refresh.Click += (_, _) => Refresh(Selected?.Id, preserveName: true);
        top.Children.Add(refresh); top.Children.Add(DeletedOnly); layout.Children.Add(top);
        Groups.Columns.Add(new DataGridTextColumn { Header = "组号 / 组名", Binding = new Binding(nameof(Heat.Name)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        Groups.Columns.Add(new DataGridTextColumn { Header = "人数", Binding = new Binding("RunIds.Count"), Width = 65 });
        Groups.Columns.Add(new DataGridTextColumn { Header = "状态", Binding = new Binding(nameof(Heat.State)) { Converter = new HeatStateLabel() }, Width = 85 });
        Groups.Columns.Add(new DataGridTextColumn { Header = "创建时间", Binding = new Binding(nameof(Heat.CreatedAt)) { Converter = new LocalDateLabel() }, Width = 120 });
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
            if (Selected is not { } heat || !this.confirm($"确定删除“{heat.Name}”吗？\n\n删除后不再出现在日常组次、录像列表和排名中。原始成绩、录像和历史保留，可在“已删除组次”中恢复。")) return;
            Apply(h => hub.DeleteHeat(h.Id, h.Version), "本组已删除；可在已删除组次中恢复");
        };
        Restore.Click += (_, _) => Apply(heat => hub.RestoreHeat(heat.Id, heat.Version, GroupName.Text), "本组已恢复，原成绩和原片保留");
        Refresh(selectedId);
    }

    private void Refresh(string? id, bool preserveName = false)
    {
        string draft = GroupName.Text;
        refreshing = true;
        Groups.ItemsSource = hub.ManagedHeats().Where(h => h.Deleted == (DeletedOnly.IsChecked == true)).Reverse().ToArray();
        Groups.SelectedItem = Groups.Items.OfType<Heat>().FirstOrDefault(h => h.Id == id) ?? Groups.Items.OfType<Heat>().FirstOrDefault();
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
