using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ObstacleTimer.Desktop;

// A replacement socket may enter before its predecessor finishes closing.
// Scope the latency request to the authenticated USB sessions, never the OS power plan.
internal sealed class UsbTimingScope : IDisposable
{
    private static readonly object Gate = new();
    private static int users;
    private static bool timer, changedPolicy;
    private static ProcessPriorityClass? priority;
    private static Policy original;
    private bool disposed;

    [StructLayout(LayoutKind.Sequential)]
    private struct Policy { internal uint Version, Control, State; }
    private const int PowerThrottling = 4;
    private const uint ExecutionSpeed = 1, IgnoreTimerResolution = 4;
    [DllImport("kernel32.dll")] private static extern bool GetProcessInformation(IntPtr process, int kind, ref Policy policy, int size);
    [DllImport("kernel32.dll")] private static extern bool SetProcessInformation(IntPtr process, int kind, ref Policy policy, int size);
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

    internal UsbTimingScope()
    {
        lock (Gate)
        {
            if (++users != 1) return;
            using var process = Process.GetCurrentProcess();
            original = new Policy { Version = 1 };
            int size = Marshal.SizeOf<Policy>();
            if (GetProcessInformation(process.Handle, PowerThrottling, ref original, size))
            {
                var target = original;
                target.Control |= ExecutionSpeed | IgnoreTimerResolution;
                target.State &= ~(ExecutionSpeed | IgnoreTimerResolution);
                changedPolicy = SetProcessInformation(process.Handle, PowerThrottling, ref target, size);
            }
            timer = timeBeginPeriod(1) == 0;
            try
            {
                if (process.PriorityClass == ProcessPriorityClass.Normal)
                {
                    process.PriorityClass = ProcessPriorityClass.AboveNormal;
                    priority = ProcessPriorityClass.Normal;
                }
            }
            catch (System.ComponentModel.Win32Exception) { /* optional scheduler hint */ }
        }
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (disposed) return;
            disposed = true;
            if (--users != 0) return;
            using var process = Process.GetCurrentProcess();
            if (timer) timeEndPeriod(1);
            if (changedPolicy) SetProcessInformation(process.Handle, PowerThrottling, ref original, Marshal.SizeOf<Policy>());
            changedPolicy = timer = false;
            try
            {
                if (priority.HasValue && process.PriorityClass == ProcessPriorityClass.AboveNormal)
                    process.PriorityClass = priority.Value;
            }
            catch (System.ComponentModel.Win32Exception) { /* process is exiting */ }
            priority = null;
        }
    }
}
