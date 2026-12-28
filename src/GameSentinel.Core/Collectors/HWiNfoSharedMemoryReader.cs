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
    private const long MaxPayloadBytes = 64L * 1024 * 1024;

    public const uint SensorTypeTemp = 1;
    public const uint SensorTypeVolt = 2;
    public const uint SensorTypePower = 5;

    public bool IsConnected { get; private set; }

    public PowerRailTelemetry? Read() => ReadAll().Rails;

    public (double? HotSpotC, double? MemoryJunctionC) ReadGpuExtraTemps()
    {
        var all = ReadAll();
        return (all.GpuHotSpotC, all.GpuMemoryJunctionC);
    }

    public (PowerRailTelemetry? Rails, double? GpuHotSpotC, double? GpuMemoryJunctionC) ReadAll()
    {
        var buffer = ReadRawBuffer();
        if (buffer == null)
        {
            IsConnected = false;
            return (null, null, null);
        }

        var rails = Parse(buffer);
        var (hotSpot, memJunction) = ParseGpuExtraTemps(buffer);
        IsConnected = rails != null;
        return (rails, hotSpot, memJunction);
    }

    private static byte[]? ReadRawBuffer()
    {
        try
        {
            using var mmf = MemoryMappedFile.OpenExisting(MapName, MemoryMappedFileRights.Read);
            using var accessor = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);

            var capacity = accessor.Capacity;
            if (capacity < HeaderSize)
                return null;

            // Read only the 44-byte header first; HWiNFO64 8.x allocates >20 MB virtual capacity
            // even when active sensor payload is only ~140 KB.
            var header = new byte[HeaderSize];
            accessor.ReadArray(0, header, 0, HeaderSize);

            var signature = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
            if (signature != ExpectedSignature)
                return null;

            var offsetReading = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(32, 4));
            var sizeReading = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(36, 4));
            var numReading = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(40, 4));

            if (sizeReading < 292 || numReading == 0)
                return null;

            var actualSize = (long)offsetReading + (long)sizeReading * numReading;
            if (actualSize < HeaderSize || actualSize > capacity || actualSize > MaxPayloadBytes)
                return null;

            var buffer = new byte[(int)actualSize];
            accessor.ReadArray(0, buffer, 0, buffer.Length);
            return buffer;
        }
        catch (Exception ex) when (ex is FileNotFoundException or UnauthorizedAccessException or IOException)
        {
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

        if (sizeReading < 292 || numReading == 0)
            return null;

        double? v12Exact = null, v12Fallback = null, v5 = null, v33 = null;
        double? vrmTemp = null, cpuTemp = null, cpuPower = null;
        var ssdTemps = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        int driveIndex = 0;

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
            // 12:  char[128] szLabelOrig (invariant English)
            // 140: char[128] szLabelUser (localized UI label, e.g. PT-BR)
            // 268: char[16]  szUnit
            // 284: double    Value
            var readingType = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(0, 4));
            var labelOrig = ReadNullTerminatedText(entry.Slice(12, 128));
            var labelUser = ReadNullTerminatedText(entry.Slice(140, 128));
            var label = string.IsNullOrWhiteSpace(labelOrig) ? labelUser : labelOrig;
            var value = BitConverter.ToDouble(entry.Slice(284, 8));

            if (double.IsNaN(value) || double.IsInfinity(value))
                continue;

            if (readingType == SensorTypeVolt)
            {
                if (v12Exact == null && label.Equals("+12V", StringComparison.OrdinalIgnoreCase) && value is > 8 and < 16)
                    v12Exact = Math.Round(value, 3);
                else if (v12Fallback == null && Is12VRailLabel(label) && value is > 8 and < 16)
                    v12Fallback = Math.Round(value, 3);
                else if (v5 == null && (label.Equals("+5V", StringComparison.OrdinalIgnoreCase) || label.Contains("+5V", StringComparison.OrdinalIgnoreCase)) && value is > 3 and < 7)
                    v5 = Math.Round(value, 3);
                else if (v33 == null && (label.Equals("+3.3V", StringComparison.OrdinalIgnoreCase) || label.Contains("+3.3V", StringComparison.OrdinalIgnoreCase) || label.Contains("3.3V", StringComparison.OrdinalIgnoreCase)) && value is > 2 and < 4.5)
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
                         (label.Contains("VRM MOS", StringComparison.OrdinalIgnoreCase) ||
                          label.Contains("VRM", StringComparison.OrdinalIgnoreCase) ||
                          label.Contains("MOS", StringComparison.OrdinalIgnoreCase)))
                {
                    vrmTemp = Math.Round(value, 1);
                }
                else if (label.Contains("Drive Temperature", StringComparison.OrdinalIgnoreCase) ||
                         label.Contains("SSD", StringComparison.OrdinalIgnoreCase))
                {
                    if (value is > 0 and < 120)
                    {
                        driveIndex++;
                        var key = ssdTemps.ContainsKey(label) || label.Equals("Drive Temperature", StringComparison.OrdinalIgnoreCase)
                            ? $"Drive #{driveIndex}"
                            : label;
                        ssdTemps[key] = Math.Round(value, 1);
                    }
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
            V12RailV: v12Exact ?? v12Fallback,
            V5RailV: v5,
            V33RailV: v33,
            VrmTempC: vrmTemp,
            CpuPackageTempC: cpuTemp,
            CpuPackagePowerW: cpuPower,
            SsdTempsC: ssdTemps);
    }

    public static (double? HotSpotC, double? MemoryJunctionC) ParseGpuExtraTemps(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < HeaderSize) return (null, null);
        if (BinaryPrimitives.ReadUInt32LittleEndian(buffer[..4]) != ExpectedSignature) return (null, null);

        var offsetReading = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(32, 4));
        var sizeReading = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(36, 4));
        var numReading = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(40, 4));
        if (sizeReading < 292) return (null, null);

        double? hotSpot = null, memJunction = null;
        for (uint i = 0; i < numReading; i++)
        {
            var pos = (long)offsetReading + (long)i * sizeReading;
            if (pos < 0 || pos + sizeReading > buffer.Length) break;
            var entry = buffer.Slice((int)pos, (int)sizeReading);
            if (BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(0, 4)) != SensorTypeTemp) continue;

            var labelOrig = ReadNullTerminatedText(entry.Slice(12, 128));
            var labelUser = ReadNullTerminatedText(entry.Slice(140, 128));
            var label = string.IsNullOrWhiteSpace(labelOrig) ? labelUser : labelOrig;
            var val = BitConverter.ToDouble(entry.Slice(284, 8));
            // Filter out NaN and Blackwell 255°C invalid sentinel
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
        !label.Contains("Standby", StringComparison.OrdinalIgnoreCase) &&
        !label.Contains("Power", StringComparison.OrdinalIgnoreCase);

    private static string ReadNullTerminatedText(ReadOnlySpan<byte> span)
    {
        var nullIdx = span.IndexOf((byte)0);
        if (nullIdx >= 0) span = span[..nullIdx];
        return Encoding.UTF8.GetString(span).Trim();
    }
}
