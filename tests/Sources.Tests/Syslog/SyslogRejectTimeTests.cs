using Urlog.Sources.Syslog;

namespace Urlog.Sources.Tests.Syslog;

/// <summary>
/// <c>fixtures/syslog/rejects</c>: invented lines, some of which the source rejects. A rejected line with a time
/// carries it, and one without takes the time of the rejected line before it, since a syslog file is read in
/// order. The time of a line that was read in between is not carried: the context sees only what it rejects.
/// </summary>
public sealed class SyslogRejectTimeTests
{
    private static readonly TimeSpan Zone = TimeSpan.FromHours(2);
    private const int Year = 2026;

    private static string Sample => Path.Combine(Fixtures.Root, "fixtures", "syslog", "rejects", "sample.log");

    [Fact]
    public async Task SampleRoundTripsExpectedJsonl()
    {
        var expected = Fixtures.ReadExpectedFile(Path.Combine(Fixtures.Root, "fixtures", "syslog", "rejects", "expected.jsonl"));
        var actual = await Fixtures.ParseFileAsync(new SyslogSource(), Sample, timeZoneHint: Zone, yearHint: Year);

        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.True(expected[i] == actual[i], $"row {i} differs.\nexpected: {expected[i]}\nactual:   {actual[i]}");
        }

        Assert.Equal(7, actual.Count(r => r.IsReject));
        Assert.Equal(4, actual.Count(r => r.Extras.TryGetValue("timestamp.source", out var source) && source == "previous"));
    }

    [Theory]
    [InlineData(64)]
    [InlineData(200)]
    public async Task TheCarriedTimeCrossesChunks(int maxChunk)
    {
        var sample = await File.ReadAllBytesAsync(Sample, TestContext.Current.CancellationToken);
        var once = SyslogSourceTests.Parse(sample, int.MaxValue, Year, Zone);
        var cut = SyslogSourceTests.Parse(sample, maxChunk, Year, Zone);

        Assert.Equal(once.Count, cut.Count);
        for (var i = 0; i < once.Count; i++)
        {
            Assert.True(once[i] == cut[i], $"row {i} differs between chunkings\n{once[i]}\n{cut[i]}");
        }
    }
}
