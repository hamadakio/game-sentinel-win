using System.Management;
using GameSentinel.Core.Models;

namespace GameSentinel.Core.Collectors;

public sealed class StorageHealthCollector
{
    public Dictionary<string, (double FreeGB, double FreePct)> GetDriveFreeSpaceMap()
    {
        var map = new Dictionary<string, (double, double)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (!d.IsReady || d.DriveType != DriveType.Fixed) continue;
                var letter = d.Name.TrimEnd('\\').ToUpperInvariant();
                var total = Math.Max(1.0, d.TotalSize);
                var freeGB = d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                var freePct = (d.AvailableFreeSpace / total) * 100.0;
                map[letter] = (Math.Round(freeGB, 1), Math.Round(freePct, 1));
            }
        }
        catch { }
        return map;
    }

    public (List<DriveInventoryInfo> Drives, string? SmartAccessNote) GetDriveInventory(bool isAdmin)
    {
        var drives = new List<DriveInventoryInfo>();
        string? smartNote = null;

        // Gather media type & health from MSFT_PhysicalDisk (usually available without Admin)
        var physicalInfo = new List<(string DeviceId, string Friendly, string MediaType, string BusType, string Health, double? Temp, int? Wear, long? Errors)>();
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage",
                "SELECT DeviceId, FriendlyName, MediaType, BusType, HealthStatus FROM MSFT_PhysicalDisk");
            var smartById = new Dictionary<string, (double? Temp, int? Wear, long? Errors)>(StringComparer.OrdinalIgnoreCase);

            if (isAdmin)
            {
                try
                {
                    using var relSearcher = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage",
                        "SELECT DeviceId, Temperature, Wear, ReadErrorsTotal, WriteErrorsTotal FROM MSFT_StorageReliabilityCounter");
                    foreach (ManagementObject rel in relSearcher.Get())
                    {
                        var id = rel["DeviceId"]?.ToString() ?? string.Empty;
                        double? temp = TryToDouble(rel["Temperature"]);
                        int? wear = TryToInt(rel["Wear"]);
                        long? errs = (TryToLong(rel["ReadErrorsTotal"]) ?? 0) + (TryToLong(rel["WriteErrorsTotal"]) ?? 0);
                        smartById[id] = (temp, wear, errs);
                    }
                }
                catch (Exception ex)
                {
                    smartNote = $"Leitura SMART parcial: {ex.Message}";
                }
            }
            else
            {
                smartNote = "Execute como Administrador para ler temperatura, desgaste e erros SMART dos SSDs/HDDs.";
            }

            foreach (ManagementObject obj in searcher.Get())
            {
                var id = obj["DeviceId"]?.ToString() ?? string.Empty;
                var friendly = obj["FriendlyName"]?.ToString() ?? "Disco";
                var mediaCode = TryToInt(obj["MediaType"]) ?? 0;
                var media = mediaCode switch { 3 => "HDD", 4 => "SSD", 5 => "SCM", _ => "Outro" };
                var busCode = TryToInt(obj["BusType"]) ?? 0;
                var bus = busCode switch { 3 => "ATA", 11 => "SATA", 17 => "NVMe", 7 => "USB", _ => $"Bus-{busCode}" };
                var healthCode = TryToInt(obj["HealthStatus"]) ?? -1;
                var health = healthCode switch { 0 => "Healthy", 1 => "Warning", 2 => "Unhealthy", _ => "Desconhecido" };

                smartById.TryGetValue(id, out var smart);
                physicalInfo.Add((id, friendly, media, bus, health, smart.Temp, smart.Wear, smart.Errors));
            }
        }
        catch (Exception ex)
        {
            smartNote ??= $"Consulta MSFT_PhysicalDisk indisponível: {ex.Message}";
        }

        // Map logical drive letters to physical disk numbers via MSFT_Partition (with WMI fallback)
        var letterToDiskNum = MapDriveLettersToDiskNumber();
        var letterToPhysical = MapDriveLettersToPhysical();

        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (!d.IsReady || d.DriveType != DriveType.Fixed) continue;
                var letter = d.Name.TrimEnd('\\').ToUpperInvariant();
                var sizeGB = d.TotalSize / (1024.0 * 1024.0 * 1024.0);
                var freeGB = d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                var freePct = sizeGB > 0 ? (freeGB / sizeGB) * 100.0 : 0;

                string media = "Fixo", bus = "N/A", health = "Healthy";
                double? temp = null;
                int? wear = null;
                long? errs = null;

                var match = default((string DeviceId, string Friendly, string MediaType, string BusType, string Health, double? Temp, int? Wear, long? Errors));
                if (letterToDiskNum.TryGetValue(letter, out var diskNum))
                {
                    match = physicalInfo.FirstOrDefault(p => string.Equals(p.DeviceId, diskNum, StringComparison.OrdinalIgnoreCase));
                }
                if (string.IsNullOrEmpty(match.Friendly) && letterToPhysical.TryGetValue(letter, out var modelHint))
                {
                    match = physicalInfo.FirstOrDefault(p =>
                        modelHint.Contains(p.Friendly, StringComparison.OrdinalIgnoreCase) ||
                        p.Friendly.Contains(modelHint, StringComparison.OrdinalIgnoreCase));
                }
                if (!string.IsNullOrEmpty(match.Friendly))
                {
                    media = match.MediaType ?? "Fixo";
                    bus = match.BusType ?? "N/A";
                    health = match.Health ?? "Healthy";
                    temp = match.Temp;
                    wear = match.Wear;
                    errs = match.Errors;
                }

                drives.Add(new DriveInventoryInfo(
                    DriveLetter: letter,
                    VolumeLabel: string.IsNullOrWhiteSpace(d.VolumeLabel) ? letter : d.VolumeLabel,
                    MediaType: media,
                    BusType: bus,
                    SizeGB: Math.Round(sizeGB, 1),
                    FreeGB: Math.Round(freeGB, 1),
                    FreePct: Math.Round(freePct, 1),
                    HealthStatus: health,
                    SmartTempC: temp,
                    SmartWearPct: wear,
                    SmartErrors: errs));
            }
        }
        catch { }

        return (drives.OrderBy(x => x.DriveLetter).ToList(), smartNote);
    }

    public static (int Count, List<string> Files) ScanLiveKernelReports()
    {
        var files = new List<string>();
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "LiveKernelReports");
            if (!Directory.Exists(dir)) return (0, files);

            var cutoff = DateTime.UtcNow.AddDays(-30);
            foreach (var f in Directory.EnumerateFiles(dir, "*.dmp", SearchOption.AllDirectories))
            {
                try
                {
                    var fi = new FileInfo(f);
                    if (fi.LastWriteTimeUtc >= cutoff)
                        files.Add($"{fi.Name} ({fi.LastWriteTime:dd/MM HH:mm}, {fi.Length / 1024.0 / 1024.0:F1} MB)");
                }
                catch { }
            }
        }
        catch
        {
            // Access denied without Admin — degrade gracefully
        }
        return (files.Count, files.Take(20).ToList());
    }

    private static Dictionary<string, string> MapDriveLettersToDiskNumber()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage",
                "SELECT DiskNumber, DriveLetter FROM MSFT_Partition");
            foreach (ManagementObject obj in searcher.Get())
            {
                var dl = obj["DriveLetter"]?.ToString();
                var dn = obj["DiskNumber"]?.ToString();
                if (!string.IsNullOrWhiteSpace(dl) && dl != "\0" && !string.IsNullOrWhiteSpace(dn))
                    map[$"{dl.Trim().ToUpperInvariant()}:"] = dn.Trim();
            }
        }
        catch { }
        return map;
    }

    private static Dictionary<string, string> MapDriveLettersToPhysical()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var diskSearcher = new ManagementObjectSearcher("SELECT DeviceID, Model FROM Win32_DiskDrive");
            foreach (ManagementObject disk in diskSearcher.Get())
            {
                var model = disk["Model"]?.ToString() ?? string.Empty;
                var devId = disk["DeviceID"]?.ToString() ?? string.Empty;
                if (string.IsNullOrEmpty(devId)) continue;

                var escapedId = devId.Replace(@"\", @"\\");
                using var partSearcher = new ManagementObjectSearcher(
                    $"ASSOCIATORS OF {{Win32_DiskDrive.DeviceID='{escapedId}'}} WHERE AssocClass=Win32_DiskDriveToDiskPartition");
                foreach (ManagementObject part in partSearcher.Get())
                {
                    var partId = part["DeviceID"]?.ToString() ?? string.Empty;
                    using var logSearcher = new ManagementObjectSearcher(
                        $"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{partId}'}} WHERE AssocClass=Win32_LogicalDiskToPartition");
                    foreach (ManagementObject logical in logSearcher.Get())
                    {
                        var letter = logical["DeviceID"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(letter))
                            map[letter.ToUpperInvariant()] = model;
                    }
                }
            }
        }
        catch { }
        return map;
    }

    private static double? TryToDouble(object? v) => v == null ? null : Convert.ToDouble(v);
    private static int? TryToInt(object? v) => v == null ? null : Convert.ToInt32(v);
    private static long? TryToLong(object? v) => v == null ? null : Convert.ToInt64(v);
}
