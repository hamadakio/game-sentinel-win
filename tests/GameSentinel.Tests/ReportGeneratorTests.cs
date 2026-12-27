using GameSentinel.Analysis.Diagnostics;
using GameSentinel.Analysis.Reporting;
using GameSentinel.Core.Models;
using Xunit;

namespace GameSentinel.Tests;

public class ReportGeneratorTests
{
    [Fact]
    public void Generate_CreatesAllFourReportFormatsOffline()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"gs_rep_{Guid.NewGuid():N}");
        try
        {
            var t0 = DateTime.UtcNow;
            var inv = new SystemInventorySnapshot(
                t0, "Ryzen 7 5700X", 8, 16, 32, "RTX 5060 Ti", "621.47", 8151, 3, 16, 3, 8,
                [new DriveInventoryInfo("C:", "OS", "SSD", "NVMe", 464.7, 14.6, 3.1, "Healthy")],
                [new DisplayMonitorInfo(@"\\.\DISPLAY1", "AOC <27G4>", 1920, 1080, 180, true, true, "DisplayPort")],
                "Equilibrado", "Windows 11", false, false, 0, []);

            var samples = new List<TelemetrySample>
            {
                new(t0, 0, 20, 100, 10000, 22000, 31, 35, 1, 5, 20,
                    new GpuTelemetry(true, "RTX 5060 Ti", 55, null, null, 60, 180, 2500, 14001, 3200, 8151, 30, 8, 0, 0, 3, 3, 8, 16, 5, 5, 30, 0, []),
                    [new DiskTelemetry("0 C:", "C:", 5, 0.1, 1, 1, 0.5, 0.5, 14.6, 3.1)],
                    null, 1, ["AOC <27G4>"], null),
                new(t0.AddSeconds(1), 1, 30, 100, 10200, 21800, 32, 36, 1, 15, 40,
                    new GpuTelemetry(true, "RTX 5060 Ti", 57, null, null, 90, 180, 2550, 14001, 3500, 8151, 60, 12, 0, 0, 3, 3, 8, 16, 10, 10, 35, 0, []),
                    [new DiskTelemetry("0 C:", "C:", 12, 0.2, 5, 2, 1.5, 1.8, 14.6, 3.1)],
                    null, 1, ["AOC <27G4>"], null)
            };

            var session = new MonitoringSessionSummary("rep1", t0, t0.AddSeconds(2), "Live", inv, samples, [], []);
            var reportData = new RootCauseAnalyzer().Analyze(session);
            var files = new ReportGenerator().Generate(reportData, tempDir);

            Assert.True(File.Exists(files.HtmlPath));
            Assert.True(File.Exists(files.MarkdownPath));
            Assert.True(File.Exists(files.JsonPath));
            Assert.True(File.Exists(files.CsvPath));

            var html = File.ReadAllText(files.HtmlPath);
            Assert.Contains("GameSentinel", html);
            Assert.Contains("drawChart", html);
            Assert.Contains("AOC &lt;27G4&gt;", html); // Proper HTML escaping
            Assert.DoesNotContain("https://cdn", html, StringComparison.OrdinalIgnoreCase);

            var md = File.ReadAllText(files.MarkdownPath);
            Assert.Contains("Resumo Executivo", md);
            Assert.Contains("Por que 2 monitores desligam", md);

            var csvLines = File.ReadAllLines(files.CsvPath);
            Assert.Equal(3, csvLines.Length); // header + 2 samples
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
