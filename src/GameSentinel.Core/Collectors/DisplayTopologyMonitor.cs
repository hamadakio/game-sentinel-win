using System.Runtime.InteropServices;
using System.Windows.Forms;
using GameSentinel.Core.Models;
using Microsoft.Win32;

namespace GameSentinel.Core.Collectors;

public sealed class DisplayTopologyMonitor : IDisposable
{
    private const uint QdcOnlyActivePaths = 0x00000002;
    private const int DisplayConfigDeviceInfoGetSourceName = 1;
    private const int DisplayConfigDeviceInfoGetTargetName = 2;

    private readonly object _lock = new();
    private List<DisplayMonitorInfo> _lastSnapshot = [];
    private bool _disposed;

    public event EventHandler<DisplayTopologyChangeEvent>? TopologyChanged;

    public DisplayTopologyMonitor()
    {
        _lastSnapshot = GetActiveMonitors();
        try
        {
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        }
        catch { }
    }

    public List<DisplayMonitorInfo> CurrentMonitors
    {
        get
        {
            lock (_lock)
                return [.. _lastSnapshot];
        }
    }

    public List<DisplayMonitorInfo> PollAndDetectChanges()
    {
        var current = GetActiveMonitors();
        DisplayTopologyChangeEvent? changeEvent = null;

        lock (_lock)
        {
            var prevKeys = _lastSnapshot.Select(GetKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var currKeys = current.Select(GetKey).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var disconnected = _lastSnapshot
                .Where(m => !currKeys.Contains(GetKey(m)))
                .Select(m => FormatLabel(m))
                .ToList();

            var reconnected = current
                .Where(m => !prevKeys.Contains(GetKey(m)))
                .Select(m => FormatLabel(m))
                .ToList();

            if (disconnected.Count > 0 || reconnected.Count > 0 || current.Count != _lastSnapshot.Count)
            {
                var parts = new List<string>();
                if (disconnected.Count > 0)
                    parts.Add($"Desconectados: {string.Join(", ", disconnected)}");
                if (reconnected.Count > 0)
                    parts.Add($"Reconectados: {string.Join(", ", reconnected)}");

                changeEvent = new DisplayTopologyChangeEvent(
                    TimestampUtc: DateTime.UtcNow,
                    PreviousCount: _lastSnapshot.Count,
                    CurrentCount: current.Count,
                    DisconnectedMonitors: disconnected,
                    ReconnectedMonitors: reconnected,
                    CurrentMonitors: current,
                    Description: $"Topologia de monitores alterada ({_lastSnapshot.Count} → {current.Count}). {string.Join(" | ", parts)}");

                _lastSnapshot = current;
            }
        }

        if (changeEvent != null)
            TopologyChanged?.Invoke(this, changeEvent);

        return current;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        PollAndDetectChanges();
    }

    public static List<DisplayMonitorInfo> GetActiveMonitors()
    {
        try
        {
            var list = QueryDisplayConfigMonitors();
            if (list.Count > 0)
                return list;
        }
        catch { }

        return GetFallbackScreenMonitors();
    }

    private static List<DisplayMonitorInfo> QueryDisplayConfigMonitors()
    {
        var result = new List<DisplayMonitorInfo>();
        var err = GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount);
        if (err != 0 || pathCount == 0)
            return result;

        var paths = new DisplayConfigPathInfo[pathCount];
        var modes = new DisplayConfigModeInfo[modeCount];
        err = QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
        if (err != 0)
            return result;

        var primaryBounds = Screen.PrimaryScreen?.DeviceName ?? string.Empty;

        for (var i = 0; i < pathCount; i++)
        {
            var path = paths[i];
            if ((path.Flags & 1) == 0) continue; // DISPLAYCONFIG_PATH_ACTIVE

            var srcName = new DisplayConfigSourceDeviceName
            {
                Header = new DisplayConfigDeviceInfoHeader
                {
                    Type = DisplayConfigDeviceInfoGetSourceName,
                    Size = (uint)Marshal.SizeOf<DisplayConfigSourceDeviceName>(),
                    AdapterId = path.SourceInfo.AdapterId,
                    Id = path.SourceInfo.Id
                }
            };
            var gdiName = DisplayConfigGetDeviceInfo(ref srcName) == 0
                ? srcName.ViewGdiDeviceName
                : $"\\\\.\\DISPLAY{i + 1}";

            var tgtName = new DisplayConfigTargetDeviceName
            {
                Header = new DisplayConfigDeviceInfoHeader
                {
                    Type = DisplayConfigDeviceInfoGetTargetName,
                    Size = (uint)Marshal.SizeOf<DisplayConfigTargetDeviceName>(),
                    AdapterId = path.TargetInfo.AdapterId,
                    Id = path.TargetInfo.Id
                }
            };

            string friendly = gdiName;
            string outputTech = path.TargetInfo.OutputTechnology.ToString();
            if (DisplayConfigGetDeviceInfo(ref tgtName) == 0)
            {
                if (!string.IsNullOrWhiteSpace(tgtName.MonitorFriendlyDeviceName))
                    friendly = tgtName.MonitorFriendlyDeviceName.Trim();
                outputTech = DescribeOutputTech(tgtName.OutputTechnology);
            }

            int width = 0, height = 0;
            if (path.SourceInfo.ModeInfoIdx < modeCount)
            {
                var mode = modes[path.SourceInfo.ModeInfoIdx];
                if (mode.InfoType == 1) // Source
                {
                    width = (int)mode.SourceModeWidth;
                    height = (int)mode.SourceModeHeight;
                }
            }

            double refreshHz = 0;
            if (path.TargetInfo.RefreshRateDenominator > 0)
                refreshHz = Math.Round((double)path.TargetInfo.RefreshRateNumerator / path.TargetInfo.RefreshRateDenominator, 2);

            if (width == 0 || height == 0)
            {
                var screen = Screen.AllScreens.FirstOrDefault(s => string.Equals(s.DeviceName, gdiName, StringComparison.OrdinalIgnoreCase));
                if (screen != null)
                {
                    width = screen.Bounds.Width;
                    height = screen.Bounds.Height;
                }
            }

            result.Add(new DisplayMonitorInfo(
                DeviceName: gdiName,
                FriendlyName: friendly,
                Width: width,
                Height: height,
                RefreshRateHz: refreshHz,
                IsPrimary: string.Equals(gdiName, primaryBounds, StringComparison.OrdinalIgnoreCase),
                IsActive: true,
                OutputTechnology: outputTech));
        }

        return result;
    }

    private static List<DisplayMonitorInfo> GetFallbackScreenMonitors()
    {
        return Screen.AllScreens.Select(s => new DisplayMonitorInfo(
            DeviceName: s.DeviceName,
            FriendlyName: s.DeviceName,
            Width: s.Bounds.Width,
            Height: s.Bounds.Height,
            RefreshRateHz: 0,
            IsPrimary: s.Primary,
            IsActive: true,
            OutputTechnology: "Desconhecido")).ToList();
    }

    private static string DescribeOutputTech(uint tech) => tech switch
    {
        4 => "DVI",
        5 => "HDMI",
        10 => "DisplayPort",
        11 => "DisplayPort (Interno)",
        14 => "SDTV",
        15 => "Miracast",
        16 => "Indirect/Virtual",
        _ => $"Out-{tech}"
    };

    private static string GetKey(DisplayMonitorInfo m) => $"{m.DeviceName}|{m.FriendlyName}";
    private static string FormatLabel(DisplayMonitorInfo m) =>
        string.IsNullOrWhiteSpace(m.FriendlyName) ? m.DeviceName : $"{m.FriendlyName} ({m.DeviceName})";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        }
        catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathSourceInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathTargetInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public uint RefreshRateNumerator;
        public uint RefreshRateDenominator;
        public uint ScanLineOrdering;
        [MarshalAs(UnmanagedType.Bool)]
        public bool TargetAvailable;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathInfo
    {
        public DisplayConfigPathSourceInfo SourceInfo;
        public DisplayConfigPathTargetInfo TargetInfo;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct DisplayConfigModeInfo
    {
        [FieldOffset(0)] public uint InfoType;
        [FieldOffset(4)] public uint Id;
        [FieldOffset(8)] public Luid AdapterId;
        [FieldOffset(16)] public uint SourceModeWidth;
        [FieldOffset(20)] public uint SourceModeHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigDeviceInfoHeader
    {
        public int Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayConfigSourceDeviceName
    {
        public DisplayConfigDeviceInfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string ViewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayConfigTargetDeviceName
    {
        public DisplayConfigDeviceInfoHeader Header;
        public uint Flags;
        public uint OutputTechnology;
        public ushort EdidManufactureId;
        public ushort EdidProductCodeId;
        public uint ConnectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string MonitorFriendlyDeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string MonitorDevicePath;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] DisplayConfigPathInfo[] pathArray, ref uint numModeInfoArrayElements, [Out] DisplayConfigModeInfo[] modeInfoArray, IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigSourceDeviceName requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigTargetDeviceName requestPacket);
}
