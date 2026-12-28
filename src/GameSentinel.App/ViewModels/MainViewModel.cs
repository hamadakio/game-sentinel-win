using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using GameSentinel.Core.Models;

namespace GameSentinel.App.ViewModels;

public sealed class DriveCardItem
{
    public string DriveLetter { get; init; } = "";
    public string Label { get; init; } = "";
    public string SpaceText { get; init; } = "";
    public string LatencyText { get; init; } = "";
    public double UsedPct { get; init; }
    public string BarColor { get; init; } = "#238636";
}

public sealed class IncidentFeedItem
{
    public string TimeText { get; init; } = "";
    public string Severity { get; init; } = "";
    public string BadgeColor { get; init; } = "#58A6FF";
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
}

public sealed class MainViewModel : INotifyPropertyChanged
{
    private bool _isMonitoring;
    private string _statusText = "Pronto para monitorar.";
    private string _elapsedText = "00:00:00";
    private string _adminBadge = "Padrão";
    private string _adminBadgeColor = "#D29922";
    private bool _isAdmin;
    private string _hwInfoBadge = "HWiNFO64: Desconectado";
    private string _hwInfoBadgeColor = "#8B949E";

    // GPU
    private string _gpuName = "Detectando GPU...";
    private string _gpuTempText = "-- °C";
    private string _gpuPowerText = "-- W / -- W";
    private string _gpuVramText = "-- / -- MB";
    private string _gpuUtilText = "3D: --% | Decode: --%";
    private string _gpuClocksText = "Core: -- MHz | Mem: -- MHz";
    private string _gpuPcieText = "PCIe: --";
    private string _gpuThrottleText = "Sem throttling";
    private string _gpuThrottleColor = "#3FB950";

    // CPU & RAM
    private string _cpuText = "CPU: --%";
    private string _ramText = "RAM: --%";
    private string _pagingText = "Pagefile: --% | Pages/s: --";
    private string _powerRailsText = "HWiNFO64 inativo (abra HWiNFO64 → Shared Memory p/ CPU Temp e +12V)";

    // Monitors & Foreground
    private string _monitorsHeader = "Monitores Ativos (--)";
    private string _foregroundText = "Janela ativa: --";
    private string _foregroundStatus = "OK";
    private string _foregroundStatusColor = "#3FB950";
    private string? _lastReportPath;

    public ObservableCollection<DriveCardItem> Drives { get; } = [];
    public ObservableCollection<string> MonitorLines { get; } = [];
    public ObservableCollection<IncidentFeedItem> Incidents { get; } = [];

    public bool IsMonitoring { get => _isMonitoring; set { _isMonitoring = value; OnPropertyChanged(); OnPropertyChanged(nameof(StartStopText)); OnPropertyChanged(nameof(StartStopColor)); } }
    public string StartStopText => _isMonitoring ? "Parar e Gerar Relatório" : "Iniciar Monitoramento";
    public string StartStopColor => _isMonitoring ? "#DA3633" : "#238636";
    public string StatusText { get => _statusText; set { _statusText = value; OnPropertyChanged(); } }
    public string ElapsedText { get => _elapsedText; set { _elapsedText = value; OnPropertyChanged(); } }
    public string AdminBadge { get => _adminBadge; set { _adminBadge = value; OnPropertyChanged(); } }
    public string AdminBadgeColor { get => _adminBadgeColor; set { _adminBadgeColor = value; OnPropertyChanged(); } }
    public bool IsAdmin { get => _isAdmin; set { _isAdmin = value; OnPropertyChanged(); OnPropertyChanged(nameof(ShowAdminButton)); } }
    public bool ShowAdminButton => !_isAdmin;
    public string HwInfoBadge { get => _hwInfoBadge; set { _hwInfoBadge = value; OnPropertyChanged(); } }
    public string HwInfoBadgeColor { get => _hwInfoBadgeColor; set { _hwInfoBadgeColor = value; OnPropertyChanged(); } }

    public string GpuName { get => _gpuName; set { _gpuName = value; OnPropertyChanged(); } }
    public string GpuTempText { get => _gpuTempText; set { _gpuTempText = value; OnPropertyChanged(); } }
    public string GpuPowerText { get => _gpuPowerText; set { _gpuPowerText = value; OnPropertyChanged(); } }
    public string GpuVramText { get => _gpuVramText; set { _gpuVramText = value; OnPropertyChanged(); } }
    public string GpuUtilText { get => _gpuUtilText; set { _gpuUtilText = value; OnPropertyChanged(); } }
    public string GpuClocksText { get => _gpuClocksText; set { _gpuClocksText = value; OnPropertyChanged(); } }
    public string GpuPcieText { get => _gpuPcieText; set { _gpuPcieText = value; OnPropertyChanged(); } }
    public string GpuThrottleText { get => _gpuThrottleText; set { _gpuThrottleText = value; OnPropertyChanged(); } }
    public string GpuThrottleColor { get => _gpuThrottleColor; set { _gpuThrottleColor = value; OnPropertyChanged(); } }

    public string CpuText { get => _cpuText; set { _cpuText = value; OnPropertyChanged(); } }
    public string RamText { get => _ramText; set { _ramText = value; OnPropertyChanged(); } }
    public string PagingText { get => _pagingText; set { _pagingText = value; OnPropertyChanged(); } }
    public string PowerRailsText { get => _powerRailsText; set { _powerRailsText = value; OnPropertyChanged(); } }

    public string MonitorsHeader { get => _monitorsHeader; set { _monitorsHeader = value; OnPropertyChanged(); } }
    public string ForegroundText { get => _foregroundText; set { _foregroundText = value; OnPropertyChanged(); } }
    public string ForegroundStatus { get => _foregroundStatus; set { _foregroundStatus = value; OnPropertyChanged(); } }
    public string ForegroundStatusColor { get => _foregroundStatusColor; set { _foregroundStatusColor = value; OnPropertyChanged(); } }
    public string? LastReportPath { get => _lastReportPath; set { _lastReportPath = value; OnPropertyChanged(); } }

    public void ApplyInventory(SystemInventorySnapshot inv)
    {
        IsAdmin = inv.IsAdmin;
        AdminBadge = inv.IsAdmin ? "Admin (SMART + Dumps OK)" : "Modo Padrão";
        AdminBadgeColor = inv.IsAdmin ? "#3FB950" : "#D29922";
        GpuName = $"{inv.GpuName} • Driver {inv.GpuDriverVersion}";

        MonitorLines.Clear();
        MonitorsHeader = $"Monitores Ativos ({inv.Monitors.Count})";
        foreach (var m in inv.Monitors)
        {
            var tag = m.IsPrimary ? " [Principal]" : "";
            MonitorLines.Add($"• {m.FriendlyName} — {m.Width}×{m.Height} @{m.RefreshRateHz:F0} Hz ({m.OutputTechnology}){tag}");
        }

        Drives.Clear();
        foreach (var d in inv.Drives)
        {
            var usedPct = Math.Clamp(100 - d.FreePct, 0, 100);
            Drives.Add(new DriveCardItem
            {
                DriveLetter = d.DriveLetter,
                Label = $"{d.VolumeLabel} ({d.MediaType} {d.BusType})",
                SpaceText = $"{d.FreeGB:F1} GB livres ({d.FreePct:F1}%)",
                LatencyText = "Latência: -- ms | Fila: --",
                UsedPct = usedPct,
                BarColor = d.FreePct < 10 ? "#F85149" : (d.FreePct < 15 ? "#D29922" : "#3FB950")
            });
        }
    }

    public void ApplySample(TelemetrySample s)
    {
        ElapsedText = TimeSpan.FromSeconds(s.ElapsedSeconds).ToString(@"hh\:mm\:ss");
        var g = s.Gpu;
        GpuTempText = g.HotSpotTempC.HasValue
            ? $"{g.TemperatureC:F0}°C (HotSpot {g.HotSpotTempC:F0}°C)"
            : (g.MemoryJunctionTempC.HasValue && g.TemperatureC.HasValue
                ? $"{g.TemperatureC:F0}°C (Mem {g.MemoryJunctionTempC:F0}°C)"
                : (g.TemperatureC.HasValue ? $"{g.TemperatureC:F1} °C" : "N/A"));
        GpuPowerText = g.PowerDrawW.HasValue ? $"{g.PowerDrawW:F1} W / {g.PowerLimitW:F0} W" : "N/A";
        GpuVramText = g.VramUsedMB.HasValue && g.VramTotalMB is > 0
            ? $"{g.VramUsedMB:F0} / {g.VramTotalMB:F0} MB ({g.VramUsedMB / g.VramTotalMB * 100:F0}%) | Shared: {g.SharedVramUsedMB ?? 0:F0} MB"
            : "N/A";
        GpuUtilText = $"3D: {(g.Engine3DUtilPct ?? g.GpuUtilPct ?? 0):F0}% | VideoDecode: {(g.EngineVideoDecodeUtilPct ?? g.DecoderUtilPct ?? 0):F0}% | Fan: {g.FanSpeedPct?.ToString("F0") ?? "--"}%";
        GpuClocksText = $"Core: {g.GraphicsClockMHz?.ToString() ?? "--"} MHz | Mem: {g.MemoryClockMHz?.ToString() ?? "--"} MHz";
        GpuPcieText = g.PcieGenCurrent.HasValue
            ? $"PCIe: Gen{g.PcieGenCurrent} x{g.PcieWidthCurrent} (máx Gen{g.PcieGenMax} x{g.PcieWidthMax}) | TX {g.PcieTxKBps ?? 0:F0} / RX {g.PcieRxKBps ?? 0:F0} KB/s"
            : "PCIe: N/A";

        if (g.ActiveThrottleReasons.Count > 0)
        {
            GpuThrottleText = $"Throttle: {string.Join(", ", g.ActiveThrottleReasons)}";
            GpuThrottleColor = "#F85149";
        }
        else
        {
            GpuThrottleText = "Sem throttling crítico";
            GpuThrottleColor = "#3FB950";
        }

        CpuText = $"CPU: {s.CpuTotalPct:F1}% (Perf {s.CpuPerformancePct:F0}%)";
        RamText = $"RAM: {s.RamUsedPct:F1}% ({s.RamUsedMB / 1024.0:F1} GB usados | {s.RamAvailableMB / 1024.0:F1} GB livres)";
        PagingText = $"Commit: {s.CommitChargePct:F0}% | Pagefile: {s.PagefileUsagePct:F0}% | Pages/s: {s.PagesPerSec:F0}";

        if (s.PowerRails != null)
        {
            HwInfoBadge = "HWiNFO64: Conectado";
            HwInfoBadgeColor = "#3FB950";
            var p = s.PowerRails;
            PowerRailsText = $"CPU Temp: {p.CpuPackageTempC?.ToString("F1") ?? "--"}°C | VRM: {p.VrmTempC?.ToString("F1") ?? "--"}°C | +12V: {p.V12RailV?.ToString("F3") ?? "--"}V | +5V: {p.V5RailV?.ToString("F3") ?? "--"}V | +3.3V: {p.V33RailV?.ToString("F3") ?? "--"}V";
        }
        else
        {
            HwInfoBadge = "HWiNFO64: Desconectado";
            HwInfoBadgeColor = "#8B949E";
        }

        MonitorsHeader = $"Monitores Ativos ({s.ActiveMonitorCount})";
        if (s.ForegroundProcess != null)
        {
            ForegroundText = $"{s.ForegroundProcess.ProcessName} — {s.ForegroundProcess.WindowTitle}";
            ForegroundStatus = s.ForegroundProcess.IsHung ? "TRAVADA" : $"{s.ForegroundProcess.ResponseTimeMs:F0} ms";
            ForegroundStatusColor = s.ForegroundProcess.IsHung ? "#F85149" : "#3FB950";
        }

        if (s.Disks.Count > 0)
        {
            Drives.Clear();
            foreach (var d in s.Disks.OrderBy(x => x.DriveLetters))
            {
                var usedPct = d.FreeSpacePct > 0 ? Math.Clamp(100 - d.FreeSpacePct, 0, 100) : 0;
                Drives.Add(new DriveCardItem
                {
                    DriveLetter = d.DriveLetters,
                    Label = $"Disco {d.DiskInstance}",
                    SpaceText = d.FreeSpacePct > 0 ? $"{d.FreeSpaceGB:F1} GB livres ({d.FreeSpacePct:F1}%)" : "Espaço N/A",
                    LatencyText = $"R {d.AvgReadLatencyMs:F1} ms / W {d.AvgWriteLatencyMs:F1} ms | Fila {d.QueueLength:F2} | Uso {d.ActiveTimePct:F0}%",
                    UsedPct = usedPct,
                    BarColor = d.FreeSpacePct is > 0 and < 10 ? "#F85149" : (d.AvgReadLatencyMs > 50 || d.AvgWriteLatencyMs > 50 ? "#D29922" : "#3FB950")
                });
            }
        }
    }

    public void AddIncident(IncidentRecord inc)
    {
        var color = inc.Severity switch
        {
            IncidentSeverity.Critical => "#F85149",
            IncidentSeverity.Warning => "#D29922",
            _ => "#58A6FF"
        };

        Incidents.Insert(0, new IncidentFeedItem
        {
            TimeText = inc.TimestampUtc.ToLocalTime().ToString("HH:mm:ss"),
            Severity = inc.Severity.ToString().ToUpperInvariant(),
            BadgeColor = color,
            Title = inc.Title,
            Detail = inc.Summary
        });

        while (Incidents.Count > 80)
            Incidents.RemoveAt(Incidents.Count - 1);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
