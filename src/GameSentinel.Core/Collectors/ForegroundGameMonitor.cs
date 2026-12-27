using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using GameSentinel.Core.Models;

namespace GameSentinel.Core.Collectors;

public sealed class ForegroundGameMonitor
{
    private const uint WmNull = 0x0000;
    private const uint SmtoAbortIfHung = 0x0002;
    private const uint HangTimeoutMs = 250;

    private readonly Dictionary<int, (TimeSpan CpuTime, DateTime TimestampUtc, ulong IoBytes)> _prevStats = [];
    private readonly int _cpuCount = Math.Max(1, Environment.ProcessorCount);

    public ForegroundProcessInfo? SampleForeground()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return null;

            GetWindowThreadProcessId(hwnd, out var pidUint);
            var pid = (int)pidUint;
            if (pid <= 0) return null;

            var titleBuf = new StringBuilder(256);
            GetWindowTextW(hwnd, titleBuf, titleBuf.Capacity);
            var title = titleBuf.ToString().Trim();

            var sw = Stopwatch.StartNew();
            var msgResult = SendMessageTimeoutW(hwnd, WmNull, IntPtr.Zero, IntPtr.Zero, SmtoAbortIfHung, HangTimeoutMs, out _);
            sw.Stop();
            var isHung = msgResult == IntPtr.Zero || IsHungAppWindow(hwnd);

            using var proc = Process.GetProcessById(pid);
            var now = DateTime.UtcNow;
            var cpuPct = 0.0;
            var ioMBps = 0.0;
            var curCpu = SafeGetCpuTime(proc);
            var curIo = SafeGetIoBytes(proc.Handle);

            if (_prevStats.TryGetValue(pid, out var prev))
            {
                var dt = (now - prev.TimestampUtc).TotalSeconds;
                if (dt > 0.05)
                {
                    var dCpu = (curCpu - prev.CpuTime).TotalSeconds;
                    cpuPct = Math.Clamp((dCpu / (dt * _cpuCount)) * 100.0, 0, 100);
                    if (curIo >= prev.IoBytes)
                        ioMBps = ((curIo - prev.IoBytes) / (1024.0 * 1024.0)) / dt;
                }
            }

            _prevStats[pid] = (curCpu, now, curIo);

            return new ForegroundProcessInfo(
                Pid: pid,
                ProcessName: proc.ProcessName,
                WindowTitle: title,
                IsHung: isHung,
                ResponseTimeMs: Math.Round(sw.Elapsed.TotalMilliseconds, 1),
                CpuPct: Math.Round(cpuPct, 1),
                WorkingSetMB: Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1),
                IoReadWriteMBps: Math.Round(ioMBps, 2));
        }
        catch
        {
            return null;
        }
    }

    public List<ProcessSnapshot> CaptureTopProcesses(int count = 8)
    {
        var now = DateTime.UtcNow;
        var list = new List<ProcessSnapshot>();

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                using (proc)
                {
                    if (proc.Id <= 4) continue;
                    var cpuTime = SafeGetCpuTime(proc);
                    var wsMB = proc.WorkingSet64 / (1024.0 * 1024.0);
                    var cpuPct = 0.0;
                    var ioMBps = 0.0;

                    if (_prevStats.TryGetValue(proc.Id, out var prev))
                    {
                        var dt = (now - prev.TimestampUtc).TotalSeconds;
                        if (dt > 0.1)
                        {
                            var dCpu = (cpuTime - prev.CpuTime).TotalSeconds;
                            cpuPct = Math.Clamp((dCpu / (dt * _cpuCount)) * 100.0, 0, 100);
                        }
                    }

                    _prevStats[proc.Id] = (cpuTime, now, 0);

                    list.Add(new ProcessSnapshot(
                        Pid: proc.Id,
                        ProcessName: proc.ProcessName,
                        CpuPct: Math.Round(cpuPct, 1),
                        WorkingSetMB: Math.Round(wsMB, 1),
                        IoMBps: Math.Round(ioMBps, 2)));
                }
            }
            catch { }
        }

        // Keep dictionary bounded
        if (_prevStats.Count > 500)
        {
            var cutoff = now.AddMinutes(-2);
            foreach (var key in _prevStats.Where(kv => kv.Value.TimestampUtc < cutoff).Select(kv => kv.Key).ToList())
                _prevStats.Remove(key);
        }

        return list
            .OrderByDescending(p => p.CpuPct * 10 + p.WorkingSetMB / 100.0)
            .Take(count)
            .ToList();
    }

    private static TimeSpan SafeGetCpuTime(Process proc)
    {
        try { return proc.TotalProcessorTime; }
        catch { return TimeSpan.Zero; }
    }

    private static ulong SafeGetIoBytes(IntPtr processHandle)
    {
        try
        {
            if (GetProcessIoCounters(processHandle, out var counters))
                return counters.ReadTransferCount + counters.WriteTransferCount;
        }
        catch { }
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsHungAppWindow(IntPtr hWnd);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr hProcess, out IoCounters lpIoCounters);
}
