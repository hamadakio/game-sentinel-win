using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Text;
using GameSentinel.Core.Models;

namespace GameSentinel.Core.Collectors;

/// <summary>
/// Zero-driver read-only integration with HWiNFO64 Shared Memory ("Global\HWiNFO_SENS_SM2").
/// 100% anti-cheat safe. Degrades gracefully when HWiNFO64 is closed or Shared Memory is disabled.
/// </summary>
public sealed class HWiNfoSharedMemoryReader
{
    public const string MapName = @"Global\HWiNFO_SENS_SM2";
    public const uint ExpectedSignature = 0x53695748; // "HWiS" little-endian
    private const int HeaderSize = 44;

    public const uint SensorTypeTemp = 1;
    public const uint SensorTypeVolt = 2;
    public const uint SensorTypePower = 5;

    public bool IsConnected { get; private set; }

    public PowerRailTelemetry? Read()
    {
        try
        {
            using var mmf = MemoryMappedFile.OpenExisting(MapName, MemoryMappedFileRights.Read);
            using var accessor = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);

            var capacity = accessor.Capacity;
            if (capacity < HeaderSize || capacity > 16 * 1024 * 1024)
            {
                IsConnected = false;
                return null;
            }

            var buffer = new byte[capacity];
            accessor.ReadArray(0, buffer, 0, (int)capacity);

            var parsed = Parse(buffer);
            IsConnected = parsed != null;
            return parsed;
        }
        catch (Exception ex) when (ex is FileNotFoundException or UnauthorizedAccessException or IOException)
        {
            IsConnected = false;
            return null;
        }
    }

    public static PowerRailTelemetry? Parse(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < HeaderSize)
            return null;

        var signature = BinaryPrimitives.ReadUInt32LittleEndian(buffer[..4]);
        if (signature != ExpectedSignature)
            return null;

        // HWiNFO_SENSORS_SHARED_MEM2 header layout (packed):
        // 0:  uint32 dwSignature
        // 4:  uint32 dwVersion
        // 8:  uint32 dwRevision
        // 12: int64  poll_time
        // 20: uint32 dwOffsetOfSensorSection
        // 24: uint32 dwSizeOfSensorElement
        // 28: uint32 dwNumSensorElements
        // 32: uint32 dwOffsetOfReadingSection
        // 36: uint32 dwSizeOfReadingElement
        // 40: uint32 dwNumReadingElements
        var offsetReading = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(32, 4));
        var sizeReading = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(36, 4));
        var numReading = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(40, 4));

        if (sizeReading < 280 || numReading == 0)
            return null;

        double? v12 = null, v5 = null, v33 = null, vrmTemp = null, cpuTemp = null, cpuPower = null;
        var ssdTemps = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        for (uint i = 0; i < numReading; i++)
        {
            var entryOffsetLong = (long)offsetReading + (long)i * sizeReading;
            if (entryOffsetLong < 0 || entryOffsetLong + sizeReading > buffer.Length)
                break;

            var entry = buffer.Slice((int)entryOffsetLong, (int)sizeReading);

            // HWiNFO_SENSORS_READING_ELEMENT layout (packed):
            // 0:   uint32 tReading (1=Temp, 2=Volt, 3=Fan, 4=Current, 5=Power...)
            // 4:   uint32 dwSensorIndex
            // 8:   uint32 dwReadingID
            // 12:  char[128] szLabelOrig
            // 140: char[128] szLabelUser
            // 268: char[16]  szUnit
            // 284: double    Value
            var readingType = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(0, 4));
            var labelOrig = ReadNullTerminatedAscii(entry.Slice(12, 128));
            var labelUser = ReadNullTerminatedAscii(entry.Slice(140, 128));
            var label = string.IsNullOrWhiteSpace(labelUser) ? labelOrig : labelUser;
            var value = BitConverter.ToDouble(entry.Slice(284, 8));

            if (double.IsNaN(value) || double.IsInfinity(value))
                continue;

            if (readingType == SensorTypeVolt)
            {
                if (v12 == null && Is12VRailLabel(label) && value is > 8 and < 16)
                    v12 = Math.Round(value, 3);
                else if (v5 == null && label.Contains("+5V", StringComparison.OrdinalIgnoreCase) && value is > 3 and < 7)
                    v5 = Math.Round(value, 3);
                else if (v33 == null && (label.Contains("+3.3V", StringComparison.OrdinalIgnoreCase) || label.Contains("3.3V", StringComparison.OrdinalIgnoreCase)) && value is > 2 and < 4.5)
                    v33 = Math.Round(value, 3);
            }
            else if (readingType == SensorTypeTemp)
            {
                if (cpuTemp == null &&
                    (label.Contains("Tctl/Tdie", StringComparison.OrdinalIgnoreCase) ||
                     label.Contains("CPU Package", StringComparison.OrdinalIgnoreCase) ||
                     label.Contains("CPU (Tctl", StringComparison.OrdinalIgnoreCase)))
                {
                    cpuTemp = Math.Round(value, 1);
                }
                else if (vrmTemp == null &&
                         (label.Contains("VRM", StringComparison.OrdinalIgnoreCase) ||
                          label.Contains("MOS", StringComparison.OrdinalIgnoreCase)))
                {
                    vrmTemp = Math.Round(value, 1);
                }
                else if (label.Contains("Drive Temperature", StringComparison.OrdinalIgnoreCase) ||
                         label.Contains("SSD", StringComparison.OrdinalIgnoreCase))
                {
                    if (!ssdTemps.ContainsKey(label) && value is > 0 and < 120)
                        ssdTemps[label] = Math.Round(value, 1);
                }
            }
            else if (readingType == SensorTypePower)
            {
                if (cpuPower == null &&
                    (label.Contains("CPU Package Power", StringComparison.OrdinalIgnoreCase) ||
                     label.Contains("CPU PPT", StringComparison.OrdinalIgnoreCase)))
                {
                    cpuPower = Math.Round(value, 1);
                }
            }
        }

        return new PowerRailTelemetry(
            Source: "HWiNFO64 Shared Memory",
            V12RailV: v12,
            V5RailV: v5,
            V33RailV: v33,
            VrmTempC: vrmTemp,
            CpuPackageTempC: cpuTemp,
            CpuPackagePowerW: cpuPower,
            SsdTempsC: ssdTemps);
    }

    /// <summary>
    /// Reads extra GPU temps (Hot Spot & Memory Junction) when HWiNFO64 exposes them.
    /// </summary>
    public (double? HotSpotC, double? MemoryJunctionC) ReadGpuExtraTemps()
    {
        try
        {
            using var mmf = MemoryMappedFile.OpenExisting(MapName, MemoryMappedFileRights.Read);
            using var accessor = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            var capacity = accessor.Capacity;
            if (capacity < HeaderSize || capacity > 16 * 1024 * 1024)
                return (null, null);

            var buffer = new byte[capacity];
            accessor.ReadArray(0, buffer, 0, (int)capacity);
            return ParseGpuExtraTemps(buffer);
        }
        catch
        {
            return (null, null);
        }
    }

    public static (double? HotSpotC, double? MemoryJunctionC) ParseGpuExtraTemps(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < HeaderSize) return (null, null);
        if (BinaryPrimitives.ReadUInt32LittleEndian(buffer[..4]) != ExpectedSignature) return (null, null);

        var offsetReading = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(32, 4));
        var sizeReading = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(36, 4));
        var numReading = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(40, 4));
        if (sizeReading < 280) return (null, null);

        double? hotSpot = null, memJunction = null;
        for (uint i = 0; i < numReading; i++)
        {
            var pos = (long)offsetReading + (long)i * sizeReading;
            if (pos < 0 || pos + sizeReading > buffer.Length) break;
            var entry = buffer.Slice((int)pos, (int)sizeReading);
            if (BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(0, 4)) != SensorTypeTemp) continue;

            var label = ReadNullTerminatedAscii(entry.Slice(12, 128));
            var val = BitConverter.ToDouble(entry.Slice(284, 8));
            if (double.IsNaN(val) || val <= 0 || val > 130) continue;

            if (hotSpot == null && label.Contains("GPU Hot Spot", StringComparison.OrdinalIgnoreCase))
                hotSpot = Math.Round(val, 1);
            else if (memJunction == null && label.Contains("GPU Memory Junction", StringComparison.OrdinalIgnoreCase))
                memJunction = Math.Round(val, 1);
        }

        return (hotSpot, memJunction);
    }

    private static bool Is12VRailLabel(string label) =>
        label.Contains("+12V", StringComparison.OrdinalIgnoreCase) &&
        !label.Contains("Standby", StringComparison.OrdinalIgnoreCase);

    private static string ReadNullTerminatedAscii(ReadOnlySpan<byte> span)
    {
        var nullIdx = span.IndexOf((byte)0);
        if (nullIdx >= 0) span = span[..nullIdx];
        return Encoding.UTF8.GetString(span).Trim();
    }
}
