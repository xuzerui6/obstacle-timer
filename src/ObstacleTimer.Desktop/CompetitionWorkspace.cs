using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public partial class MainWindow
{
    private bool switchingCompetition;

    private void InitializeCompetitionWorkspace(bool showSettings = false)
    {
        DisplayCompetitionInformation(hub.ReadCompetitionInformation());
        LibraryPath.Text = (Application.Current as App)?.CompetitionLibrary ?? hub.DataDirectory;
        CompetitionDirectoryLabel.Text = hub.DataDirectory;
        if (showSettings)
            WorkspaceTabs.SelectedItem = WorkspaceSettingsTab;
    }

    private void DisplayCompetitionInformation(CompetitionInformation information)
    {
        CompetitionDetails.Populate(information);
        ApplyCompetition(information);
        string title = information.Name.Length > 0 ? information.Name : "未命名赛事";
        CurrentCompetitionLabel.Text = title;
        Title = $"障碍竞速 · {title}" + (hub.DesktopPreview ? " · 离线预览" : "");
        var items = new[]
        {
            information.Date?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            information.StartTime?.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            information.Venue,
            information.TechnicalDelegate.Length == 0 ? null : $"技术代表 {information.TechnicalDelegate}",
            information.Weather
        };
        OverviewCompetitionMeta.Text = string.Join("  ·  ", items.Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    private void SaveCompetitionDetails(object sender, RoutedEventArgs args) => Act(() =>
    {
        var information = CompetitionDetails.Read();
        hub.SaveCompetitionInformation(information);
        DisplayCompetitionInformation(information);
    });

    private async void CreateCompetition(object sender, RoutedEventArgs args)
    {
        if (Application.Current is not App app) return;
        try
        {
            hub.EnsureCompetitionCanSwitch();
            var information = PromptForNewCompetition();
            if (information is null) return;
            string directory = CompetitionInformation.Create(app.CompetitionLibrary, information);
            await app.SwitchCompetitionAsync(this, directory);
        }
        catch (Exception error)
        {
            ShowCompetitionError(error.Message);
        }
    }

    private async void OpenCompetition(object sender, RoutedEventArgs args)
    {
        if (Application.Current is not App app) return;
        try
        {
            hub.EnsureCompetitionCanSwitch();
            var picker = new OpenFileDialog
            {
                Title = "打开赛事数据库", Filter = "计时赛事数据库 (timing.sqlite)|timing.sqlite",
                InitialDirectory = Directory.Exists(app.CompetitionLibrary) ? app.CompetitionLibrary : hub.DataDirectory
            };
            if (picker.ShowDialog(this) != true) return;
            await app.SwitchCompetitionAsync(this, CompetitionInformation.ResolveDatabase(picker.FileName));
        }
        catch (Exception error)
        {
            ShowCompetitionError(error.Message);
        }
    }

    private CompetitionInformation? PromptForNewCompetition()
    {
        var editor = new CompetitionEditor();
        var validation = new TextBlock { Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("StatusError"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        var cancel = new Button { Content = "取消", IsCancel = true, Style = (Style)FindResource("WorkspaceSecondaryButton") };
        var save = new Button { Content = "创建并打开", IsDefault = true };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        footer.Children.Add(cancel);
        footer.Children.Add(save);
        var stack = new StackPanel { Margin = new Thickness(20) };
        stack.Children.Add(editor);
        stack.Children.Add(validation);
        stack.Children.Add(footer);
        var window = new Window
        {
            Owner = this, Title = "新建赛事", WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 760, Height = 660, MinWidth = 620, MinHeight = 480, ShowInTaskbar = false,
            Background = System.Windows.Media.Brushes.White, Foreground = Foreground, FontFamily = FontFamily,
            Content = new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        window.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/ObstacleTimer;component/RaceWorkspaceStyles.xaml", UriKind.Relative)
        });
        CompetitionInformation? result = null;
        window.Loaded += (_, _) => editor.FocusName();
        save.Click += (_, _) =>
        {
            try
            {
                result = editor.Read();
                if (!result.SkiCross && !result.SnowboardCross) throw new DomainException("请选择单板或双板");
                window.DialogResult = true;
            }
            catch (DomainException error) { validation.Text = error.Message; }
        };
        return window.ShowDialog() == true ? result : null;
    }

    internal async Task PrepareForCompetitionSwitchAsync()
    {
        if (switchingCompetition)
            throw new DomainException("正在切换赛事，请稍候");
        switchingCompetition = true;
        IsEnabled = false;
        try
        {
            if (PhoneMonitor.BrowserCreated && !await PhoneMonitor.SaveDraftAsync())
                throw new DomainException("判读草稿尚未确认保存，请先完成保存");
            hub.EnsureCompetitionCanSwitch();
            fieldStatusTimer.Stop();
            liveClockTimer.Stop();
        }
        catch
        {
            switchingCompetition = false;
            IsEnabled = true;
            throw;
        }
    }

    internal void CloseAfterCompetitionSwitch()
    {
        closingAfterDraft = true;
        Close();
    }

    internal void ShowCompetitionError(string message)
    {
        MessageLabel.Text = message;
        MessageBox.Show(this, message, "赛事管理", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
