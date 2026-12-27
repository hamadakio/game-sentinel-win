using GameSentinel.Core.Models;

namespace GameSentinel.Analysis.Detection;

public sealed class IncidentDetector
{
    private readonly Dictionary<IncidentType, DateTime> _lastIncidentTime = [];
    private readonly List<IncidentRecord> _incidents = [];
    private readonly object _lock = new();

    private double? _prevGpu3D;
    private double? _prevPowerW;
    private int? _prevMonitorCount;
    private int? _baselinePcieGen;
    private int? _baselinePcieWidth;

    public IReadOnlyList<IncidentRecord> Incidents
    {
        get
        {
            lock (_lock)
                return [.. _incidents];
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _lastIncidentTime.Clear();
            _incidents.Clear();
            _prevGpu3D = null;
            _prevPowerW = null;
            _prevMonitorCount = null;
            _baselinePcieGen = null;
            _baselinePcieWidth = null;
        }
    }

    public List<IncidentRecord> ProcessSample(
        TelemetrySample sample,
        IReadOnlyList<TelemetrySample> recentHistory,
        Func<List<ProcessSnapshot>>? captureProcesses = null)
    {
        var created = new List<IncidentRecord>();
        var gpu = sample.Gpu;
        var gpu3D = gpu.Engine3DUtilPct ?? gpu.GpuUtilPct ?? 0;

        // Track baseline PCIe under active GPU load
        if (gpu3D >= 40 && gpu.PcieGenCurrent is > 0 && gpu.PcieWidthCurrent is > 0)
        {
            _baselinePcieGen = Math.Max(_baselinePcieGen ?? 0, gpu.PcieGenCurrent.Value);
            _baselinePcieWidth = Math.Max(_baselinePcieWidth ?? 0, gpu.PcieWidthCurrent.Value);
        }

        // 1. Monitor disconnect
        if (_prevMonitorCount.HasValue && sample.ActiveMonitorCount < _prevMonitorCount.Value)
        {
            AddIfNotDebounced(created, sample.TimestampUtc, IncidentType.MonitorDisconnect, IncidentSeverity.Critical,
                $"Queda de monitor ({_prevMonitorCount} → {sample.ActiveMonitorCount})",
                $"Um ou mais monitores perderam sinal. Ativos agora: {string.Join(", ", sample.ActiveMonitorNames)}.",
                $"Monitors: {_prevMonitorCount} → {sample.ActiveMonitorCount} | GPU {gpu.TemperatureC:F0}°C, {gpu.PowerDrawW:F1}W",
                recentHistory, sample, captureProcesses, cooldownSec: 5);
        }
        _prevMonitorCount = sample.ActiveMonitorCount;

        // 2. Game freeze / stutter / hung window / sudden 3D drop / video decode spike
        var fg = sample.ForegroundProcess;
        if (fg is { IsHung: true })
        {
            AddIfNotDebounced(created, sample.TimestampUtc, IncidentType.GameFreezeOrStutter, IncidentSeverity.Critical,
                $"Janela sem resposta: {fg.ProcessName}",
                $"O processo em primeiro plano '{fg.ProcessName}' não respondeu em {fg.ResponseTimeMs:F0} ms.",
                $"CPU {sample.CpuTotalPct:F1}% | GPU 3D {gpu3D:F0}% | RAM {sample.RamUsedPct:F0}% | Pages/s {sample.PagesPerSec:F0}",
                recentHistory, sample, captureProcesses, cooldownSec: 8);
        }
        else if (_prevGpu3D.HasValue && _prevGpu3D.Value >= 50 && gpu3D <= 5 && fg != null)
        {
            var maxDiskLat = sample.Disks.Count > 0 ? sample.Disks.Max(d => Math.Max(d.AvgReadLatencyMs, d.AvgWriteLatencyMs)) : 0;
            var decodePct = gpu.EngineVideoDecodeUtilPct ?? gpu.DecoderUtilPct ?? 0;
            var detail = $"Queda brusca GPU 3D: {_prevGpu3D:F0}% → {gpu3D:F0}% | Decode: {decodePct:F0}% | Max Disk Lat: {maxDiskLat:F1} ms | Pages/s: {sample.PagesPerSec:F0}";
            AddIfNotDebounced(created, sample.TimestampUtc, IncidentType.GameFreezeOrStutter, IncidentSeverity.Warning,
                $"Possível travamento/stutter em {fg.ProcessName}",
                decodePct >= 15
                    ? "Queda abrupta de uso 3D acompanhada de decodificação de vídeo (padrão de início de cutscene)."
                    : "Queda abrupta de utilização 3D durante carga ativa.",
                detail,
                recentHistory, sample, captureProcesses, cooldownSec: 10);
        }

        // 3. Thermal throttling
        var thermalReason = gpu.ActiveThrottleReasons.FirstOrDefault(r => r.Contains("Thermal", StringComparison.OrdinalIgnoreCase));
        var cpuTemp = sample.PowerRails?.CpuPackageTempC;
        if (thermalReason != null || gpu.TemperatureC >= 83 || gpu.HotSpotTempC >= 95 || cpuTemp >= 90)
        {
            var severity = (thermalReason != null || gpu.TemperatureC >= 88 || gpu.HotSpotTempC >= 100 || cpuTemp >= 95)
                ? IncidentSeverity.Critical
                : IncidentSeverity.Warning;
            AddIfNotDebounced(created, sample.TimestampUtc, IncidentType.ThermalThrottling, severity,
                "Alerta térmico / possível throttling",
                $"GPU: {gpu.TemperatureC?.ToString("F1") ?? "N/A"}°C | HotSpot: {gpu.HotSpotTempC?.ToString("F1") ?? "N/A"}°C | CPU: {cpuTemp?.ToString("F1") ?? "N/A"}°C",
                thermalReason != null ? $"NVML Throttle Flag: {thermalReason}" : "Temperatura acima do limite seguro",
                recentHistory, sample, captureProcesses, cooldownSec: 20);
        }

        // 4. Power anomaly (HwPowerBrake, sudden collapse under load, +12V out of ATX ±5% spec)
        var powerBrake = gpu.ActiveThrottleReasons.Contains("HwPowerBrakeSlowdown");
        var v12 = sample.PowerRails?.V12RailV;
        var powerDrop = _prevPowerW.HasValue && _prevPowerW.Value >= 110 && gpu.PowerDrawW.HasValue && gpu.PowerDrawW.Value <= 30 && gpu3D <= 15;
        if (powerBrake || (v12.HasValue && (v12.Value < 11.4 || v12.Value > 12.6)) || powerDrop)
        {
            var sev = (powerBrake || (v12.HasValue && (v12.Value < 11.3 || v12.Value > 12.7)))
                ? IncidentSeverity.Critical
                : IncidentSeverity.Warning;
            var reason = powerBrake
                ? "GPU acionou HwPowerBrakeSlowdown (alerta de energia/PCIe)."
                : v12.HasValue && (v12.Value < 11.4 || v12.Value > 12.6)
                    ? $"Linha +12V fora da tolerância ATX (±5%): {v12:F3} V."
                    : $"Queda abrupta de potência GPU: {_prevPowerW:F1}W → {gpu.PowerDrawW:F1}W.";
            AddIfNotDebounced(created, sample.TimestampUtc, IncidentType.PowerAnomaly, sev,
                "Anomalia de energia / fonte",
                reason,
                $"Power: {gpu.PowerDrawW:F1}W / {gpu.PowerLimitW:F1}W | +12V: {v12?.ToString("F3") ?? "N/A"}V",
                recentHistory, sample, captureProcesses, cooldownSec: 15);
        }

        // 5. Storage bottleneck (high latency, queue, or critically full disk under active IO)
        var badDisk = sample.Disks.FirstOrDefault(d =>
            d.AvgReadLatencyMs > 50 || d.AvgWriteLatencyMs > 50 || d.QueueLength > 4 ||
            (d.ActiveTimePct >= 95 && (d.ReadMBps + d.WriteMBps) > 20));
        if (badDisk != null)
        {
            var maxLat = Math.Max(badDisk.AvgReadLatencyMs, badDisk.AvgWriteLatencyMs);
            var sev = maxLat > 120 || badDisk.FreeSpacePct is > 0 and < 10 ? IncidentSeverity.Critical : IncidentSeverity.Warning;
            AddIfNotDebounced(created, sample.TimestampUtc, IncidentType.StorageBottleneck, sev,
                $"Gargalo de disco ({badDisk.DriveLetters})",
                $"Latência: R {badDisk.AvgReadLatencyMs:F1} ms / W {badDisk.AvgWriteLatencyMs:F1} ms | Fila: {badDisk.QueueLength:F2} | Uso: {badDisk.ActiveTimePct:F0}% | Livre: {badDisk.FreeSpacePct:F1}%.",
                $"Disco {badDisk.DiskInstance} R={badDisk.ReadMBps:F1} MB/s W={badDisk.WriteMBps:F1} MB/s",
                recentHistory, sample, captureProcesses, cooldownSec: 15);
        }

        // 6. VRAM or RAM saturation / heavy paging
        var vramPct = gpu.VramTotalMB is > 0 && gpu.VramUsedMB.HasValue
            ? (gpu.VramUsedMB.Value / gpu.VramTotalMB.Value) * 100.0
            : 0;
        var sharedVramSpill = (gpu.SharedVramUsedMB ?? 0) > 1024 && vramPct >= 85;
        if (vramPct >= 92 || sharedVramSpill || sample.RamUsedPct >= 90 || sample.PagesPerSec > 500)
        {
            var sev = (sharedVramSpill || vramPct >= 96 || sample.PagesPerSec > 1500)
                ? IncidentSeverity.Critical
                : IncidentSeverity.Warning;
            AddIfNotDebounced(created, sample.TimestampUtc, IncidentType.VramOrRamSaturation, sev,
                sharedVramSpill ? "Estouro de VRAM (spill para RAM)" : "Saturação de VRAM/RAM/Paginação",
                $"VRAM: {gpu.VramUsedMB:F0}/{gpu.VramTotalMB:F0} MB ({vramPct:F0}%) | Shared: {gpu.SharedVramUsedMB:F0} MB | RAM: {sample.RamUsedPct:F0}% | Pages/s: {sample.PagesPerSec:F0}",
                $"Commit: {sample.CommitChargePct:F0}% | Pagefile: {sample.PagefileUsagePct:F0}%",
                recentHistory, sample, captureProcesses, cooldownSec: 20);
        }

        // 7. Dynamic PCIe downgrade under load
        if (_baselinePcieGen.HasValue && _baselinePcieWidth.HasValue && gpu3D >= 40 &&
            ((gpu.PcieGenCurrent.HasValue && gpu.PcieGenCurrent.Value < _baselinePcieGen.Value) ||
             (gpu.PcieWidthCurrent.HasValue && gpu.PcieWidthCurrent.Value < _baselinePcieWidth.Value)))
        {
            AddIfNotDebounced(created, sample.TimestampUtc, IncidentType.PcieOrHardwareError, IncidentSeverity.Warning,
                "Queda de velocidade/lanes PCIe sob carga",
                $"Link PCIe caiu de Gen{_baselinePcieGen} x{_baselinePcieWidth} para Gen{gpu.PcieGenCurrent} x{gpu.PcieWidthCurrent} durante carga 3D.",
                $"GPU 3D: {gpu3D:F0}% | TX: {gpu.PcieTxKBps:F0} KB/s | RX: {gpu.PcieRxKBps:F0} KB/s",
                recentHistory, sample, captureProcesses, cooldownSec: 30);
        }

        _prevGpu3D = gpu3D;
        _prevPowerW = gpu.PowerDrawW;
        return created;
    }

    public IncidentRecord? ProcessEvent(
        SystemEventRecord ev,
        IReadOnlyList<TelemetrySample>? recentHistory = null,
        Func<List<ProcessSnapshot>>? captureProcesses = null)
    {
        IncidentType? type = null;
        IncidentSeverity severity = ev.Level switch
        {
            "Critical" => IncidentSeverity.Critical,
            "Error" => IncidentSeverity.Critical,
            "Warning" => IncidentSeverity.Warning,
            _ => IncidentSeverity.Info
        };
        string title = $"{ev.ProviderName} (ID {ev.EventId})";

        if (ev.ProviderName.Equals("ManualMarker", StringComparison.OrdinalIgnoreCase))
        {
            type = IncidentType.ManualMarker;
            severity = IncidentSeverity.Warning;
            title = "Marcação manual do usuário";
        }
        else if (ev.ProviderName.Equals("GameSentinel.Display", StringComparison.OrdinalIgnoreCase) && ev.EventId == 4201)
        {
            type = IncidentType.MonitorDisconnect;
            severity = IncidentSeverity.Critical;
            title = "Monitor desconectado / apagão detectado";
        }
        else if (ev.ProviderName.Contains("nvlddmkm", StringComparison.OrdinalIgnoreCase) ||
                 (ev.ProviderName.Equals("Display", StringComparison.OrdinalIgnoreCase) && ev.EventId == 4101) ||
                 ev.ProviderName.Contains("DxgKrnl", StringComparison.OrdinalIgnoreCase) ||
                 ev.ProviderName.Contains("Desktop Window Manager", StringComparison.OrdinalIgnoreCase) ||
                 (ev.ProviderName.Equals("Windows Error Reporting", StringComparison.OrdinalIgnoreCase) &&
                  (ev.Message.Contains("LiveKernelEvent", StringComparison.OrdinalIgnoreCase) ||
                   ev.Message.Contains("141", StringComparison.OrdinalIgnoreCase) ||
                   ev.Message.Contains("117", StringComparison.OrdinalIgnoreCase))))
        {
            type = IncidentType.GpuDriverReset;
            severity = IncidentSeverity.Critical;
            title = ev.ProviderName.Contains("nvlddmkm", StringComparison.OrdinalIgnoreCase)
                ? $"Erro de driver NVIDIA (nvlddmkm ID {ev.EventId})"
                : $"Reset / falha gráfica ({ev.ProviderName} ID {ev.EventId})";
        }
        else if (ev.ProviderName.Contains("Kernel-Power", StringComparison.OrdinalIgnoreCase) && ev.EventId == 41)
        {
            type = IncidentType.PowerAnomaly;
            severity = IncidentSeverity.Critical;
            title = "Reinício/queda inesperada de energia (Kernel-Power 41)";
        }
        else if (ev.ProviderName.Contains("WHEA", StringComparison.OrdinalIgnoreCase))
        {
            type = IncidentType.PcieOrHardwareError;
            severity = IncidentSeverity.Critical;
            title = $"Erro de hardware / barramento PCIe (WHEA ID {ev.EventId})";
        }
        else if (ev.Category.Equals("Armazenamento", StringComparison.OrdinalIgnoreCase))
        {
            type = IncidentType.StorageBottleneck;
            title = $"Alerta de disco/controladora ({ev.ProviderName} ID {ev.EventId})";
        }
        else if (ev.ProviderName.Equals("Application Hang", StringComparison.OrdinalIgnoreCase) ||
                 ev.ProviderName.Equals("Application Error", StringComparison.OrdinalIgnoreCase))
        {
            type = IncidentType.GameFreezeOrStutter;
            title = ev.ProviderName.Equals("Application Hang", StringComparison.OrdinalIgnoreCase)
                ? "Aplicativo/jogo travou (Application Hang)"
                : "Falha crítica de aplicativo/jogo (Application Error)";
        }

        if (type == null) return null;

        // Manual markers are never debounced; burst events from same type group within 10s
        lock (_lock)
        {
            if (type != IncidentType.ManualMarker && _lastIncidentTime.TryGetValue(type.Value, out var lastTs))
            {
                var diff = (ev.TimestampUtc - lastTs).TotalSeconds;
                if (diff >= 0 && diff < 10)
                {
                    var existingIdx = _incidents.FindLastIndex(i => i.Type == type.Value);
                    if (existingIdx >= 0)
                    {
                        var existing = _incidents[existingIdx];
                        _incidents[existingIdx] = existing with
                        {
                            EndTimestampUtc = ev.TimestampUtc > existing.EndTimestampUtc ? ev.TimestampUtc : existing.EndTimestampUtc,
                            EventCount = existing.EventCount + 1,
                            TriggerDetails = existing.TriggerDetails + $" | +{ev.ProviderName}:{ev.EventId}"
                        };
                        return _incidents[existingIdx];
                    }
                }
            }

            _lastIncidentTime[type.Value] = ev.TimestampUtc;
            var latestSample = recentHistory is { Count: > 0 } ? recentHistory[^1] : null;
            var inc = new IncidentRecord(
                Id: $"INC_{ev.TimestampUtc.Ticks}_{Guid.NewGuid().ToString("N")[..6]}",
                TimestampUtc: ev.TimestampUtc,
                EndTimestampUtc: ev.TimestampUtc,
                Type: type.Value,
                Severity: severity,
                Title: title,
                Summary: string.IsNullOrWhiteSpace(ev.Message) ? $"Evento {ev.ProviderName} ID {ev.EventId} registrado." : ev.Message,
                TriggerDetails: $"{ev.Source} / {ev.ProviderName} ID {ev.EventId} ({ev.Level})",
                TopProcesses: captureProcesses?.Invoke() ?? [],
                PreWindowSummary: BuildWindowSummary(recentHistory, ev.TimestampUtc.AddSeconds(-15), ev.TimestampUtc.AddSeconds(-1)),
                DuringSummary: latestSample != null ? SummarizeSingle(latestSample) : "Evento registrado sem amostra simultânea (histórico).",
                PostWindowSummary: "Aguardando janela pós-evento.");

            _incidents.Add(inc);
            return inc;
        }
    }

    public List<IncidentRecord> AnalyzeBatch(MonitoringSessionSummary session)
    {
        Reset();
        for (var i = 0; i < session.Samples.Count; i++)
        {
            var sample = session.Samples[i];
            var startIdx = Math.Max(0, i - 30);
            var history = session.Samples.GetRange(startIdx, i - startIdx + 1);
            ProcessSample(sample, history);
        }

        foreach (var ev in session.Events.OrderBy(e => e.TimestampUtc))
        {
            var history = session.Samples
                .Where(s => s.TimestampUtc >= ev.TimestampUtc.AddSeconds(-30) && s.TimestampUtc <= ev.TimestampUtc)
                .ToList();
            ProcessEvent(ev, history);
        }

        // Fill post-window summaries for all incidents where sample data exists
        lock (_lock)
        {
            for (var i = 0; i < _incidents.Count; i++)
            {
                var inc = _incidents[i];
                var post = BuildWindowSummary(session.Samples, inc.EndTimestampUtc.AddSeconds(1), inc.EndTimestampUtc.AddSeconds(15));
                if (!string.IsNullOrWhiteSpace(post) && post != "Sem amostras nesta janela.")
                    _incidents[i] = inc with { PostWindowSummary = post };
            }
            return _incidents.OrderBy(x => x.TimestampUtc).ToList();
        }
    }

    private void AddIfNotDebounced(
        List<IncidentRecord> created,
        DateTime ts,
        IncidentType type,
        IncidentSeverity severity,
        string title,
        string summary,
        string triggerDetails,
        IReadOnlyList<TelemetrySample> recentHistory,
        TelemetrySample current,
        Func<List<ProcessSnapshot>>? captureProcesses,
        int cooldownSec)
    {
        lock (_lock)
        {
            if (_lastIncidentTime.TryGetValue(type, out var lastTs) && (ts - lastTs).TotalSeconds < cooldownSec)
                return;
            _lastIncidentTime[type] = ts;

            var inc = new IncidentRecord(
                Id: $"INC_{ts.Ticks}_{Guid.NewGuid().ToString("N")[..6]}",
                TimestampUtc: ts,
                EndTimestampUtc: ts,
                Type: type,
                Severity: severity,
                Title: title,
                Summary: summary,
                TriggerDetails: triggerDetails,
                TopProcesses: captureProcesses?.Invoke() ?? [],
                PreWindowSummary: BuildWindowSummary(recentHistory, ts.AddSeconds(-15), ts.AddSeconds(-1)),
                DuringSummary: SummarizeSingle(current),
                PostWindowSummary: "Aguardando janela pós-evento.");

            _incidents.Add(inc);
            created.Add(inc);
        }
    }

    private static string BuildWindowSummary(IReadOnlyList<TelemetrySample>? samples, DateTime fromUtc, DateTime toUtc)
    {
        if (samples == null || samples.Count == 0)
            return "Sem amostras nesta janela.";

        var slice = samples.Where(s => s.TimestampUtc >= fromUtc && s.TimestampUtc <= toUtc).ToList();
        if (slice.Count == 0)
            return "Sem amostras nesta janela.";

        var avgGpuT = slice.Where(s => s.Gpu.TemperatureC.HasValue).Select(s => s.Gpu.TemperatureC!.Value).DefaultIfEmpty(0).Average();
        var maxPwr = slice.Where(s => s.Gpu.PowerDrawW.HasValue).Select(s => s.Gpu.PowerDrawW!.Value).DefaultIfEmpty(0).Max();
        var maxVram = slice.Where(s => s.Gpu.VramUsedMB.HasValue).Select(s => s.Gpu.VramUsedMB!.Value).DefaultIfEmpty(0).Max();
        var avgCpu = slice.Average(s => s.CpuTotalPct);
        var maxPages = slice.Max(s => s.PagesPerSec);
        var maxDiskLat = slice.SelectMany(s => s.Disks).Select(d => Math.Max(d.AvgReadLatencyMs, d.AvgWriteLatencyMs)).DefaultIfEmpty(0).Max();

        return $"GPU {avgGpuT:F0}°C / máx {maxPwr:F0}W / VRAM máx {maxVram:F0} MB | CPU {avgCpu:F0}% | Disk Lat máx {maxDiskLat:F1} ms | Pages/s máx {maxPages:F0}";
    }

    private static string SummarizeSingle(TelemetrySample s)
    {
        var maxDiskLat = s.Disks.Count > 0 ? s.Disks.Max(d => Math.Max(d.AvgReadLatencyMs, d.AvgWriteLatencyMs)) : 0;
        var gpu3D = s.Gpu.Engine3DUtilPct ?? s.Gpu.GpuUtilPct ?? 0;
        var v12 = s.PowerRails?.V12RailV;
        var v12Str = v12.HasValue ? $" | +12V {v12:F3}V" : "";
        return $"GPU {s.Gpu.TemperatureC:F0}°C, {s.Gpu.PowerDrawW:F1}W, 3D {gpu3D:F0}%, VRAM {s.Gpu.VramUsedMB:F0}/{s.Gpu.VramTotalMB:F0} MB | CPU {s.CpuTotalPct:F0}% | Disk Lat {maxDiskLat:F1} ms | Pages/s {s.PagesPerSec:F0} | Monitores {s.ActiveMonitorCount}{v12Str}";
    }
}
