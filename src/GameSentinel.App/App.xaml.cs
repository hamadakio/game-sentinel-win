using System.IO;
using System.Text.Json;
using GameSentinel.Analysis.Detection;
using GameSentinel.Analysis.Diagnostics;
using GameSentinel.Analysis.Reporting;
using GameSentinel.Core.Models;
using GameSentinel.Core.Session;

namespace GameSentinel.App;

public partial class App : System.Windows.Application
{
    protected override async void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Length > 0)
        {
            var mode = e.Args[0].ToLowerInvariant();
            if (mode == "--historical-report")
            {
                var outDir = e.Args.Length > 1 ? e.Args[1] : null;
                var code = RunHistoricalCli(outDir);
                Shutdown(code);
                return;
            }
            if (mode == "--smoke-test")
            {
                var seconds = e.Args.Length > 1 && int.TryParse(e.Args[1], out var s) ? Math.Clamp(s, 2, 30) : 5;
                var outDir = e.Args.Length > 2 ? e.Args[2] : null;
                var code = await RunSmokeTestCliAsync(seconds, outDir);
                Shutdown(code);
                return;
            }
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    private static int RunHistoricalCli(string? outputDir)
    {
        try
        {
            var scanner = new HistoricalEventScanner();
            var session = scanner.Scan(30);
            var analyzer = new RootCauseAnalyzer();
            var data = analyzer.Analyze(session);
            var files = new ReportGenerator().Generate(data, outputDir);

            WriteCliResult(files.OutputDirectory, new
            {
                mode = "historical",
                sessionId = session.SessionId,
                events = session.Events.Count,
                incidents = session.Incidents.Count,
                executiveSummary = data.ExecutiveSummary,
                htmlPath = files.HtmlPath,
                markdownPath = files.MarkdownPath,
                jsonPath = files.JsonPath,
                csvPath = files.CsvPath
            });
            return 0;
        }
        catch (Exception ex)
        {
            WriteCliError(outputDir, ex);
            return 1;
        }
    }

    private static async Task<int> RunSmokeTestCliAsync(int seconds, string? outputDir)
    {
        try
        {
            using var coordinator = new MonitoringSessionCoordinator();
            var detector = new IncidentDetector();
            var samples = new List<TelemetrySample>();
            coordinator.SampleCollected += (_, sample) =>
            {
                lock (samples) samples.Add(sample);
                detector.ProcessSample(sample, coordinator.GetRingBufferSnapshot(), () => coordinator.CaptureTopProcesses(6));
            };
            coordinator.EventCaptured += (_, ev) =>
            {
                detector.ProcessEvent(ev, coordinator.GetRingBufferSnapshot(), () => coordinator.CaptureTopProcesses(6));
            };

            coordinator.Start();
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            coordinator.AddManualMarker("Smoke-test automático de verificação");
            await Task.Delay(600);

            var session = await coordinator.StopAsync([.. detector.Incidents]);
            var data = new RootCauseAnalyzer().Analyze(session);
            var files = new ReportGenerator().Generate(data, outputDir);

            WriteCliResult(files.OutputDirectory, new
            {
                mode = "smoke-test",
                sessionId = session.SessionId,
                databasePath = coordinator.CurrentDatabasePath,
                sampleCount = session.Samples.Count,
                eventCount = session.Events.Count,
                incidentCount = session.Incidents.Count,
                gpuName = session.Inventory.GpuName,
                pcie = $"Gen{session.Inventory.GpuPcieCurrentGen} x{session.Inventory.GpuPcieCurrentWidth}",
                monitorCount = session.Inventory.Monitors.Count,
                monitors = session.Inventory.Monitors.Select(m => m.FriendlyName).ToList(),
                lastSample = session.Samples.LastOrDefault(),
                executiveSummary = data.ExecutiveSummary,
                htmlPath = files.HtmlPath,
                markdownPath = files.MarkdownPath
            });
            return 0;
        }
        catch (Exception ex)
        {
            WriteCliError(outputDir, ex);
            return 1;
        }
    }

    private static void WriteCliResult(string outputDir, object payload)
    {
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        var summaryPath = Path.Combine(outputDir, "cli-result.json");
        File.WriteAllText(summaryPath, json);
        try { Console.WriteLine(json); } catch { }
    }

    private static void WriteCliError(string? outputDir, Exception ex)
    {
        var dir = outputDir ?? ReportGenerator.DefaultReportsRoot;
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "cli-error.txt"), ex.ToString());
        try { Console.Error.WriteLine(ex.ToString()); } catch { }
    }
}
