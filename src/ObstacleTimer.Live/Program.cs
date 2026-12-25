using ObstacleTimer.Live;
using Microsoft.Extensions.Hosting;
if(args.Length<1) return 1;
await using var host=await LiveHost.Start(args[0]);
Console.WriteLine(host.Url);
if(args.Contains("--open")) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(host.Url){UseShellExecute=true});
if(args.Length>=3 && args[1]=="--parent"){
    using var parent=System.Diagnostics.Process.GetProcessById(int.Parse(args[2]));
    await parent.WaitForExitAsync();
}else await Task.Delay(Timeout.Infinite);
return 0;
