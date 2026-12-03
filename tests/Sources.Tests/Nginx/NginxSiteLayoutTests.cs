using Urlog.Core.Sources;
using Urlog.Sources.Nginx;

namespace Urlog.Sources.Tests.Nginx;

/// <summary>
/// <c>fixtures/nginx/site-layout/sample.log</c>: invented access lines in a layout of a site's own, a token between
/// the address and the first dash and fields behind the user agent, with the token absent on some lines and a last
/// line that is cut. No built-in layout fits, so every line is a reject; what is pinned here is that each says so
/// in one reason and that the pipeline counts them under it.
/// </summary>
public sealed class NginxSiteLayoutTests
{
    private static string Sample => Path.Combine(Fixtures.Root, "fixtures", "nginx", "site-layout", "sample.log");

    [Fact]
    public async Task EveryLineIsRejectedWithTheOneReasonAndCountedUnderIt()
    {
        var (rows, result) = await Fixtures.ParseFileWithResultAsync(new NginxSource(), Sample);

        Assert.Equal(61, rows.Count);
        Assert.All(rows, row => Assert.Equal("no layout fits", row.Extras["reject_reason"]));
        Assert.Equal((61L, 61L), (result.Rows, result.Rejects));
        Assert.Equal(new Dictionary<string, long> { ["no layout fits"] = 61 }, result.RejectReasons);
        Assert.Equal(0, result.TimeFromFileRows);

        // A reject keeps the line byte for byte.
        var file = await File.ReadAllBytesAsync(Sample, TestContext.Current.CancellationToken);
        foreach (var row in rows)
        {
            Assert.Equal(file.AsSpan((int)row.FileOffset, row.RawBytes.Length).ToArray(), row.RawBytes.ToArray());
        }
    }

    [Fact]
    public async Task EveryRejectedLineCarriesTheTimeBetweenItsBrackets()
    {
        // Small chunks on two threads and one chunk on one thread: the rows are the same.
        var rows = await Fixtures.ParseFileAsync(new NginxSource(), Sample);
        var once = await Fixtures.ParseFileAsync(new NginxSource(), Sample, chunkBytes: 1 << 20, parallelism: 1);

        Assert.Equal(61, rows.Count);
        Assert.Equal(once, rows);
        foreach (var row in rows)
        {
            // Read here with the Common Log Format reader alone, so the finder is not checked against itself.
            var open = row.RawBytes.Span.IndexOf((byte)'[');
            Assert.True(ClfTimestamp.TryParse(row.RawBytes.Span.Slice(open + 1, ClfTimestamp.Length), out var unixMilliseconds));
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture), row.Ts);
            Assert.Equal("reject", row.Extras["timestamp.source"]);
        }

        // 00:00:00 +0200 on the first line, one second apart, 00:01:00 +0200 on the last, which is cut.
        Assert.Equal("2026-02-28T22:00:00.000Z", rows[0].Ts);
        Assert.Equal("2026-02-28T22:01:00.000Z", rows[^1].Ts);
    }

    [Fact]
    public async Task TheDetectorTakesTheFileForNginxWithAnUnknownLayout()
    {
        var bytes = await File.ReadAllBytesAsync(Sample, TestContext.Current.CancellationToken);
        var detection = NginxSource.Detect(bytes, default, new SniffContext("sample.log", bytes.Length), null);

        Assert.Equal((null, false), (detection.Layout, detection.LayoutKnown));
        Assert.InRange(detection.Confidence, 0.5f, 0.79f);
    }

    [Fact]
    public async Task ALineABuiltInFitsInTheSameFileIsARowAndTheRestKeepTheReason()
    {
        // The first lines choose no layout for the chunk; a plain combined line among them is still read.
        var site = await File.ReadAllTextAsync(Sample, TestContext.Current.CancellationToken);
        var combined = "198.51.100.9 - - [01/Mar/2026:00:02:00 +0200] \"GET /plain HTTP/1.1\" 200 77 \"-\" \"curl/8.11.0\"\n";
        var path = Path.Combine(Path.GetTempPath(), "urlog-site-layout-" + Guid.NewGuid().ToString("n") + ".log");
        await File.WriteAllTextAsync(path, site[..site.LastIndexOf('\n')] + "\n" + combined, TestContext.Current.CancellationToken);
        try
        {
            var (rows, result) = await Fixtures.ParseFileWithResultAsync(new NginxSource(), path, chunkBytes: 1 << 20, parallelism: 1);

            Assert.Equal(61, rows.Count);
            Assert.False(rows[^1].IsReject);
            Assert.Equal(new Dictionary<string, long> { ["no layout fits"] = 60 }, result.RejectReasons);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task AChunkWithALayoutKeepsTheReasonOfTheField()
    {
        // The layout is known here, so where a line stops fitting it is a statement about the line.
        var lines = Enumerable.Range(0, 20).Select(i => $"198.51.100.{i + 1} - - [01/Mar/2026:00:00:{i:00} +0000] \"GET /{i} HTTP/1.1\" 200 10 \"-\" \"curl/8.11.0\"").ToList();
        lines.Add("198.51.100.30 - - [31/Feb/2026:00:00:00 +0000] \"GET /bad HTTP/1.1\" 200 10 \"-\" \"curl/8.11.0\"");
        var path = Path.Combine(Path.GetTempPath(), "urlog-combined-" + Guid.NewGuid().ToString("n") + ".log");
        await File.WriteAllTextAsync(path, string.Join('\n', lines) + "\n", TestContext.Current.CancellationToken);
        try
        {
            var (rows, result) = await Fixtures.ParseFileWithResultAsync(new NginxSource(), path, chunkBytes: 1 << 20, parallelism: 1);

            Assert.Equal(21, rows.Count);
            Assert.Equal(new Dictionary<string, long> { ["bad timestamp"] = 1 }, result.RejectReasons);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
