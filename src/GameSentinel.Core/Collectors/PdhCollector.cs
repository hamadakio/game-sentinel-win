using System.Runtime.InteropServices;
using GameSentinel.Core.Models;

namespace GameSentinel.Core.Collectors;

public sealed class PdhCollector : IDisposable
{
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhFmtNoCap100 = 0x00008000;
    private const uint PdhMoreData = 0x800007D2;
    private const int ErrorSuccess = 0;

    private IntPtr _query = IntPtr.Zero;
    private bool _disposed;
    private bool _warmedUp;

    private IntPtr _cpuTotal;
    private IntPtr _cpuPerf;
    private IntPtr _ramAvailMB;
    private IntPtr _commitPct;
    private IntPtr _pagesPerSec;
    private IntPtr _pageFaultsPerSec;
    private IntPtr _pagefileUsagePct;

    private IntPtr _diskTimeArr;
    private IntPtr _diskQueueArr;
    private IntPtr _diskReadBytesArr;
    private IntPtr _diskWriteBytesArr;
    private IntPtr _diskAvgReadSecArr;
    private IntPtr _diskAvgWriteSecArr;

    private IntPtr _gpuEngineUtilArr;
    private IntPtr _gpuDedicatedMemArr;
    private IntPtr _gpuSharedMemArr;

    public bool IsAvailable => _query != IntPtr.Zero;
    public string? LastError { get; private set; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValue
    {
        public uint CStatus;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValueItemW
    {
        public IntPtr SzName;
        public PdhFmtCounterValue FmtValue;
    }

    public PdhCollector()
    {
        Initialize();
    }

    private void Initialize()
    {
        var status = PdhOpenQueryW(null, IntPtr.Zero, out _query);
        if (status != ErrorSuccess)
        {
            LastError = $"PdhOpenQueryW falhou: 0x{status:X8}";
            _query = IntPtr.Zero;
            return;
        }

        TryAddCounter(@"\Processor Information(_Total)\% Processor Time", out _cpuTotal);
        TryAddCounter(@"\Processor Information(_Total)\% Processor Performance", out _cpuPerf);
        TryAddCounter(@"\Memory\Available MBytes", out _ramAvailMB);
        TryAddCounter(@"\Memory\% Committed Bytes In Use", out _commitPct);
        TryAddCounter(@"\Memory\Pages/sec", out _pagesPerSec);
        TryAddCounter(@"\Memory\Page Faults/sec", out _pageFaultsPerSec);
        TryAddCounter(@"\Paging File(_Total)\% Usage", out _pagefileUsagePct);

        TryAddCounter(@"\PhysicalDisk(*)\% Disk Time", out _diskTimeArr);
        TryAddCounter(@"\PhysicalDisk(*)\Avg. Disk Queue Length", out _diskQueueArr);
        TryAddCounter(@"\PhysicalDisk(*)\Disk Read Bytes/sec", out _diskReadBytesArr);
        TryAddCounter(@"\PhysicalDisk(*)\Disk Write Bytes/sec", out _diskWriteBytesArr);
        TryAddCounter(@"\PhysicalDisk(*)\Avg. Disk sec/Read", out _diskAvgReadSecArr);
        TryAddCounter(@"\PhysicalDisk(*)\Avg. Disk sec/Write", out _diskAvgWriteSecArr);

        TryAddCounter(@"\GPU Engine(*)\Utilization Percentage", out _gpuEngineUtilArr);
        TryAddCounter(@"\GPU Process Memory(*)\Dedicated Usage", out _gpuDedicatedMemArr);
        TryAddCounter(@"\GPU Process Memory(*)\Shared Usage", out _gpuSharedMemArr);

        // Warm-up collection for rate-based counters
        PdhCollectQueryData(_query);
        _warmedUp = false;
    }

    private void TryAddCounter(string path, out IntPtr handle)
    {
        handle = IntPtr.Zero;
        if (_query == IntPtr.Zero) return;

        var status = PdhAddEnglishCounterW(_query, path, IntPtr.Zero, out var h);
        if (status == ErrorSuccess)
            handle = h;
    }

    public PdhSnapshot Collect(Dictionary<string, (double FreeGB, double FreePct)>? driveFreeSpace = null)
    {
        if (!IsAvailable)
            return PdhSnapshot.Empty;

        var status = PdhCollectQueryData(_query);
        if (status != ErrorSuccess)
        {
            LastError = $"PdhCollectQueryData falhou: 0x{status:X8}";
            return PdhSnapshot.Empty;
        }

        if (!_warmedUp)
        {
            _warmedUp = true;
            // Allow caller to get valid snapshot on next tick
            return PdhSnapshot.Empty;
        }

        var cpuTotal = Clamp(GetDouble(_cpuTotal, noCap100: false), 0, 100);
        var cpuPerf = Math.Max(0, GetDouble(_cpuPerf, noCap100: true));
        var ramAvail = Math.Max(0, GetDouble(_ramAvailMB));
        var commitPct = Clamp(GetDouble(_commitPct), 0, 100);
        var pagesPerSec = Math.Max(0, GetDouble(_pagesPerSec));
        var pageFaults = Math.Max(0, GetDouble(_pageFaultsPerSec));
        var pagefilePct = Clamp(GetDouble(_pagefileUsagePct), 0, 100);

        var disks = BuildDiskTelemetry(driveFreeSpace);
        var (gpu3D, gpuDecode, gpuCopy, sharedVramMB, dedicatedVramMB) = BuildGpuCounters();

        return new PdhSnapshot(
            IsValid: true,
            CpuTotalPct: Math.Round(cpuTotal, 1),
            CpuPerformancePct: Math.Round(cpuPerf, 1),
            RamAvailableMB: Math.Round(ramAvail, 1),
            CommitChargePct: Math.Round(commitPct, 1),
            PagesPerSec: Math.Round(pagesPerSec, 1),
            PageFaultsPerSec: Math.Round(pageFaults, 1),
            PagefileUsagePct: Math.Round(pagefilePct, 1),
            Disks: disks,
            GpuEngine3DUtilPct: Math.Round(gpu3D, 1),
            GpuEngineVideoDecodeUtilPct: Math.Round(gpuDecode, 1),
            GpuEngineCopyUtilPct: Math.Round(gpuCopy, 1),
            GpuSharedVramMB: Math.Round(sharedVramMB, 1),
            GpuDedicatedVramMB: Math.Round(dedicatedVramMB, 1));
    }

    private List<DiskTelemetry> BuildDiskTelemetry(Dictionary<string, (double FreeGB, double FreePct)>? driveFreeSpace)
    {
        var diskTime = GetArray(_diskTimeArr, noCap100: false);
        var diskQueue = GetArray(_diskQueueArr, noCap100: true);
        var diskReadB = GetArray(_diskReadBytesArr, noCap100: true);
        var diskWriteB = GetArray(_diskWriteBytesArr, noCap100: true);
        var diskReadSec = GetArray(_diskAvgReadSecArr, noCap100: true);
        var diskWriteSec = GetArray(_diskAvgWriteSecArr, noCap100: true);

        var instances = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in diskTime.Keys)
            if (!string.Equals(k, "_Total", StringComparison.OrdinalIgnoreCase))
                instances.Add(k);

        var result = new List<DiskTelemetry>();
        foreach (var inst in instances)
        {
            var letters = ExtractDriveLetters(inst);
            double freeGB = 0;
            double freePct = 0;
            if (driveFreeSpace != null && letters.Count > 0)
            {
                double minPct = double.MaxValue;
                foreach (var letter in letters)
                {
                    if (driveFreeSpace.TryGetValue(letter, out var info) && info.FreePct < minPct)
                    {
                        minPct = info.FreePct;
                        freeGB = info.FreeGB;
                        freePct = info.FreePct;
                    }
                }
            }

            result.Add(new DiskTelemetry(
                DiskInstance: inst,
                DriveLetters: letters.Count > 0 ? string.Join(", ", letters) : inst,
                ActiveTimePct: Math.Round(Clamp(diskTime.GetValueOrDefault(inst), 0, 100), 1),
                QueueLength: Math.Round(Math.Max(0, diskQueue.GetValueOrDefault(inst)), 2),
                ReadMBps: Math.Round(Math.Max(0, diskReadB.GetValueOrDefault(inst)) / (1024.0 * 1024.0), 2),
                WriteMBps: Math.Round(Math.Max(0, diskWriteB.GetValueOrDefault(inst)) / (1024.0 * 1024.0), 2),
                AvgReadLatencyMs: Math.Round(Math.Max(0, diskReadSec.GetValueOrDefault(inst)) * 1000.0, 2),
                AvgWriteLatencyMs: Math.Round(Math.Max(0, diskWriteSec.GetValueOrDefault(inst)) * 1000.0, 2),
                FreeSpaceGB: Math.Round(freeGB, 1),
                FreeSpacePct: Math.Round(freePct, 1)));
        }

        return result;
    }

    private (double Gpu3D, double VideoDecode, double Copy, double SharedVramMB, double DedicatedVramMB) BuildGpuCounters()
    {
        double gpu3D = 0, videoDecode = 0, copy = 0;
        var engines = GetArray(_gpuEngineUtilArr, noCap100: false);
        foreach (var (name, val) in engines)
        {
            if (val <= 0) continue;
            if (name.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase))
                gpu3D += val;
            else if (name.Contains("engtype_VideoDecode", StringComparison.OrdinalIgnoreCase))
                videoDecode += val;
            else if (name.Contains("engtype_Copy", StringComparison.OrdinalIgnoreCase))
                copy += val;
        }

        double sharedBytes = 0;
        var sharedArr = GetArray(_gpuSharedMemArr, noCap100: true);
        foreach (var val in sharedArr.Values)
            if (val > 0) sharedBytes += val;

        double dedicatedBytes = 0;
        var dedArr = GetArray(_gpuDedicatedMemArr, noCap100: true);
        foreach (var val in dedArr.Values)
            if (val > 0) dedicatedBytes += val;

        return (
            Clamp(gpu3D, 0, 100),
            Clamp(videoDecode, 0, 100),
            Clamp(copy, 0, 100),
            sharedBytes / (1024.0 * 1024.0),
            dedicatedBytes / (1024.0 * 1024.0));
    }

    private static List<string> ExtractDriveLetters(string instanceName)
    {
        var list = new List<string>();
        foreach (var token in instanceName.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length >= 2 && char.IsLetter(token[0]) && token[1] == ':')
                list.Add($"{char.ToUpperInvariant(token[0])}:");
        }
        return list;
    }

    private double GetDouble(IntPtr counter, bool noCap100 = false)
    {
        if (counter == IntPtr.Zero) return 0;
        var format = PdhFmtDouble | (noCap100 ? PdhFmtNoCap100 : 0);
        var status = PdhGetFormattedCounterValue(counter, format, out _, out var val);
        if (status != ErrorSuccess || double.IsNaN(val.DoubleValue) || double.IsInfinity(val.DoubleValue))
            return 0;
        return val.DoubleValue;
    }

    private Dictionary<string, double> GetArray(IntPtr counter, bool noCap100 = false)
    {
        var dict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (counter == IntPtr.Zero) return dict;

        var format = PdhFmtDouble | (noCap100 ? PdhFmtNoCap100 : 0);
        uint bufSize = 0;
        uint itemCount = 0;

        var status = PdhGetFormattedCounterArrayW(counter, format, ref bufSize, ref itemCount, IntPtr.Zero);
        if (status != PdhMoreData || bufSize == 0)
            return dict;

        var buffer = Marshal.AllocHGlobal((int)bufSize);
        try
        {
            status = PdhGetFormattedCounterArrayW(counter, format, ref bufSize, ref itemCount, buffer);
            if (status != ErrorSuccess)
                return dict;

            var itemSize = Marshal.SizeOf<PdhFmtCounterValueItemW>();
            for (var i = 0; i < itemCount; i++)
            {
                var ptr = IntPtr.Add(buffer, i * itemSize);
                var item = Marshal.PtrToStructure<PdhFmtCounterValueItemW>(ptr);
                if (item.SzName == IntPtr.Zero) continue;
                var name = Marshal.PtrToStringUni(item.SzName);
                if (string.IsNullOrEmpty(name)) continue;

                var v = item.FmtValue.DoubleValue;
                if (double.IsNaN(v) || double.IsInfinity(v)) v = 0;
                dict[name] = v;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return dict;
    }

    private static double Clamp(double value, double min, double max) =>
        value < min ? min : (value > max ? max : value);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_query != IntPtr.Zero)
        {
            try { PdhCloseQuery(_query); } catch { }
            _query = IntPtr.Zero;
        }
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(IntPtr hCounter, uint dwFormat, out uint lpdwType, out PdhFmtCounterValue pValue);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr hCounter, uint dwFormat, ref uint lpdwBufferSize, ref uint lpdwItemCount, IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr hQuery);
}

public record PdhSnapshot(
    bool IsValid,
    double CpuTotalPct,
    double CpuPerformancePct,
    double RamAvailableMB,
    double CommitChargePct,
    double PagesPerSec,
    double PageFaultsPerSec,
    double PagefileUsagePct,
    List<DiskTelemetry> Disks,
    double GpuEngine3DUtilPct,
    double GpuEngineVideoDecodeUtilPct,
    double GpuEngineCopyUtilPct,
    double GpuSharedVramMB,
    double GpuDedicatedVramMB)
{
    public static readonly PdhSnapshot Empty = new(
        false, 0, 0, 0, 0, 0, 0, 0, [], 0, 0, 0, 0, 0);
}
