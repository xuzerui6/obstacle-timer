using System.IO;
using System.Windows;

namespace ObstacleTimer.Desktop;

public partial class App : Application
{
    private TimingHub? hub;
    private Mutex? runningMarker;
    private string? recentCompetitionFile;
    private string libraryPreference = "";
    internal void SetLibrary(string path)
    {
        if (!Directory.Exists(path)) throw new ObstacleTimer.Core.DomainException("目录不可用");
        Directory.CreateDirectory(Path.GetDirectoryName(libraryPreference)!);
        File.WriteAllText(libraryPreference+".tmp",path);
        File.Move(libraryPreference+".tmp",libraryPreference,true);
        CompetitionLibrary = path;
    }
    internal string CompetitionLibrary { get; private set; } = "";
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            // Installer checks this marker and never closes a competition instance.
            bool desktopPreview = e.Args.Contains("--desktop-preview");
            if (desktopPreview)
                System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
            if (desktopPreview && e.Args.Contains("--headless"))
                throw new ArgumentException("桌面离线预览需要启动窗口");
            if(!desktopPreview && !e.Args.Contains("--simulate"))runningMarker=new Mutex(false,@"Local\ObstacleTimer.Desktop.Running");
            string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), desktopPreview ? "ObstacleTimerPreview" : "ObstacleTimer");
            int port = 8765;
            bool explicitData = false;
            for (int i = 0; i < e.Args.Length - 1; i++)
            {
                if (e.Args[i] == "--data") { data = e.Args[++i]; explicitData = true; }
                else if (e.Args[i] == "--workspace") { data = e.Args[++i]; explicitData = false; }
                else if (e.Args[i] == "--port") port = int.Parse(e.Args[++i]);
            }
            data = Path.GetFullPath(data);
            CompetitionLibrary = Path.Combine(data, "competitions");
            libraryPreference = Path.Combine(data,"competition-library.txt");
            if (File.Exists(libraryPreference) && !e.Args.Contains("--headless"))
            {
                try
                {
                    string path=File.ReadAllText(libraryPreference).Trim();
                    if (Path.IsPathFullyQualified(path) && Directory.Exists(path)) CompetitionLibrary=path;
                    else MessageBox.Show("赛事根目录不可用，本次使用默认目录。可在赛事设置重新选择。");
                }
                catch (Exception error) { MessageBox.Show("读取赛事根目录失败，使用默认目录。"+error.Message); }
            }
            if (!explicitData && !e.Args.Contains("--headless"))
            {
                recentCompetitionFile = Path.Combine(data, "last-competition.txt");
                if (File.Exists(recentCompetitionFile))
                {
                    string previous = File.ReadAllText(recentCompetitionFile).Trim();
                    if (Path.IsPathFullyQualified(previous) && File.Exists(Path.Combine(previous, "timing.sqlite")))
                        data = previous;
                }
            }
            hub = new TimingHub(data, port, e.Args.Contains("--simulate"), desktopPreview);
            await hub.StartAsync();
            if (e.Args.Contains("--headless"))
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                Console.InputEncoding = new System.Text.UTF8Encoding(false);
                Console.OutputEncoding = new System.Text.UTF8Encoding(false);
                File.WriteAllText(Path.Combine(data, "headless-pair.json"), System.Text.Json.JsonSerializer.Serialize(new
                { server = $"http://127.0.0.1:{port}", https = $"https://127.0.0.1:{hub.HttpsPort}", secret = hub.PairSecret, sessionId = hub.Engine.SessionId }));
                if (hub.Simulation) _ = Task.Run(() => HeadlessCommands.Run(hub, () => Dispatcher.BeginInvoke(() => Shutdown())));
            }
            else
            {
                var window = new MainWindow(hub);
                MainWindow = window;
                if (e.Args.Contains("--roster")) window.RosterTab.IsSelected = true;
                MainWindow.Show();
                int captureIndex = Array.IndexOf(e.Args, "--screenshot");
                if (captureIndex >= 0 && captureIndex + 1 < e.Args.Length)
                {
                    var captureTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                    captureTimer.Tick += (_, _) =>
                    {
                        captureTimer.Stop(); MainWindow.UpdateLayout();
                        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)MainWindow.ActualWidth, (int)MainWindow.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                        bitmap.Render(MainWindow);
                        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder(); encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                        using (var output = File.Create(e.Args[captureIndex + 1])) encoder.Save(output);
                        MainWindow.Close();
                    };
                    captureTimer.Start();
                }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "计时软件启动失败", MessageBoxButton.OK, MessageBoxImage.Error); Shutdown(1);
        }
    }
    internal async Task SwitchCompetitionAsync(MainWindow previousWindow, string directory)
    {
        var previous = hub ?? throw new InvalidOperationException("当前赛事未启动");
        if (Path.TrimEndingDirectorySeparator(Path.GetFullPath(previous.DataDirectory))
            .Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)), StringComparison.OrdinalIgnoreCase))
            return;
        previous.EnsureCompetitionCanSwitch();
        // Validate the target and release the file probe before stopping the current session.
        using (var target = new Store(directory))
            target.ReadCompetitionInformation();
        await previousWindow.PrepareForCompetitionSwitchAsync();
        hub = null;
        try
        {
            await previous.DisposeAsync();
            await ShowCompetitionAsync(previous, previousWindow, directory);
        }
        catch (Exception error)
        {
            try { await ShowCompetitionAsync(previous, previousWindow, previous.DataDirectory); }
            catch (Exception restoreError)
            {
                previousWindow.CloseAfterCompetitionSwitch();
                throw new InvalidOperationException($"切换失败，重新打开原赛事失败：{restoreError.Message}", error);
            }
            ((MainWindow)MainWindow).ShowCompetitionError($"切换失败，已重新打开原赛事：{error.Message}");
            return;
        }
        if (recentCompetitionFile is not null)
        {
            try
            {
                string temporary = recentCompetitionFile + ".tmp";
                File.WriteAllText(temporary, directory);
                File.Move(temporary, recentCompetitionFile, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                ((MainWindow)MainWindow).ShowCompetitionError("赛事已打开，但无法保存最近打开记录");
            }
        }
    }

    private async Task ShowCompetitionAsync(TimingHub previous, MainWindow previousWindow, string directory)
    {
        var next = new TimingHub(directory, previous.Port, previous.Simulation, previous.DesktopPreview);
        try
        {
            await next.StartAsync();
            var window = new MainWindow(next, showCompetitionSettings: true);
            window.Show();
            MainWindow = window;
            hub = next;
            previousWindow.CloseAfterCompetitionSwitch();
        }
        catch
        {
            await next.DisposeAsync();
            throw;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (hub != null) Task.Run(async () => await hub.DisposeAsync()).GetAwaiter().GetResult();
        runningMarker?.Dispose();
        base.OnExit(e);
    }
}
