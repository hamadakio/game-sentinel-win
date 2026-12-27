using System.Runtime.InteropServices;
using System.Text;
using GameSentinel.Core.Models;

namespace GameSentinel.Core.Collectors;

public sealed class NvmlCollector : IDisposable
{
    private const int NvmlSuccess = 0;
    private const int NvmlTemperatureGpu = 0;
    private const int NvmlClockGraphics = 0;
    private const int NvmlClockMem = 2;
    private const int NvmlPcieUtilTxBytes = 0;
    private const int NvmlPcieUtilRxBytes = 1;
    private const int NvmlPcieLinkMaxSpeed = 0;
    private const int NvmlPcieLinkCurrentSpeed = 1;

    private static readonly object LoadLock = new();
    private static bool _resolverInstalled;
    private static IntPtr _loadedLibrary;

    private bool _initialized;
    private bool _disposed;
    private IntPtr _device;
    private string _gpuName = "NVIDIA GPU";
    private int _pcieMaxGen;
    private int _pcieMaxWidth;
    private double _vramTotalMB;

    public bool IsAvailable => _initialized && _device != IntPtr.Zero;
    public string? LastError { get; private set; }
    public string GpuName => _gpuName;
    public double VramTotalMB => _vramTotalMB;
    public int PcieMaxGen => _pcieMaxGen;
    public int PcieMaxWidth => _pcieMaxWidth;

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    public NvmlCollector()
    {
        EnsureLibraryResolver();
        Initialize();
    }

    private static void EnsureLibraryResolver()
    {
        lock (LoadLock)
        {
            if (_resolverInstalled) return;
            _resolverInstalled = true;

            NativeLibrary.SetDllImportResolver(typeof(NvmlCollector).Assembly, (libraryName, _, _) =>
            {
                if (!string.Equals(libraryName, "nvml.dll", StringComparison.OrdinalIgnoreCase))
                    return IntPtr.Zero;

                if (_loadedLibrary != IntPtr.Zero)
                    return _loadedLibrary;

                var candidates = new[]
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvml.dll"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvml.dll"),
                    "nvml.dll"
                };

                foreach (var candidate in candidates)
                {
                    if (NativeLibrary.TryLoad(candidate, out var handle))
                    {
                        _loadedLibrary = handle;
                        return handle;
                    }
                }

                return IntPtr.Zero;
            });
        }
    }

    private void Initialize()
    {
        try
        {
            var res = nvmlInit_v2();
            if (res != NvmlSuccess)
            {
                LastError = $"nvmlInit_v2 retornou erro {res}";
                return;
            }

            _initialized = true;
            res = nvmlDeviceGetHandleByIndex_v2(0, out _device);
            if (res != NvmlSuccess || _device == IntPtr.Zero)
            {
                LastError = $"nvmlDeviceGetHandleByIndex_v2 retornou erro {res}";
                _device = IntPtr.Zero;
                return;
            }

            var nameBuf = new StringBuilder(128);
            if (nvmlDeviceGetName(_device, nameBuf, (uint)nameBuf.Capacity) == NvmlSuccess)
                _gpuName = nameBuf.ToString().Trim();

            if (nvmlDeviceGetMaxPcieLinkGeneration(_device, out var maxGen) == NvmlSuccess)
                _pcieMaxGen = (int)maxGen;

            if (nvmlDeviceGetMaxPcieLinkWidth(_device, out var maxWidth) == NvmlSuccess)
                _pcieMaxWidth = (int)maxWidth;

            if (nvmlDeviceGetMemoryInfo(_device, out var mem) == NvmlSuccess)
                _vramTotalMB = mem.Total / (1024.0 * 1024.0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            LastError = $"NVML indisponível: {ex.Message}";
            _initialized = false;
            _device = IntPtr.Zero;
        }
    }

    public GpuTelemetry Sample()
    {
        if (!IsAvailable)
        {
            return new GpuTelemetry(
                IsAvailable: false,
                Name: _gpuName,
                TemperatureC: null, HotSpotTempC: null, MemoryJunctionTempC: null,
                PowerDrawW: null, PowerLimitW: null,
                GraphicsClockMHz: null, MemoryClockMHz: null,
                VramUsedMB: null, VramTotalMB: _vramTotalMB > 0 ? _vramTotalMB : null,
                GpuUtilPct: null, MemoryUtilPct: null, DecoderUtilPct: null, EncoderUtilPct: null,
                PcieGenCurrent: null, PcieGenMax: _pcieMaxGen > 0 ? _pcieMaxGen : null,
                PcieWidthCurrent: null, PcieWidthMax: _pcieMaxWidth > 0 ? _pcieMaxWidth : null,
                PcieTxKBps: null, PcieRxKBps: null, FanSpeedPct: null,
                ClocksEventReasonsBitmask: 0,
                ActiveThrottleReasons: []);
        }

        double? tempC = null;
        if (nvmlDeviceGetTemperature(_device, NvmlTemperatureGpu, out var t) == NvmlSuccess)
            tempC = t;

        double? powerW = null;
        if (nvmlDeviceGetPowerUsage(_device, out var pMw) == NvmlSuccess)
            powerW = Math.Round(pMw / 1000.0, 2);

        double? powerLimitW = null;
        if (nvmlDeviceGetEnforcedPowerLimit(_device, out var plMw) == NvmlSuccess)
            powerLimitW = Math.Round(plMw / 1000.0, 2);

        int? grClock = null;
        if (nvmlDeviceGetClockInfo(_device, NvmlClockGraphics, out var gc) == NvmlSuccess)
            grClock = (int)gc;

        int? memClock = null;
        if (nvmlDeviceGetClockInfo(_device, NvmlClockMem, out var mc) == NvmlSuccess)
            memClock = (int)mc;

        double? vramUsedMB = null;
        double? vramTotalMB = _vramTotalMB > 0 ? _vramTotalMB : null;
        if (nvmlDeviceGetMemoryInfo(_device, out var mem) == NvmlSuccess)
        {
            vramUsedMB = Math.Round(mem.Used / (1024.0 * 1024.0), 1);
            vramTotalMB = Math.Round(mem.Total / (1024.0 * 1024.0), 1);
            _vramTotalMB = vramTotalMB.Value;
        }

        double? gpuUtil = null, memUtil = null;
        if (nvmlDeviceGetUtilizationRates(_device, out var util) == NvmlSuccess)
        {
            gpuUtil = util.Gpu;
            memUtil = util.Memory;
        }

        double? decUtil = null;
        try
        {
            if (nvmlDeviceGetDecoderUtilization(_device, out var du, out _) == NvmlSuccess)
                decUtil = du;
        }
        catch (EntryPointNotFoundException) { }

        double? encUtil = null;
        try
        {
            if (nvmlDeviceGetEncoderUtilization(_device, out var eu, out _) == NvmlSuccess)
                encUtil = eu;
        }
        catch (EntryPointNotFoundException) { }

        int? pcieGen = null;
        if (nvmlDeviceGetCurrPcieLinkGeneration(_device, out var cg) == NvmlSuccess)
            pcieGen = (int)cg;

        int? pcieWidth = null;
        if (nvmlDeviceGetCurrPcieLinkWidth(_device, out var cw) == NvmlSuccess)
            pcieWidth = (int)cw;

        double? pcieTx = null, pcieRx = null;
        try
        {
            if (nvmlDeviceGetPcieThroughput(_device, NvmlPcieUtilTxBytes, out var tx) == NvmlSuccess)
                pcieTx = tx;
            if (nvmlDeviceGetPcieThroughput(_device, NvmlPcieUtilRxBytes, out var rx) == NvmlSuccess)
                pcieRx = rx;
        }
        catch (EntryPointNotFoundException) { }

        double? fanPct = null;
        try
        {
            if (nvmlDeviceGetFanSpeed(_device, out var fan) == NvmlSuccess)
                fanPct = fan;
        }
        catch (EntryPointNotFoundException) { }

        ulong reasons = 0;
        try
        {
            if (nvmlDeviceGetCurrentClocksEventReasons(_device, out reasons) != NvmlSuccess)
                nvmlDeviceGetCurrentClocksThrottleReasons(_device, out reasons);
        }
        catch (EntryPointNotFoundException)
        {
            try { nvmlDeviceGetCurrentClocksThrottleReasons(_device, out reasons); } catch { }
        }

        // Ignore reference warning for unused constants while preserving full enum mapping
        _ = NvmlPcieLinkMaxSpeed;
        _ = NvmlPcieLinkCurrentSpeed;

        return new GpuTelemetry(
            IsAvailable: true,
            Name: _gpuName,
            TemperatureC: tempC,
            HotSpotTempC: null,
            MemoryJunctionTempC: null,
            PowerDrawW: powerW,
            PowerLimitW: powerLimitW,
            GraphicsClockMHz: grClock,
            MemoryClockMHz: memClock,
            VramUsedMB: vramUsedMB,
            VramTotalMB: vramTotalMB,
            GpuUtilPct: gpuUtil,
            MemoryUtilPct: memUtil,
            DecoderUtilPct: decUtil,
            EncoderUtilPct: encUtil,
            PcieGenCurrent: pcieGen,
            PcieGenMax: _pcieMaxGen > 0 ? _pcieMaxGen : null,
            PcieWidthCurrent: pcieWidth,
            PcieWidthMax: _pcieMaxWidth > 0 ? _pcieMaxWidth : null,
            PcieTxKBps: pcieTx,
            PcieRxKBps: pcieRx,
            FanSpeedPct: fanPct,
            ClocksEventReasonsBitmask: reasons,
            ActiveThrottleReasons: DecodeThrottleReasons(reasons));
    }

    public static List<string> DecodeThrottleReasons(ulong mask)
    {
        var list = new List<string>();
        if (mask == 0) return list;

        // Ignore purely informational/idle flags (0x01 GpuIdle, 0x02 ApplicationsClocksSetting, 0x10 SyncBoost, 0x100 DisplayClockSetting, 0x400 normal Blackwell display/VOP cap)
        if ((mask & 0x0000000000000004UL) != 0) list.Add("SwPowerCap");
        if ((mask & 0x0000000000000008UL) != 0) list.Add("HwSlowdown");
        if ((mask & 0x0000000000000020UL) != 0) list.Add("SwThermalSlowdown");
        if ((mask & 0x0000000000000040UL) != 0) list.Add("HwThermalSlowdown");
        if ((mask & 0x0000000000000080UL) != 0) list.Add("HwPowerBrakeSlowdown");
        return list;
    }

    public string? GetDriverVersion()
    {
        if (!_initialized) return null;
        var buf = new StringBuilder(80);
        return nvmlSystemGetDriverVersion(buf, (uint)buf.Capacity) == NvmlSuccess
            ? buf.ToString().Trim()
            : null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_initialized)
        {
            try { nvmlShutdown(); } catch { }
            _initialized = false;
        }
    }

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlInit_v2();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlShutdown();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern int nvmlDeviceGetName(IntPtr device, StringBuilder name, uint length);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern int nvmlSystemGetDriverVersion(StringBuilder version, uint length);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensorType, out uint temp);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint powerMw);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr device, out uint limitMw);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetClockInfo(IntPtr device, int clockType, out uint clockMHz);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetDecoderUtilization(IntPtr device, out uint utilization, out uint samplingPeriodUs);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetEncoderUtilization(IntPtr device, out uint utilization, out uint samplingPeriodUs);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetCurrPcieLinkGeneration(IntPtr device, out uint currLinkGen);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetMaxPcieLinkGeneration(IntPtr device, out uint maxLinkGen);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetCurrPcieLinkWidth(IntPtr device, out uint currLinkWidth);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetMaxPcieLinkWidth(IntPtr device, out uint maxLinkWidth);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetPcieThroughput(IntPtr device, int counter, out uint valueKBps);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetFanSpeed(IntPtr device, out uint speed);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetCurrentClocksEventReasons(IntPtr device, out ulong reasons);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetCurrentClocksThrottleReasons(IntPtr device, out ulong reasons);
}
