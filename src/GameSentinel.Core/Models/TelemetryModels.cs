namespace GameSentinel.Core.Models;

public enum IncidentType
{
    MonitorDisconnect,
    GpuDriverReset,
    GameFreezeOrStutter,
    ThermalThrottling,
    PowerAnomaly,
    StorageBottleneck,
    VramOrRamSaturation,
    PcieOrHardwareError,
    ManualMarker
}

public enum IncidentSeverity
{
    Info,
    Warning,
    Critical
}

public record DriveInventoryInfo(
    string DriveLetter,
    string VolumeLabel,
    string MediaType,
    string BusType,
    double SizeGB,
    double FreeGB,
    double FreePct,
    string HealthStatus,
    double? SmartTempC = null,
    int? SmartWearPct = null,
    long? SmartErrors = null);

public record DisplayMonitorInfo(
    string DeviceName,
    string FriendlyName,
    int Width,
    int Height,
    double RefreshRateHz,
    bool IsPrimary,
    bool IsActive,
    string OutputTechnology);

public record SystemInventorySnapshot(
    DateTime CapturedUtc,
    string CpuName,
    int CpuCores,
    int CpuLogicalProcessors,
    double RamTotalGB,
    string GpuName,
    string GpuDriverVersion,
    double GpuVramTotalMB,
    int GpuPcieMaxGen,
    int GpuPcieMaxWidth,
    int GpuPcieCurrentGen,
    int GpuPcieCurrentWidth,
    List<DriveInventoryInfo> Drives,
    List<DisplayMonitorInfo> Monitors,
    string PowerPlanName,
    string OsVersion,
    bool IsAdmin,
    bool HwInfoConnected,
    int LiveKernelDumpCount,
    List<string> LiveKernelDumpFiles,
    string? SmartAccessNote = null);

public record GpuTelemetry(
    bool IsAvailable,
    string Name,
    double? TemperatureC,
    double? HotSpotTempC,
    double? MemoryJunctionTempC,
    double? PowerDrawW,
    double? PowerLimitW,
    int? GraphicsClockMHz,
    int? MemoryClockMHz,
    double? VramUsedMB,
    double? VramTotalMB,
    double? GpuUtilPct,
    double? MemoryUtilPct,
    double? DecoderUtilPct,
    double? EncoderUtilPct,
    int? PcieGenCurrent,
    int? PcieGenMax,
    int? PcieWidthCurrent,
    int? PcieWidthMax,
    double? PcieTxKBps,
    double? PcieRxKBps,
    double? FanSpeedPct,
    ulong ClocksEventReasonsBitmask,
    List<string> ActiveThrottleReasons,
    double? SharedVramUsedMB = null,
    double? Engine3DUtilPct = null,
    double? EngineVideoDecodeUtilPct = null,
    double? EngineCopyUtilPct = null);

public record DiskTelemetry(
    string DiskInstance,
    string DriveLetters,
    double ActiveTimePct,
    double QueueLength,
    double ReadMBps,
    double WriteMBps,
    double AvgReadLatencyMs,
    double AvgWriteLatencyMs,
    double FreeSpaceGB,
    double FreeSpacePct);

public record PowerRailTelemetry(
    string Source,
    double? V12RailV,
    double? V5RailV,
    double? V33RailV,
    double? VrmTempC,
    double? CpuPackageTempC,
    double? CpuPackagePowerW,
    Dictionary<string, double> SsdTempsC);

public record ForegroundProcessInfo(
    int Pid,
    string ProcessName,
    string WindowTitle,
    bool IsHung,
    double ResponseTimeMs,
    double CpuPct,
    double WorkingSetMB,
    double IoReadWriteMBps);

public record ProcessSnapshot(
    int Pid,
    string ProcessName,
    double CpuPct,
    double WorkingSetMB,
    double IoMBps);

public record TelemetrySample(
    DateTime TimestampUtc,
    double ElapsedSeconds,
    double CpuTotalPct,
    double CpuPerformancePct,
    double RamUsedMB,
    double RamAvailableMB,
    double RamUsedPct,
    double CommitChargePct,
    double PagefileUsagePct,
    double PagesPerSec,
    double PageFaultsPerSec,
    GpuTelemetry Gpu,
    List<DiskTelemetry> Disks,
    PowerRailTelemetry? PowerRails,
    int ActiveMonitorCount,
    List<string> ActiveMonitorNames,
    ForegroundProcessInfo? ForegroundProcess);

public record SystemEventRecord(
    string Id,
    DateTime TimestampUtc,
    string Source,
    string ProviderName,
    int EventId,
    string Level,
    string Category,
    string Message,
    string? MetadataJson = null);

public record IncidentRecord(
    string Id,
    DateTime TimestampUtc,
    DateTime EndTimestampUtc,
    IncidentType Type,
    IncidentSeverity Severity,
    string Title,
    string Summary,
    string TriggerDetails,
    List<ProcessSnapshot> TopProcesses,
    string PreWindowSummary,
    string DuringSummary,
    string PostWindowSummary,
    int EventCount = 1);

public record MonitoringSessionSummary(
    string SessionId,
    DateTime StartedUtc,
    DateTime EndedUtc,
    string Mode,
    SystemInventorySnapshot Inventory,
    List<TelemetrySample> Samples,
    List<SystemEventRecord> Events,
    List<IncidentRecord> Incidents);

public record DisplayTopologyChangeEvent(
    DateTime TimestampUtc,
    int PreviousCount,
    int CurrentCount,
    List<string> DisconnectedMonitors,
    List<string> ReconnectedMonitors,
    List<DisplayMonitorInfo> CurrentMonitors,
    string Description);
