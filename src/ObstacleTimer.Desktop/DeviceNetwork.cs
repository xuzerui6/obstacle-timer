using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using ObstacleTimer.Live;

namespace ObstacleTimer.Desktop;

public partial class MainWindow
{
    static readonly string KeyPath = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "ObstacleTimer", "Live", "publisher.bin");

    static string CloudKey()
    {
        if (!File.Exists(KeyPath))
            return (Environment.GetEnvironmentVariable("OBSTACLE_LIVE_KEY") ??
                Environment.GetEnvironmentVariable("OBSTACLE_LIVE_KEY", EnvironmentVariableTarget.User) ?? "").Trim();
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(KeyPath), null,
                DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or UnauthorizedAccessException or IOException)
        {
            return "";
        }
    }

    static bool? ChoosePublicFields(Window owner, bool editing=false)
    {
        var panel = new StackPanel { Margin = new Thickness(20) };
        var dialog = new Window { Owner=owner, Title=editing ? "更改公开范围" : "启动公网成绩",
            WindowStartupLocation=WindowStartupLocation.CenterOwner, ResizeMode=ResizeMode.NoResize,
            SizeToContent=SizeToContent.Height, Width=460, Content=panel };
        panel.Children.Add(new TextBlock { Text="持链接者可查看赛事、组别、成绩和对阵。公开姓名和单位前，请确认已获授权，尤其是未成年选手。",
            TextWrapping=TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text="重开本场赛事会自动续传。暂停后公网保留最后一次成绩。",
            Margin=new Thickness(0,8,0,16), TextWrapping=TextWrapping.Wrap });
        bool? choice=null;
        foreach (var full in new[]{true,false})
        {
            var action = new Button { Content=full ? "已获授权，发布号码、姓名和单位" : "仅发布号码",
                Margin=new Thickness(0,0,0,8), MinHeight=36 };
            action.Click+=(_,_)=>{ choice=full; dialog.DialogResult=true; };
            panel.Children.Add(action);
        }
        panel.Children.Add(new Button { Content="取消", IsCancel=true, HorizontalAlignment=HorizontalAlignment.Right });
        dialog.ShowDialog();
        return choice;
    }

    bool keyReady;
    void EditKey(object sender, RoutedEventArgs e) => ConfigureKey();

    bool ConfigureKey()
    {
        if (hub.Cloud != null)
        {
            MessageBox.Show(this, "请先在观赛窗口暂停同步，再更换密钥。", "发布密钥");
            return false;
        }
        var panel = new StackPanel { Margin = new Thickness(20) };
        var dialog = new Window { Title = "公网成绩 · 发布密钥", Owner = this, Width = 440,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.Height, Content = panel };
        var input = new PasswordBox { Padding = new Thickness(8), Margin = new Thickness(0,12,0,8) };
        var save = new Button { Content = "保存密钥", IsDefault = true };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0,0,8,0) });
        row.Children.Add(save);
        panel.Children.Add(new TextBlock { Text = "请向观赛服务管理员获取 64 位密钥。仅限当前账户使用。" });
        panel.Children.Add(input);
        panel.Children.Add(row);
        dialog.Loaded += (_,_) => input.Focus();
        save.Click += (_,_) =>
        {
            var key = input.Password.Trim();
            if (!CloudPublisher.ValidKey(key))
            {
                MessageBox.Show(dialog, "请输入 64 位发布密钥，只能包含数字和小写 a 至 f。", "格式错误");
                return;
            }
            try
            {
                var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser);
                Directory.CreateDirectory(Path.GetDirectoryName(KeyPath)!);
                var temp = KeyPath + "." + Guid.NewGuid().ToString("N");
                try { File.WriteAllBytes(temp, encrypted); File.Move(temp, KeyPath, true); }
                finally { File.Delete(temp); }
                keyReady = true;
                dialog.DialogResult = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                MessageBox.Show(dialog, "无法保存密钥，请检查当前账户的本地目录权限。", "保存失败");
            }
        };
        var saved = dialog.ShowDialog() == true;
        input.Clear();
        RefreshCloudStatus();
        return saved;
    }

    void PairPhone(object sender, RoutedEventArgs args)
    {
        try
        {
            RefreshAddresses();
            if (hub.DesktopPreview || AddressList.SelectedItem is null or "127.0.0.1")
            {
                MessageBox.Show(this, "未找到手机可用的网络地址，请连接手机热点或同一局域网。", "手机配对");
                return;
            }
            PhonePairing.IsExpanded = true;
            PhonePairing.UpdateLayout();
            PhonePairing.BringIntoView();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "手机配对"); }
    }

    void RefreshAddresses()
    {
        if (hub.DesktopPreview) return;
        var previous = AddressList.SelectedItem as string;
        var addresses = TimingHub.Addresses();
        AddressList.ItemsSource = addresses;
        AddressList.SelectedItem = previous != null && addresses.Contains(previous)
            ? previous : addresses.FirstOrDefault();
        if (addresses.Length == 0)
        {
            PairQr.Source = null;
            PairText.Text = "请连接手机热点或同一局域网";
        }
    }

    async void CheckNetwork(object sender, RoutedEventArgs args)
    {
        NetworkButton.IsEnabled = false;
        LocalStatus.Text = "本机服务 · 检测中";
        PublicStatus.Text = "公网服务 · 检测中";
        try
        {
            RefreshAddresses();
            await Task.WhenAll(Probe(LocalStatus, "本机服务", async () =>
            {
                using var client = new HttpClient(new HttpClientHandler { UseProxy=false, AllowAutoRedirect=false })
                    { Timeout=TimeSpan.FromSeconds(4) };
                using var response = await client.GetAsync(await hub.ResultsUrl() + "snapshot", HttpCompletionOption.ResponseHeadersRead);
                return response.IsSuccessStatusCode;
            }), Probe(PublicStatus, "公网服务", () => CloudPublisher.Reachable()));
        }
        catch (Exception ex) { await Dispatcher.InvokeAsync(() => MessageBox.Show(this, ex.Message, "检测失败")); }
        finally { await Dispatcher.InvokeAsync(() => NetworkButton.IsEnabled = true); }
    }

    static async Task Probe(TextBlock label, string name, Func<Task<bool>> test)
    {
        bool ok = false;
        string result;
        try { ok = await test(); result = ok ? "已连通" : "响应异常"; }
        catch (OperationCanceledException) { result = "连接超时"; }
        catch (Exception) { result = "无法连接"; }
        await label.Dispatcher.InvokeAsync(() =>
        {
            label.Text = name + " · " + result;
            label.SetResourceReference(TextBlock.ForegroundProperty, ok ? "StatusOk" : "StatusError");
        });
    }
}
