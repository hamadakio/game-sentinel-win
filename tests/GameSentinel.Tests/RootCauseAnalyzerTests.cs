using GameSentinel.Analysis.Detection;
using GameSentinel.Analysis.Diagnostics;
using GameSentinel.Core.Models;
using Xunit;

namespace GameSentinel.Tests;

public class RootCauseAnalyzerTests
{
    private static SystemInventorySnapshot BaseInventory(double cFreePct = 35, double vramMB = 8151, int pcieGen = 3, int pcieWidth = 8) =>
        new(
            CapturedUtc: DateTime.UtcNow,
            CpuName: "AMD Ryzen 7 5700X",
            CpuCores: 8,
            CpuLogicalProcessors: 16,
            RamTotalGB: 32,
            GpuName: "NVIDIA GeForce RTX 5060 Ti",
            GpuDriverVersion: "621.47",
            GpuVramTotalMB: vramMB,
            GpuPcieMaxGen: 3,
            GpuPcieMaxWidth: 16,
            GpuPcieCurrentGen: pcieGen,
            GpuPcieCurrentWidth: pcieWidth,
            Drives:
            [
                new DriveInventoryInfo("C:", "OS", "SSD", "NVMe", 464.7, 464.7 * cFreePct / 100.0, cFreePct, "Healthy"),
                new DriveInventoryInfo("E:", "SSD", "SSD", "SATA", 476.9, 68.0, 14.2, "Healthy")
            ],
            Monitors:
            [
                new DisplayMonitorInfo(@"\\.\DISPLAY1", "AOC 27G4", 1920, 1080, 180, true, true, "DisplayPort"),
                new DisplayMonitorInfo(@"\\.\DISPLAY2", "LG FULL HD", 1920, 1080, 75, false, true, "HDMI"),
                new DisplayMonitorInfo(@"\\.\DISPLAY3", "ARZOPA", 1920, 1080, 144, false, true, "DisplayPort")
            ],
            PowerPlanName: "Equilibrado",
            OsVersion: "Windows 11 Pro",
            IsAdmin: false,
            HwInfoConnected: false,
            LiveKernelDumpCount: 0,
            LiveKernelDumpFiles: []);

    private static TelemetrySample SampleAt(
        DateTime ts,
        double sec,
        double gpuTemp = 62,
        double gpuPower = 120,
        double gpu3D = 80,
        double vramUsed = 5000,
        double sharedVram = 200,
        double ramPct = 50,
        double pagesPerSec = 10,
        double diskLatMs = 2,
        double freePct = 35,
        int monitors = 3,
        List<string>? throttle = null,
        PowerRailTelemetry? rails = null) =>
        new(
            TimestampUtc: ts,
            ElapsedSeconds: sec,
            CpuTotalPct: 45,
            CpuPerformancePct: 100,
            RamUsedMB: 16000,
            RamAvailableMB: 16000,
            RamUsedPct: ramPct,
            CommitChargePct: ramPct,
            PagefileUsagePct: 10,
            PagesPerSec: pagesPerSec,
            PageFaultsPerSec: pagesPerSec * 10,
            Gpu: new GpuTelemetry(
                IsAvailable: true,
                Name: "RTX 5060 Ti",
                TemperatureC: gpuTemp,
                HotSpotTempC: null,
                MemoryJunctionTempC: null,
                PowerDrawW: gpuPower,
                PowerLimitW: 180,
                GraphicsClockMHz: 2550,
                MemoryClockMHz: 14001,
                VramUsedMB: vramUsed,
                VramTotalMB: 8151,
                GpuUtilPct: gpu3D,
                MemoryUtilPct: 40,
                DecoderUtilPct: 0,
                EncoderUtilPct: 0,
                PcieGenCurrent: 3,
                PcieGenMax: 3,
                PcieWidthCurrent: 8,
                PcieWidthMax: 16,
                PcieTxKBps: 1000,
                PcieRxKBps: 1000,
                FanSpeedPct: 50,
                ClocksEventReasonsBitmask: 0,
                ActiveThrottleReasons: throttle ?? [],
                SharedVramUsedMB: sharedVram,
                Engine3DUtilPct: gpu3D),
            Disks: [new DiskTelemetry("0 C:", "C:", 25, 0.5, 40, 10, diskLatMs, diskLatMs, 464.7 * freePct / 100.0, freePct)],
            PowerRails: rails,
            ActiveMonitorCount: monitors,
            ActiveMonitorNames: Enumerable.Range(1, monitors).Select(i => $"Mon{i}").ToList(),
            ForegroundProcess: new ForegroundProcessInfo(1234, "Game.exe", "Game", false, 5, 40, 4000, 10));

    [Fact]
    public void NvlddmkmAndMonitorDrop_RanksGpuDriverTdrHighest()
    {
        var t0 = DateTime.UtcNow.AddMinutes(-5);
        var events = new List<SystemEventRecord>
        {
            new("e1", t0.AddSeconds(10), "System", "nvlddmkm", 14, "Error", "GPU / Driver", "GPU error"),
            new("e2", t0.AddSeconds(11), "System", "nvlddmkm", 153, "Error", "GPU / Driver", "TDR timeout"),
            new("e3", t0.AddSeconds(12), "DisplayTopology", "GameSentinel.Display", 4201, "Critical", "Monitores", "3 -> 1")
        };
        var samples = new List<TelemetrySample>
        {
            SampleAt(t0.AddSeconds(8), 8, monitors: 3),
            SampleAt(t0.AddSeconds(12), 12, monitors: 1)
        };

        var session = new MonitoringSessionSummary("s1", t0, t0.AddSeconds(30), "Live", BaseInventory(), samples, events, []);
        var incidents = new IncidentDetector().AnalyzeBatch(session);
        var report = new RootCauseAnalyzer().Analyze(session with { Incidents = incidents });

        var top = report.MonitorDropHypotheses.First();
        Assert.Equal("GPU / Driver / TDR", top.Category);
        Assert.True(top.ConfidencePct >= 80);
        Assert.Contains(report.CategoryScores, c => c.Category == "GPU / Driver / TDR" && c.Status == "Crítico");
    }

    [Fact]
    public void FullSsdAndHighLatency_RanksStorageCriticalForCutscenes()
    {
        var t0 = DateTime.UtcNow.AddMinutes(-2);
        var samples = new List<TelemetrySample>
        {
            SampleAt(t0, 0, diskLatMs: 145, freePct: 3.1, pagesPerSec: 800)
        };
        var session = new MonitoringSessionSummary("s2", t0, t0.AddSeconds(10), "Live", BaseInventory(cFreePct: 3.1), samples, [], []);
        var report = new RootCauseAnalyzer().Analyze(session);

        var top = report.CutsceneStutterHypotheses.First();
        Assert.Equal("Armazenamento / Espaço / Disco", top.Category);
        Assert.True(top.ConfidencePct >= 80);
        Assert.Equal("Crítico", top.Severity);
    }

    [Fact]
    public void Vram8GbSpillover_FlagsMemoryVramCritical()
    {
        var t0 = DateTime.UtcNow.AddMinutes(-2);
        var samples = new List<TelemetrySample>
        {
            SampleAt(t0, 0, vramUsed: 7950, sharedVram: 2100)
        };
        var session = new MonitoringSessionSummary("s3", t0, t0.AddSeconds(10), "Live", BaseInventory(), samples, [], []);
        var report = new RootCauseAnalyzer().Analyze(session);

        Assert.Contains(report.CutsceneStutterHypotheses, h => h.Category == "Memória RAM / VRAM" && h.Severity == "Crítico");
        Assert.Contains(report.CategoryScores, c => c.Category == "Memória RAM / VRAM" && c.Status == "Crítico");
    }

    [Fact]
    public void ThermalThrottling_FlagsTemperatureCritical()
    {
        var t0 = DateTime.UtcNow.AddMinutes(-2);
        var samples = new List<TelemetrySample>
        {
            SampleAt(t0, 0, gpuTemp: 89, throttle: ["HwThermalSlowdown"])
        };
        var session = new MonitoringSessionSummary("s4", t0, t0.AddSeconds(10), "Live", BaseInventory(), samples, [], []);
        var report = new RootCauseAnalyzer().Analyze(session);

        Assert.Contains(report.CategoryScores, c => c.Category == "Temperatura / Thermal" && c.Status == "Crítico");
        Assert.Contains(report.MonitorDropHypotheses, h => h.Category == "Temperatura / Thermal");
    }

    [Fact]
    public void PowerRailDropAndKernelPower41_FlagsPowerCritical()
    {
        var t0 = DateTime.UtcNow.AddMinutes(-2);
        var rails = new PowerRailTelemetry("HWiNFO64", 11.12, 4.95, 3.29, 68, 72, 88, []);
        var samples = new List<TelemetrySample>
        {
            SampleAt(t0, 0, throttle: ["HwPowerBrakeSlowdown"], rails: rails)
        };
        var events = new List<SystemEventRecord>
        {
            new("kp", t0, "System", "Microsoft-Windows-Kernel-Power", 41, "Critical", "Energia / Fonte", "Unexpected reboot")
        };
        var session = new MonitoringSessionSummary("s5", t0, t0.AddSeconds(10), "Live", BaseInventory(), samples, events, []);
        var report = new RootCauseAnalyzer().Analyze(session);

        Assert.Contains(report.CategoryScores, c => c.Category == "Energia / Fonte / Power" && c.Status == "Crítico");
        Assert.Contains(report.MonitorDropHypotheses, h => h.Category == "Energia / Fonte / Power" && h.ConfidencePct >= 80);
    }
}
