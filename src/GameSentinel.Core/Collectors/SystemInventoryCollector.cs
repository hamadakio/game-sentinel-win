using System.Diagnostics;
using System.Management;
using System.Security.Principal;
using GameSentinel.Core.Models;

namespace GameSentinel.Core.Collectors;

public sealed class SystemInventoryCollector
{
    public static bool IsRunningAsAdmin()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public SystemInventorySnapshot Collect(NvmlCollector? nvml = null, HWiNfoSharedMemoryReader? hwInfo = null)
    {
        var isAdmin = IsRunningAsAdmin();
        var (cpuName, cores, logical) = GetCpuInfo();
        var (ramTotalGB, osVersion) = GetOsAndRamInfo();
        var (gpuName, gpuDriver, gpuVramMB) = GetGpuWmiFallback();

        var pcieMaxGen = 0;
        var pcieMaxWidth = 0;
        var pcieCurGen = 0;
        var pcieCurWidth = 0;

        if (nvml is { IsAvailable: true })
        {
            var sample = nvml.Sample();
            gpuName = sample.Name;
            gpuDriver = nvml.GetDriverVersion() ?? gpuDriver;
            gpuVramMB = sample.VramTotalMB ?? gpuVramMB;
            pcieMaxGen = sample.PcieGenMax ?? 0;
            pcieMaxWidth = sample.PcieWidthMax ?? 0;
            pcieCurGen = sample.PcieGenCurrent ?? 0;
            pcieCurWidth = sample.PcieWidthCurrent ?? 0;
        }

        var storage = new StorageHealthCollector();
        var (drives, smartNote) = storage.GetDriveInventory(isAdmin);
        var monitors = DisplayTopologyMonitor.GetActiveMonitors();
        var powerPlan = GetActivePowerPlan();
        var (dumpCount, dumpFiles) = StorageHealthCollector.ScanLiveKernelReports();
        var hwConnected = hwInfo?.Read() != null;

        return new SystemInventorySnapshot(
            CapturedUtc: DateTime.UtcNow,
            CpuName: cpuName,
            CpuCores: cores,
            CpuLogicalProcessors: logical,
            RamTotalGB: Math.Round(ramTotalGB, 1),
            GpuName: gpuName,
            GpuDriverVersion: gpuDriver,
            GpuVramTotalMB: Math.Round(gpuVramMB, 1),
            GpuPcieMaxGen: pcieMaxGen,
            GpuPcieMaxWidth: pcieMaxWidth,
            GpuPcieCurrentGen: pcieCurGen,
            GpuPcieCurrentWidth: pcieCurWidth,
            Drives: drives,
            Monitors: monitors,
            PowerPlanName: powerPlan,
            OsVersion: osVersion,
            IsAdmin: isAdmin,
            HwInfoConnected: hwConnected,
            LiveKernelDumpCount: dumpCount,
            LiveKernelDumpFiles: dumpFiles,
            SmartAccessNote: smartNote);
    }

    private static (string Name, int Cores, int Logical) GetCpuInfo()
    {
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Name, NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor");
            foreach (ManagementObject o in s.Get())
            {
                return (
                    (o["Name"]?.ToString() ?? "CPU").Trim(),
                    Convert.ToInt32(o["NumberOfCores"] ?? 0),
                    Convert.ToInt32(o["NumberOfLogicalProcessors"] ?? 0));
            }
        }
        catch { }
        return ("CPU", Environment.ProcessorCount, Environment.ProcessorCount);
    }

    private static (double RamGB, string OsVersion) GetOsAndRamInfo()
    {
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Caption, Version, BuildNumber, TotalVisibleMemorySize FROM Win32_OperatingSystem");
            foreach (ManagementObject o in s.Get())
            {
                var kb = Convert.ToDouble(o["TotalVisibleMemorySize"] ?? 0);
                var os = $"{o["Caption"]} (Build {o["BuildNumber"]})";
                return (kb / (1024.0 * 1024.0), os.Trim());
            }
        }
        catch { }
        return (0, Environment.OSVersion.ToString());
    }

    private static (string Name, string Driver, double VramMB) GetGpuWmiFallback()
    {
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Name, DriverVersion, AdapterRAM FROM Win32_VideoController");
            string bestName = "GPU", bestDriver = "N/A";
            double bestRam = 0;

            foreach (ManagementObject o in s.Get())
            {
                var name = o["Name"]?.ToString() ?? "";
                if (name.Contains("Virtual", StringComparison.OrdinalIgnoreCase) && bestName != "GPU")
                    continue;
                bestName = name;
                bestDriver = o["DriverVersion"]?.ToString() ?? "N/A";
                if (o["AdapterRAM"] != null)
                    bestRam = Convert.ToDouble(o["AdapterRAM"]) / (1024.0 * 1024.0);
                if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || name.Contains("RTX", StringComparison.OrdinalIgnoreCase))
                    break;
            }
            return (bestName, bestDriver, bestRam);
        }
        catch { }
        return ("GPU", "N/A", 0);
    }

    private static string GetActivePowerPlan()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "powercfg",
                Arguments = "/getactivescheme",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (p == null) return "Desconhecido";
            var output = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(2000);
            var idx = output.IndexOf('(');
            var end = output.LastIndexOf(')');
            if (idx >= 0 && end > idx)
                return output.Substring(idx + 1, end - idx - 1).Trim();
            return string.IsNullOrWhiteSpace(output) ? "Desconhecido" : output;
        }
        catch
        {
            return "Desconhecido";
        }
    }
}
