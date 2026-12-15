using System.IO.Hashing;
using MqttProbe.Core.Services.Plugins.Packaging;

namespace MqttProbe.Core.Tests.Services.Plugins.Packaging;

[TestFixture]
public class PluginPackageEntryExtractorTests
{
    private sealed class ChunkedMemoryStream(byte[] data, int chunkSize) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) =>
            base.Read(buffer, offset, Math.Min(count, chunkSize));
    }

    private static uint Crc32Of(byte[] data)
    {
        var crc = new Crc32();
        crc.Append(data);
        return crc.GetCurrentHashAsUInt32();
    }

    private static long Copy(
        Stream source,
        Stream destination,
        long runningTotal,
        long maxTotal,
        long declaredLength,
        uint declaredCrc32) =>
        PluginPackageEntryExtractor.Copy(
            source,
            destination,
            new byte[PluginPackageEntryExtractor.BufferSize],
            runningTotal,
            maxTotal,
            declaredLength,
            declaredCrc32,
            CancellationToken.None);

    [Test]
    public void Accepts_An_Entry_That_Ends_Exactly_At_The_Limit()
    {
        var payload = new byte[1_000];
        using var source = new ChunkedMemoryStream(payload, chunkSize: 300);
        using var destination = new MemoryStream();

        var total = Copy(source, destination, 0, 1_000, payload.Length, Crc32Of(payload));

        total.Should().Be(1_000);
        destination.Length.Should().Be(1_000);
    }

    [Test]
    public void Throws_The_Expansion_Limit_Exception_On_The_First_Byte_Over_The_Limit()
    {
        var payload = new byte[1_001];
        using var source = new ChunkedMemoryStream(payload, chunkSize: 1_001);
        using var destination = new MemoryStream();

        var act = () => Copy(source, destination, 0, 1_000, payload.Length, Crc32Of(payload));

        act.Should().Throw<PluginPackageExpansionLimitExceededException>().WithMessage("*1000*");
        destination.Length.Should().Be(0);
    }

    [Test]
    public void Does_Not_Write_A_Chunk_That_Would_Cross_The_Budget()
    {
        var payload = new byte[600];
        using var source = new ChunkedMemoryStream(payload, chunkSize: 500);
        using var destination = new MemoryStream();

        var act = () => Copy(source, destination, 0, 500, payload.Length, Crc32Of(payload));

        act.Should().Throw<PluginPackageExpansionLimitExceededException>();
        destination.Length.Should().Be(500, "the chunk that would cross the budget must not be written");
    }

    [Test]
    public void Applies_The_Budget_Across_Entries()
    {
        var first = new byte[400];
        var second = new byte[601];
        using var firstSource = new ChunkedMemoryStream(first, chunkSize: 400);
        using var destination = new MemoryStream();

        var runningTotal = Copy(firstSource, destination, 0, 1_000, first.Length, Crc32Of(first));

        runningTotal.Should().Be(400);

        using var secondSource = new ChunkedMemoryStream(second, chunkSize: 601);
        var act = () => Copy(secondSource, destination, runningTotal, 1_000, second.Length, Crc32Of(second));

        act.Should().Throw<PluginPackageExpansionLimitExceededException>();
        destination.Length.Should().Be(400, "the second entry must not write past the shared budget");
    }

    [Test]
    public void Throws_An_Integrity_Exception_When_The_Declared_Length_Does_Not_Match()
    {
        var payload = new byte[10];
        using var source = new ChunkedMemoryStream(payload, chunkSize: 10);
        using var destination = new MemoryStream();

        var act = () => Copy(source, destination, 0, 1_000, payload.Length + 1, Crc32Of(payload));

        act.Should().Throw<PluginPackageIntegrityException>().WithMessage("*length*");
    }

    [Test]
    public void Throws_An_Integrity_Exception_When_The_Checksum_Does_Not_Match()
    {
        var payload = new byte[10];
        using var source = new ChunkedMemoryStream(payload, chunkSize: 10);
        using var destination = new MemoryStream();

        var act = () => Copy(source, destination, 0, 1_000, payload.Length, Crc32Of(payload) ^ 1u);

        act.Should().Throw<PluginPackageIntegrityException>().WithMessage("*checksum*");
    }
}
