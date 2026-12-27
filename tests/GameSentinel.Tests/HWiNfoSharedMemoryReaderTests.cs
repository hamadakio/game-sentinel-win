using System.Buffers.Binary;
using System.Text;
using GameSentinel.Core.Collectors;
using Xunit;

namespace GameSentinel.Tests;

public class HWiNfoSharedMemoryReaderTests
{
    private const int HeaderSize = 44;
    private const int ReadingSize = 316;

    private static byte[] BuildSyntheticBuffer(params (uint Type, string Label, string Unit, double Value)[] readings)
    {
        var totalSize = HeaderSize + readings.Length * ReadingSize;
        var buf = new byte[totalSize];

        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), HWiNfoSharedMemoryReader.ExpectedSignature);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 1); // version
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32, 4), HeaderSize); // offsetReading
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(36, 4), ReadingSize); // sizeReading
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(40, 4), (uint)readings.Length);

        for (int i = 0; i < readings.Length; i++)
        {
            var r = readings[i];
            var off = HeaderSize + i * ReadingSize;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off, 4), r.Type);
            Encoding.UTF8.GetBytes(r.Label).CopyTo(buf, off + 12);
            Encoding.UTF8.GetBytes(r.Unit).CopyTo(buf, off + 268);
            BitConverter.GetBytes(r.Value).CopyTo(buf, off + 284);
        }

        return buf;
    }

    [Fact]
    public void Parse_ValidBuffer_ExtractsVoltagesAndTemperatures()
    {
        var buf = BuildSyntheticBuffer(
            (HWiNfoSharedMemoryReader.SensorTypeVolt, "+12V", "V", 11.904),
            (HWiNfoSharedMemoryReader.SensorTypeVolt, "+5V", "V", 5.012),
            (HWiNfoSharedMemoryReader.SensorTypeVolt, "+3.3V", "V", 3.312),
            (HWiNfoSharedMemoryReader.SensorTypeTemp, "CPU (Tctl/Tdie)", "C", 74.5),
            (HWiNfoSharedMemoryReader.SensorTypeTemp, "VRM MOS", "C", 61.0),
            (HWiNfoSharedMemoryReader.SensorTypeTemp, "GPU Hot Spot Temperature", "C", 82.3),
            (HWiNfoSharedMemoryReader.SensorTypePower, "CPU Package Power", "W", 65.4));

        var parsed = HWiNfoSharedMemoryReader.Parse(buf);
        Assert.NotNull(parsed);
        Assert.Equal(11.904, parsed!.V12RailV);
        Assert.Equal(5.012, parsed.V5RailV);
        Assert.Equal(3.312, parsed.V33RailV);
        Assert.Equal(74.5, parsed.CpuPackageTempC);
        Assert.Equal(61.0, parsed.VrmTempC);
        Assert.Equal(65.4, parsed.CpuPackagePowerW);

        var (hotSpot, _) = HWiNfoSharedMemoryReader.ParseGpuExtraTemps(buf);
        Assert.Equal(82.3, hotSpot);
    }

    [Fact]
    public void Parse_InvalidSignature_ReturnsNull()
    {
        var buf = new byte[128];
        Assert.Null(HWiNfoSharedMemoryReader.Parse(buf));
    }
}
