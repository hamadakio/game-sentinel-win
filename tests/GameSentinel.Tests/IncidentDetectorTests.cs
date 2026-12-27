using GameSentinel.Analysis.Detection;
using GameSentinel.Core.Models;
using Xunit;

namespace GameSentinel.Tests;

public class IncidentDetectorTests
{
    private static TelemetrySample MakeSample(DateTime ts, double sec, double gpu3D = 80, int monitors = 3, bool isHung = false, double diskLat = 2) =>
        new(
            ts, sec, 35, 100, 14000, 18000, 44, 48, 5, 10, 50,
            new GpuTelemetry(true, "RTX 5060 Ti", 65, null, null, 130, 180, 2550, 14001, 5000, 8151, gpu3D, 40, 25, 0, 3, 3, 8, 16, 100, 100, 55, 0, [], 150, gpu3D, 25),
            [new DiskTelemetry("0 C:", "C:", diskLat > 50 ? 98 : 20, diskLat > 50 ? 6 : 0.5, 50, 10, diskLat, diskLat, 14, 3.0)],
            null, monitors, Enumerable.Range(1, monitors).Select(i => $"Mon{i}").ToList(),
            new ForegroundProcessInfo(42, "CyberGame.exe", "CyberGame", isHung, isHung ? 260 : 4, 30, 5000, 20));

    [Fact]
    public void DetectsMonitorDropAndSudden3DFreeze()
    {
        var detector = new IncidentDetector();
        var t0 = DateTime.UtcNow;
        var s1 = MakeSample(t0, 0, gpu3D: 85, monitors: 3);
        var s2 = MakeSample(t0.AddSeconds(1), 1, gpu3D: 2, monitors: 1, diskLat: 110);

        Assert.Empty(detector.ProcessSample(s1, [s1]));
        var inc = detector.ProcessSample(s2, [s1, s2]);

        Assert.Contains(inc, i => i.Type == IncidentType.MonitorDisconnect);
        Assert.Contains(inc, i => i.Type == IncidentType.GameFreezeOrStutter);
        Assert.Contains(inc, i => i.Type == IncidentType.StorageBottleneck);
    }

    [Fact]
    public void GroupsBurstNvlddmkmEventsWithin10Seconds()
    {
        var detector = new IncidentDetector();
        var t0 = DateTime.UtcNow;
        for (int i = 0; i < 4; i++)
        {
            detector.ProcessEvent(new SystemEventRecord($"e{i}", t0.AddSeconds(i), "System", "nvlddmkm", 153, "Error", "GPU / Driver", "timeout"));
        }

        Assert.Single(detector.Incidents);
        Assert.Equal(4, detector.Incidents[0].EventCount);
        Assert.Equal(IncidentType.GpuDriverReset, detector.Incidents[0].Type);
    }

    [Fact]
    public void ManualMarkersAreNeverDebounced()
    {
        var detector = new IncidentDetector();
        var t0 = DateTime.UtcNow;
        detector.ProcessEvent(new SystemEventRecord("m1", t0, "GameSentinel", "ManualMarker", 9001, "Warning", "Marcação Manual", "First"));
        detector.ProcessEvent(new SystemEventRecord("m2", t0.AddSeconds(1), "GameSentinel", "ManualMarker", 9001, "Warning", "Marcação Manual", "Second"));

        Assert.Equal(2, detector.Incidents.Count);
    }
}
