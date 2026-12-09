using System.Buffers;
using System.Text;
using Urlog.Bench.Fixtures;
using Urlog.Bench.Stub;
using Urlog.Core.Pipeline;
using Urlog.Core.Sources;
using Urlog.Sources.Iis;

namespace Urlog.Bench.Tests;

/// <summary>
/// The real IIS tokeniser against the fixed-seed generator: the generator is pinned, every generated line is a
/// row and none a reject, and nothing allocates per row. The gate measures this pair at 1 GiB.
/// </summary>
public sealed class IisOnGeneratedFixtureTests : IDisposable
{
    private const long SampleBytes = 8L << 20;

    // Pinned from generator version 1. A change here means the measured numbers of TokeniseIis are void.
    private const string SampleSha256 = "b3d7fb4d143e8e236e6b22326f4b34d747bc3b3fc2e13c88b65214883435918f";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "urlog-bench-tests-" + Guid.NewGuid().ToString("N"));

    public IisOnGeneratedFixtureTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void TheGeneratorIsDeterministicAndPinned()
    {
        var a = FixtureStore.Generate(Path.Combine(_dir, "a.log"), new IisGen(FixtureStore.IisSeed), SampleBytes);
        var b = FixtureStore.Generate(Path.Combine(_dir, "b.log"), new IisGen(FixtureStore.IisSeed), SampleBytes);
        Assert.Equal(a.Sha256, b.Sha256);
        Assert.Equal(a.Counts, b.Counts);
        Assert.True(SampleSha256 == a.Sha256, $"the iis generator's output changed: {a.Sha256}. Bump its Version and measure TokeniseIis again.");
    }

    [Fact]
    public void TheDistributionIsWhatTheGeneratorSays()
    {
        var meta = FixtureStore.Generate(Path.Combine(_dir, "iis.log"), new IisGen(FixtureStore.IisSeed), 96L << 20);
        var lines = Encoding.UTF8.GetString(File.ReadAllBytes(meta.Path)).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(meta.Lines, lines.Length);
        Assert.InRange(meta.MeanLineBytes, 200, 280);
        Assert.InRange(meta.OddityLines / (double)meta.Lines, 0.04, 0.065);
        Assert.Equal(meta.Counts!["directive"], lines.Count(l => l.StartsWith('#')));
        Assert.True(meta.Counts["directive"] >= 8, "the header comes again inside the fixture");
        Assert.All(lines.Where(l => !l.StartsWith('#')).Take(50_000), l => Assert.Equal(17, l.Split(' ').Length));
        Assert.Contains(lines, l => l.Length > 1024);
        Assert.Contains(lines, l => l.Contains(" 2001:db8:", StringComparison.Ordinal) || l.Contains(" fe80::", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains(" EXAMPLE\\", StringComparison.Ordinal));
    }

    [Fact]
    public void EveryGeneratedLineParsesWithoutAllocating()
    {
        var meta = FixtureStore.Generate(Path.Combine(_dir, "iis.log"), new IisGen(FixtureStore.IisSeed), SampleBytes);
        var data = File.ReadAllBytes(meta.Path);
        var source = new IisSource();
        var writer = new NullBatchWriter();
        var ctx = InMemoryChunks.Context("web-01", writer);

        InMemoryChunks.Parse(source, data, ctx, writer, maxChunk: 100_000); // warm: JIT, first chunk, the one layout
        Assert.Equal(meta.Lines, writer.Rows);
        Assert.Equal(0, ctx.Rejects);
        Assert.Equal(meta.Bytes - (2 * meta.Lines), writer.RawBytes); // every byte but the line terminators went through raw

        var allocated = AllocationProbe.Least(_ => InMemoryChunks.Parse(source, data, ctx, writer, maxChunk: 100_000));

        Assert.Equal(meta.Lines * (1 + AllocationProbe.Passes), writer.Rows);
        Assert.Equal(0, ctx.Rejects);
        Assert.Equal(0, allocated);
        Assert.True(writer.Extras >= meta.Counts!["request"] * (1 + AllocationProbe.Passes) * 5, "port, substatus, win32 status, request bytes and duration of every request");
    }

    [Fact]
    public void TheGeneratedFixtureIsAnIisLogToTheSniffer()
    {
        var data = File.ReadAllBytes(FixtureStore.Generate(Path.Combine(_dir, "iis.log"), new IisGen(FixtureStore.IisSeed), 1 << 20).Path);
        var head = data.AsSpan(0, 64 << 10);
        var tail = data.AsSpan(data.Length - (4 << 10));
        Assert.Equal(1f, new IisSource().Sniff(head, tail, new SniffContext("u_ex260301.log", data.Length)));
    }
}
