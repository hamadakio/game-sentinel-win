using GameSentinel.Core.Models;
using GameSentinel.Core.Storage;
using Xunit;

namespace GameSentinel.Tests;

public class TelemetryRepositoryTests
{
    [Fact]
    public void RoundTrip_SavesAndLoadsSessionSamplesEventsIncidents()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"gs_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "session.db");

        try
        {
            var t0 = DateTime.UtcNow;
            var inv = new SystemInventorySnapshot(
                t0, "Ryzen 7 5700X", 8, 16, 32, "RTX 5060 Ti", "621.47", 8151, 3, 16, 3, 8,
                [new DriveInventoryInfo("C:", "OS", "SSD", "NVMe", 464.7, 14.6, 3.1, "Healthy")],
                [new DisplayMonitorInfo(@"\\.\DISPLAY1", "AOC 27G4", 1920, 1080, 180, true, true, "DisplayPort")],
                "Equilibrado", "Windows 11", false, false, 0, []);

            var sample = new TelemetrySample(
                t0, 1.5, 42, 100, 12000, 20000, 37.5, 40, 2, 15, 100,
                new GpuTelemetry(true, "RTX 5060 Ti", 58, null, null, 75, 180, 2500, 14001, 3500, 8151, 35, 10, 0, 0, 3, 3, 8, 16, 10, 10, 35, 0, []),
                [new DiskTelemetry("0 C:", "C:", 12, 0.2, 5, 2, 1.5, 1.8, 14.6, 3.1)],
                null, 1, ["AOC 27G4"], null);

            var ev = new SystemEventRecord("ev1", t0, "System", "nvlddmkm", 153, "Error", "GPU / Driver", "Test");
            var inc = new IncidentRecord("inc1", t0, t0, IncidentType.GpuDriverReset, IncidentSeverity.Critical, "Reset", "Sum", "Trig", [], "Pre", "Dur", "Post", 1);

            using (var repo = new TelemetryRepository(dbPath))
            {
                repo.SaveSessionHeader("sess1", t0, t0.AddSeconds(10), "Live", inv);
                repo.InsertSamplesBatch("sess1", [sample]);
                repo.InsertEventsBatch("sess1", [ev]);
                repo.InsertIncidentsBatch("sess1", [inc]);
            }

            using (var repo = new TelemetryRepository(dbPath))
            {
                var loaded = repo.LoadSession("sess1");
                Assert.NotNull(loaded);
                Assert.Equal("sess1", loaded!.SessionId);
                Assert.Single(loaded.Samples);
                Assert.Single(loaded.Events);
                Assert.Single(loaded.Incidents);
                Assert.Equal("RTX 5060 Ti", loaded.Inventory.GpuName);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
