using System.Diagnostics.Eventing.Reader;
using GameSentinel.Analysis.Detection;
using GameSentinel.Core.Collectors;
using GameSentinel.Core.Models;

namespace GameSentinel.Analysis.Diagnostics;

public sealed class HistoricalEventScanner
{
    public MonitoringSessionSummary Scan(int days = 30)
    {
        var now = DateTime.UtcNow;
        var since = now.AddDays(-Math.Max(1, days));

        using var nvml = new NvmlCollector();
        var hwInfo = new HWiNfoSharedMemoryReader();
        var invCollector = new SystemInventoryCollector();
        var inventory = invCollector.Collect(nvml, hwInfo);

        var events = new List<SystemEventRecord>();
        QueryChannel("System", EventLogMonitor.SystemXPathFilter, since, events);
        QueryChannel("Application", EventLogMonitor.ApplicationXPathFilter, since, events);

        // Deduplicate repeated Windows Error Reporting queue re-submissions of the exact same LiveKernelEvent dump
        var deduped = new List<SystemEventRecord>();
        var seenWerKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ev in events.OrderByDescending(e => e.TimestampUtc))
        {
            if (ev.ProviderName.Equals("Windows Error Reporting", StringComparison.OrdinalIgnoreCase) && ev.EventId == 1001)
            {
                var sig = ExtractWerSignature(ev.Message);
                if (!seenWerKeys.Add(sig))
                    continue;
            }
            deduped.Add(ev);
        }
        events = deduped.OrderBy(e => e.TimestampUtc).ToList();

        var session = new MonitoringSessionSummary(
            SessionId: $"hist_{now:yyyyMMdd-HHmmss}",
            StartedUtc: since,
            EndedUtc: now,
            Mode: "Historical",
            Inventory: inventory,
            Samples: [],
            Events: events,
            Incidents: []);

        var detector = new IncidentDetector();
        var incidents = detector.AnalyzeBatch(session);

        return session with { Incidents = incidents };
    }

    private static void QueryChannel(string logName, string baseXPath, DateTime sinceUtc, List<SystemEventRecord> output)
    {
        try
        {
            var iso = sinceUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            // Inject TimeCreated filter into existing XPath
            var timeFilter = $"TimeCreated[@SystemTime>='{iso}'] and ";
            var xPath = baseXPath.Replace("*[System[", $"*[System[{timeFilter}", StringComparison.Ordinal);

            var query = new EventLogQuery(logName, PathType.LogName, xPath)
            {
                ReverseDirection = true
            };

            using var reader = new EventLogReader(query);
            int maxEvents = 500;
            for (int i = 0; i < maxEvents; i++)
            {
                using var record = reader.ReadEvent();
                if (record == null) break;
                var converted = EventLogMonitor.ConvertEventRecord(record);
                if (converted != null)
                    output.Add(converted);
            }
        }
        catch
        {
            // Degrade gracefully if a channel is inaccessible
        }
    }

    private static string ExtractWerSignature(string message)
    {
        var idx = message.IndexOf("WATCHDOG-", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var end = message.IndexOf(".dmp", idx, StringComparison.OrdinalIgnoreCase);
            if (end > idx)
                return message.Substring(idx, end - idx + 4);
        }
        return message.Length > 120 ? message[..120] : message;
    }
}
