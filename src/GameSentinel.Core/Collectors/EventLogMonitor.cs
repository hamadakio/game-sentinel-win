using System.Diagnostics.Eventing.Reader;
using GameSentinel.Core.Models;

namespace GameSentinel.Core.Collectors;

public sealed class EventLogMonitor : IDisposable
{
    public const string SystemXPathFilter =
        "*[System[" +
        "(Provider[@Name='nvlddmkm' or @Name='Display' or @Name='DxgKrnl' or " +
        "@Name='Microsoft-Windows-WHEA-Logger' or @Name='Microsoft-Windows-Kernel-Power' or " +
        "@Name='disk' or @Name='stornvme' or @Name='storahci' or @Name='ntfs' or @Name='volmgr']) " +
        "and (Level=1 or Level=2 or Level=3)]]";

    public const string ApplicationXPathFilter =
        "*[System[" +
        "((Provider[@Name='Application Error'] and EventID=1000) or " +
        "(Provider[@Name='Application Hang'] and EventID=1002) or " +
        "(Provider[@Name='Windows Error Reporting'] and EventID=1001) or " +
        "(Provider[@Name='Desktop Window Manager']))]]";

    private readonly List<EventLogWatcher> _watchers = [];
    private bool _disposed;

    public event EventHandler<SystemEventRecord>? EventCaptured;

    public void Start()
    {
        Stop();
        TryStartWatcher("System", SystemXPathFilter);
        TryStartWatcher("Application", ApplicationXPathFilter);
    }

    private void TryStartWatcher(string logName, string xPath)
    {
        try
        {
            var query = new EventLogQuery(logName, PathType.LogName, xPath);
            var watcher = new EventLogWatcher(query);
            watcher.EventRecordWritten += OnEventRecordWritten;
            watcher.Enabled = true;
            _watchers.Add(watcher);
        }
        catch
        {
            // Channel may be unavailable or restricted; degrade gracefully
        }
    }

    private void OnEventRecordWritten(object? sender, EventRecordWrittenEventArgs e)
    {
        if (e.EventRecord == null) return;
        try
        {
            var rec = ConvertEventRecord(e.EventRecord);
            if (rec != null)
                EventCaptured?.Invoke(this, rec);
        }
        catch { }
    }

    public static SystemEventRecord? ConvertEventRecord(EventRecord ev)
    {
        var provider = ev.ProviderName ?? "Unknown";
        var id = ev.Id;
        var level = ev.Level switch
        {
            1 => "Critical",
            2 => "Error",
            3 => "Warning",
            4 => "Information",
            _ => "Unknown"
        };

        string message;
        try { message = ev.FormatDescription() ?? string.Empty; }
        catch { message = string.Empty; }

        if (string.IsNullOrWhiteSpace(message))
        {
            try
            {
                var props = ev.Properties?.Select(p => p.Value?.ToString()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
                if (props is { Count: > 0 })
                    message = string.Join(" | ", props.Take(5));
            }
            catch { }
        }

        // Filter WER 1001 noise: only keep GPU/LiveKernel/DWM/Game related entries
        if (string.Equals(provider, "Windows Error Reporting", StringComparison.OrdinalIgnoreCase) && id == 1001)
        {
            var m = message;
            var isGpuWer = m.Contains("LiveKernelEvent", StringComparison.OrdinalIgnoreCase) ||
                           m.Contains("nvlddmkm", StringComparison.OrdinalIgnoreCase) ||
                           m.Contains("dwm.exe", StringComparison.OrdinalIgnoreCase) ||
                           m.Contains("VIDEO_TDR", StringComparison.OrdinalIgnoreCase) ||
                           m.Contains("Kernel_117", StringComparison.OrdinalIgnoreCase) ||
                           m.Contains("Kernel_141", StringComparison.OrdinalIgnoreCase) ||
                           m.Contains("Kernel_193", StringComparison.OrdinalIgnoreCase);
            if (!isGpuWer)
                return null;
        }

        var category = ClassifyEvent(provider, id, message);
        var ts = ev.TimeCreated?.ToUniversalTime() ?? DateTime.UtcNow;

        return new SystemEventRecord(
            Id: $"{ev.LogName}_{ev.RecordId}_{Guid.NewGuid():N}",
            TimestampUtc: ts,
            Source: ev.LogName ?? "Windows",
            ProviderName: provider,
            EventId: id,
            Level: level,
            Category: category,
            Message: TruncateMessage(message, 600));
    }

    public static string ClassifyEvent(string provider, int eventId, string message)
    {
        if (provider.Contains("nvlddmkm", StringComparison.OrdinalIgnoreCase) ||
            (provider.Equals("Display", StringComparison.OrdinalIgnoreCase) && eventId == 4101) ||
            provider.Contains("DxgKrnl", StringComparison.OrdinalIgnoreCase) ||
            provider.Contains("Desktop Window Manager", StringComparison.OrdinalIgnoreCase) ||
            (provider.Equals("Windows Error Reporting", StringComparison.OrdinalIgnoreCase) &&
             (message.Contains("LiveKernelEvent", StringComparison.OrdinalIgnoreCase) ||
              message.Contains("141", StringComparison.OrdinalIgnoreCase) ||
              message.Contains("117", StringComparison.OrdinalIgnoreCase))))
        {
            return "GPU / Driver";
        }

        if (provider.Contains("WHEA", StringComparison.OrdinalIgnoreCase))
            return "Hardware / PCIe";

        if (provider.Contains("Kernel-Power", StringComparison.OrdinalIgnoreCase))
            return "Energia / Fonte";

        if (provider.Equals("disk", StringComparison.OrdinalIgnoreCase) ||
            provider.Equals("stornvme", StringComparison.OrdinalIgnoreCase) ||
            provider.Equals("storahci", StringComparison.OrdinalIgnoreCase) ||
            provider.Equals("ntfs", StringComparison.OrdinalIgnoreCase) ||
            provider.Equals("volmgr", StringComparison.OrdinalIgnoreCase))
        {
            return "Armazenamento";
        }

        if (provider.Equals("Application Hang", StringComparison.OrdinalIgnoreCase) ||
            provider.Equals("Application Error", StringComparison.OrdinalIgnoreCase))
        {
            return "Crash / Travamento";
        }

        return "Sistema";
    }

    private static string TruncateMessage(string msg, int maxLen)
    {
        var singleLine = string.Join(" ", msg.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return singleLine.Length <= maxLen ? singleLine : singleLine[..maxLen] + "...";
    }

    public void Stop()
    {
        foreach (var w in _watchers)
        {
            try
            {
                w.Enabled = false;
                w.EventRecordWritten -= OnEventRecordWritten;
                w.Dispose();
            }
            catch { }
        }
        _watchers.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
