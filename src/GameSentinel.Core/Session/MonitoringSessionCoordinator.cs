using System.Collections.Concurrent;
using System.Diagnostics;
using GameSentinel.Core.Collectors;
using GameSentinel.Core.Models;
using GameSentinel.Core.Storage;

namespace GameSentinel.Core.Session;

public sealed class MonitoringSessionCoordinator : IDisposable
{
    private const int SampleIntervalMs = 500;
    private const int RingBufferCapacity = 180; // 90 seconds at 500ms

    private readonly string _sessionsDir;
    private readonly NvmlCollector _nvml;
    private readonly PdhCollector _pdh;
    private readonly DisplayTopologyMonitor _display;
    private readonly EventLogMonitor _eventLog;
    private readonly HWiNfoSharedMemoryReader _hwInfo;
    private readonly ForegroundGameMonitor _foreground;
    private readonly StorageHealthCollector _storage;
    private readonly SystemInventoryCollector _inventoryCollector;

    private readonly Queue<TelemetrySample> _ringBuffer = new(RingBufferCapacity);
    private readonly List<TelemetrySample> _pendingDbSamples = [];
    private readonly List<SystemEventRecord> _pendingDbEvents = [];
    private readonly List<TelemetrySample> _allSamples = [];
    private readonly List<SystemEventRecord> _allEvents = [];
    private readonly ConcurrentQueue<SystemEventRecord> _incomingEvents = new();
    private readonly object _stateLock = new();

    private TelemetryRepository? _repository;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private Stopwatch _stopwatch = new();
    private string _sessionId = string.Empty;
    private DateTime _startedUtc;
    private SystemInventorySnapshot? _inventory;
    private Dictionary<string, (double FreeGB, double FreePct)> _freeSpaceCache = [];
    private DateTime _lastFreeSpaceCheckUtc = DateTime.MinValue;
    private DateTime _lastDbFlushUtc = DateTime.MinValue;
    private bool _disposed;

    public bool IsRunning { get; private set; }
    public string SessionId => _sessionId;
    public string? CurrentDatabasePath => _repository?.DatabasePath;
    public SystemInventorySnapshot? Inventory => _inventory;
    public bool IsHwInfoConnected => _hwInfo.IsConnected;

    public event EventHandler<TelemetrySample>? SampleCollected;
    public event EventHandler<SystemEventRecord>? EventCaptured;
    public event EventHandler<DisplayTopologyChangeEvent>? DisplayTopologyChanged;

    public static string DefaultDataRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameSentinel");

    public MonitoringSessionCoordinator(string? sessionsDirectory = null)
    {
        _sessionsDir = sessionsDirectory ?? Path.Combine(DefaultDataRoot, "Sessions");
        _nvml = new NvmlCollector();
        _pdh = new PdhCollector();
        _display = new DisplayTopologyMonitor();
        _eventLog = new EventLogMonitor();
        _hwInfo = new HWiNfoSharedMemoryReader();
        _foreground = new ForegroundGameMonitor();
        _storage = new StorageHealthCollector();
        _inventoryCollector = new SystemInventoryCollector();

        _eventLog.EventCaptured += OnEventLogCaptured;
        _display.TopologyChanged += OnDisplayTopologyChanged;
    }

    public SystemInventorySnapshot CaptureCurrentInventory()
    {
        _inventory = _inventoryCollector.Collect(_nvml, _hwInfo);
        return _inventory;
    }

    public TelemetrySample CollectSinglePreviewSample()
    {
        _inventory ??= CaptureCurrentInventory();
        RefreshFreeSpaceIfNeeded(force: false);
        return BuildSample(elapsedSeconds: 0);
    }

    public void Start()
    {
        if (IsRunning) return;

        Directory.CreateDirectory(_sessionsDir);
        _sessionId = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}_{Guid.NewGuid().ToString("N")[..6]}";
        _startedUtc = DateTime.UtcNow;
        _inventory = _inventoryCollector.Collect(_nvml, _hwInfo);
        _freeSpaceCache = _storage.GetDriveFreeSpaceMap();
        _lastFreeSpaceCheckUtc = DateTime.UtcNow;
        _lastDbFlushUtc = DateTime.UtcNow;

        lock (_stateLock)
        {
            _ringBuffer.Clear();
            _pendingDbSamples.Clear();
            _pendingDbEvents.Clear();
            _allSamples.Clear();
            _allEvents.Clear();
        }
        while (_incomingEvents.TryDequeue(out _)) { }

        var dbPath = Path.Combine(_sessionsDir, $"session_{_sessionId}.db");
        _repository = new TelemetryRepository(dbPath);
        _repository.SaveSessionHeader(_sessionId, _startedUtc, _startedUtc, "Live", _inventory);

        _stopwatch = Stopwatch.StartNew();
        _cts = new CancellationTokenSource();
        IsRunning = true;

        _eventLog.Start();
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    public void AddManualMarker(string note = "Travamento ou apagão marcado pelo usuário (Ctrl+Shift+M)")
    {
        var ev = new SystemEventRecord(
            Id: $"MANUAL_{DateTime.UtcNow.Ticks}_{Guid.NewGuid():N}",
            TimestampUtc: DateTime.UtcNow,
            Source: "GameSentinel",
            ProviderName: "ManualMarker",
            EventId: 9001,
            Level: "Warning",
            Category: "Marcação Manual",
            Message: note);

        _incomingEvents.Enqueue(ev);
        EventCaptured?.Invoke(this, ev);
    }

    public List<TelemetrySample> GetRingBufferSnapshot()
    {
        lock (_stateLock)
            return [.. _ringBuffer];
    }

    public List<ProcessSnapshot> CaptureTopProcesses(int count = 8) =>
        _foreground.CaptureTopProcesses(count);

    public async Task<MonitoringSessionSummary> StopAsync(List<IncidentRecord>? detectedIncidents = null)
    {
        if (!IsRunning)
            throw new InvalidOperationException("Nenhuma sessão em execução.");

        IsRunning = false;
        _eventLog.Stop();

        if (_cts != null)
        {
            await _cts.CancelAsync();
            if (_loopTask != null)
            {
                try { await _loopTask; } catch (OperationCanceledException) { }
            }
            _cts.Dispose();
            _cts = null;
        }

        _stopwatch.Stop();
        var endedUtc = DateTime.UtcNow;

        DrainIncomingEvents();
        FlushToDatabase(force: true);

        List<TelemetrySample> samplesCopy;
        List<SystemEventRecord> eventsCopy;
        lock (_stateLock)
        {
            samplesCopy = [.. _allSamples];
            eventsCopy = [.. _allEvents];
        }

        var incidents = detectedIncidents ?? [];
        if (_repository != null)
        {
            _repository.SaveSessionHeader(_sessionId, _startedUtc, endedUtc, "Live", _inventory!);
            _repository.InsertIncidentsBatch(_sessionId, incidents);
            _repository.Dispose();
            _repository = null;
        }

        return new MonitoringSessionSummary(
            SessionId: _sessionId,
            StartedUtc: _startedUtc,
            EndedUtc: endedUtc,
            Mode: "Live",
            Inventory: _inventory!,
            Samples: samplesCopy,
            Events: eventsCopy,
            Incidents: incidents);
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(SampleIntervalMs));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                RefreshFreeSpaceIfNeeded(force: false);
                DrainIncomingEvents();

                var sample = BuildSample(_stopwatch.Elapsed.TotalSeconds);
                lock (_stateLock)
                {
                    if (_ringBuffer.Count >= RingBufferCapacity)
                        _ringBuffer.Dequeue();
                    _ringBuffer.Enqueue(sample);
                    _allSamples.Add(sample);
                    _pendingDbSamples.Add(sample);
                }

                SampleCollected?.Invoke(this, sample);

                if ((DateTime.UtcNow - _lastDbFlushUtc).TotalSeconds >= 2.0)
                    FlushToDatabase(force: false);
            }
            catch
            {
                // Keep monitoring loop alive through transient collector hiccups
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(ct))
                    break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private TelemetrySample BuildSample(double elapsedSeconds)
    {
        var pdhSnap = _pdh.Collect(_freeSpaceCache);
        var gpu = _nvml.Sample();
        var powerRails = _hwInfo.Read();
        if (powerRails != null)
        {
            var (hotSpot, memJunction) = _hwInfo.ReadGpuExtraTemps();
            if (hotSpot != null || memJunction != null)
                gpu = gpu with { HotSpotTempC = hotSpot, MemoryJunctionTempC = memJunction };
        }

        if (pdhSnap.IsValid)
        {
            gpu = gpu with
            {
                SharedVramUsedMB = pdhSnap.GpuSharedVramMB,
                Engine3DUtilPct = pdhSnap.GpuEngine3DUtilPct,
                EngineVideoDecodeUtilPct = pdhSnap.GpuEngineVideoDecodeUtilPct,
                EngineCopyUtilPct = pdhSnap.GpuEngineCopyUtilPct
            };
        }

        var monitors = _display.PollAndDetectChanges();
        var fg = _foreground.SampleForeground();

        var totalRamMB = (_inventory?.RamTotalGB ?? 0) * 1024.0;
        var ramAvailMB = pdhSnap.IsValid ? pdhSnap.RamAvailableMB : 0;
        var ramUsedMB = totalRamMB > 0 && pdhSnap.IsValid ? Math.Max(0, totalRamMB - ramAvailMB) : 0;
        var ramUsedPct = totalRamMB > 0 && pdhSnap.IsValid ? Math.Clamp((ramUsedMB / totalRamMB) * 100.0, 0, 100) : 0;

        return new TelemetrySample(
            TimestampUtc: DateTime.UtcNow,
            ElapsedSeconds: Math.Round(elapsedSeconds, 2),
            CpuTotalPct: pdhSnap.IsValid ? pdhSnap.CpuTotalPct : 0,
            CpuPerformancePct: pdhSnap.IsValid ? pdhSnap.CpuPerformancePct : 0,
            RamUsedMB: Math.Round(ramUsedMB, 1),
            RamAvailableMB: Math.Round(ramAvailMB, 1),
            RamUsedPct: Math.Round(ramUsedPct, 1),
            CommitChargePct: pdhSnap.IsValid ? pdhSnap.CommitChargePct : 0,
            PagefileUsagePct: pdhSnap.IsValid ? pdhSnap.PagefileUsagePct : 0,
            PagesPerSec: pdhSnap.IsValid ? pdhSnap.PagesPerSec : 0,
            PageFaultsPerSec: pdhSnap.IsValid ? pdhSnap.PageFaultsPerSec : 0,
            Gpu: gpu,
            Disks: pdhSnap.IsValid ? pdhSnap.Disks : [],
            PowerRails: powerRails,
            ActiveMonitorCount: monitors.Count,
            ActiveMonitorNames: monitors.Select(m => m.FriendlyName).ToList(),
            ForegroundProcess: fg);
    }

    private void RefreshFreeSpaceIfNeeded(bool force)
    {
        if (force || (DateTime.UtcNow - _lastFreeSpaceCheckUtc).TotalSeconds >= 10)
        {
            _freeSpaceCache = _storage.GetDriveFreeSpaceMap();
            _lastFreeSpaceCheckUtc = DateTime.UtcNow;
        }
    }

    private void OnEventLogCaptured(object? sender, SystemEventRecord ev)
    {
        _incomingEvents.Enqueue(ev);
        EventCaptured?.Invoke(this, ev);
    }

    private void OnDisplayTopologyChanged(object? sender, DisplayTopologyChangeEvent change)
    {
        var ev = new SystemEventRecord(
            Id: $"DISP_{DateTime.UtcNow.Ticks}_{Guid.NewGuid():N}",
            TimestampUtc: change.TimestampUtc,
            Source: "DisplayTopology",
            ProviderName: "GameSentinel.Display",
            EventId: change.CurrentCount < change.PreviousCount ? 4201 : 4202,
            Level: change.CurrentCount < change.PreviousCount ? "Critical" : "Information",
            Category: "Monitores / Topologia",
            Message: change.Description);

        _incomingEvents.Enqueue(ev);
        EventCaptured?.Invoke(this, ev);
        DisplayTopologyChanged?.Invoke(this, change);
    }

    private void DrainIncomingEvents()
    {
        while (_incomingEvents.TryDequeue(out var ev))
        {
            lock (_stateLock)
            {
                _allEvents.Add(ev);
                _pendingDbEvents.Add(ev);
            }
        }
    }

    private void FlushToDatabase(bool force)
    {
        if (_repository == null) return;
        List<TelemetrySample> samples;
        List<SystemEventRecord> events;

        lock (_stateLock)
        {
            if (!force && _pendingDbSamples.Count == 0 && _pendingDbEvents.Count == 0)
                return;
            samples = [.. _pendingDbSamples];
            events = [.. _pendingDbEvents];
            _pendingDbSamples.Clear();
            _pendingDbEvents.Clear();
        }

        _repository.InsertSamplesBatch(_sessionId, samples);
        _repository.InsertEventsBatch(_sessionId, events);
        _lastDbFlushUtc = DateTime.UtcNow;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts?.Cancel();
        _eventLog.EventCaptured -= OnEventLogCaptured;
        _display.TopologyChanged -= OnDisplayTopologyChanged;
        _eventLog.Dispose();
        _display.Dispose();
        _pdh.Dispose();
        _nvml.Dispose();
        _repository?.Dispose();
    }
}
