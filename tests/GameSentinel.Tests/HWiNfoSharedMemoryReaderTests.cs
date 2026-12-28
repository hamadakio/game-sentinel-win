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

    [Fact]
    public void Parse_HwInfo816LocalizedLabelsAndBlackwellSentinel_UsesOrigLabels()
    {
        const int readingSize816 = 460;
        const int offsetReading816 = 7104;
        var readings = new (uint Type, string Orig, string User, string Unit, double Value)[]
        {
            (HWiNfoSharedMemoryReader.SensorTypeVolt, "+12V", "+12V", "V", 12.168),
            (HWiNfoSharedMemoryReader.SensorTypeVolt, "+5V", "+5V", "V", 5.100),
            (HWiNfoSharedMemoryReader.SensorTypeVolt, "+3.3V", "+3,3V", "V", 3.404),
            (HWiNfoSharedMemoryReader.SensorTypeTemp, "CPU (Tctl/Tdie)", "CPU (Tctl/Tdie)", "C", 50.125),
            (HWiNfoSharedMemoryReader.SensorTypePower, "CPU Package Power", "Potência total da CPU", "W", 48.7),
            (HWiNfoSharedMemoryReader.SensorTypeTemp, "VRM MOS", "VRM MOS", "C", 38.0),
            (HWiNfoSharedMemoryReader.SensorTypeTemp, "Drive Temperature", "Temperatura do disco", "C", 40.0),
            (HWiNfoSharedMemoryReader.SensorTypeTemp, "Drive Temperature", "Temperatura do disco", "C", 36.0),
            (HWiNfoSharedMemoryReader.SensorTypeTemp, "Drive Temperature", "Temperatura do disco", "C", 42.0),
            (HWiNfoSharedMemoryReader.SensorTypeTemp, "GPU Memory Junction Temperature", "Temperatura de junção da memória GPU", "C", 58.0),
            (HWiNfoSharedMemoryReader.SensorTypeTemp, "GPU Hot Spot Temperature", "Temperatura de ponto quente da GPU", "C", 255.0)
        };

        var buf = new byte[offsetReading816 + readings.Length * readingSize816];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), HWiNfoSharedMemoryReader.ExpectedSignature);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32, 4), offsetReading816);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(36, 4), readingSize816);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(40, 4), (uint)readings.Length);

        for (int i = 0; i < readings.Length; i++)
        {
            var r = readings[i];
            var off = offsetReading816 + i * readingSize816;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off, 4), r.Type);
            Encoding.UTF8.GetBytes(r.Orig).CopyTo(buf, off + 12);
            Encoding.UTF8.GetBytes(r.User).CopyTo(buf, off + 140);
            Encoding.UTF8.GetBytes(r.Unit).CopyTo(buf, off + 268);
            BitConverter.GetBytes(r.Value).CopyTo(buf, off + 284);
        }

        var parsed = HWiNfoSharedMemoryReader.Parse(buf);
        Assert.NotNull(parsed);
        Assert.Equal(12.168, parsed!.V12RailV);
        Assert.Equal(5.100, parsed.V5RailV);
        Assert.Equal(3.404, parsed.V33RailV);
        Assert.Equal(50.1, parsed.CpuPackageTempC);
        Assert.Equal(48.7, parsed.CpuPackagePowerW);
        Assert.Equal(38.0, parsed.VrmTempC);
        Assert.Equal(3, parsed.SsdTempsC.Count);

        var (hotSpot, memJunction) = HWiNfoSharedMemoryReader.ParseGpuExtraTemps(buf);
        Assert.Null(hotSpot); // 255°C invalid sentinel ignored
        Assert.Equal(58.0, memJunction);
    }
}
