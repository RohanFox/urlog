using Urlog.Core.Sources;
using Urlog.Sources.Nginx;

namespace Urlog.Sources.Tests.Nginx;

/// <summary>
/// <c>fixtures/nginx/site-layout/sample.log</c>: invented access lines in a layout of a site's own, <c>combined</c>
/// with a token between the address and the first dash and fields behind the user agent, the token absent on some
/// lines and a last line that is cut. No built-in layout fits; the source derives the layout from the lines
/// (<c>combined+1</c>) and writes typed rows, which <c>expected.jsonl</c> holds.
/// </summary>
public sealed class NginxSiteLayoutTests
{
    private static string Sample => Path.Combine(Fixtures.Root, "fixtures", "nginx", "site-layout", "sample.log");

    private static string Expected => Path.Combine(Fixtures.Root, "fixtures", "nginx", "site-layout", "expected.jsonl");

    [Fact]
    public async Task TheSampleGivesItsExpectedRowsWhateverTheChunks()
    {
        var expected = Fixtures.ReadExpectedFile(Expected);
        // Small chunks on two threads and one chunk on one thread: each chunk derives the layout for itself.
        var (rows, result) = await Fixtures.ParseFileWithResultAsync(new NginxSource(), Sample);
        var once = await Fixtures.ParseFileAsync(new NginxSource(), Sample, chunkBytes: 1 << 20, parallelism: 1);

        Assert.Equal(expected.Count, rows.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.True(expected[i] == rows[i], $"row {i} differs.\nexpected: {expected[i]}\nactual:   {rows[i]}");
        }

        Assert.Equal(rows, once);
        Assert.Equal((61L, 1L), (result.Rows, result.Rejects));
        Assert.Equal(new Dictionary<string, long> { ["unterminated quote"] = 1 }, result.RejectReasons);
        Assert.Equal(0, result.TimeFromFileRows);

        var file = await File.ReadAllBytesAsync(Sample, TestContext.Current.CancellationToken);
        foreach (var row in rows)
        {
            Assert.Equal(file.AsSpan((int)row.FileOffset, row.RawBytes.Length).ToArray(), row.RawBytes.ToArray());
        }
    }

    [Fact]
    public async Task TheAddedTokenIsAnExtraTheFieldsBehindTheAgentAreTrailingAndTheRestIsTyped()
    {
        var rows = await Fixtures.ParseFileAsync(new NginxSource(), Sample);

        var first = rows[0];
        Assert.Equal(("2001:db8::1", "RO", "get", "/", (ushort)200, 512UL), (first.SourceIp, first.Extras["nginx.pre1"], first.HttpMethod, first.UrlPath, first.HttpStatus, first.HttpResponseBodyBytes));
        Assert.Equal("2026-02-28T22:00:00.000Z", first.Ts);
        Assert.StartsWith("\"-\" \"www.example.com\" 0.004", first.Extras["trailing"], StringComparison.Ordinal);
        Assert.DoesNotContain("timestamp.source", first.Extras.Keys);

        // A dash where the token stands is no value, like any other field.
        var dashed = rows.Where(r => !r.IsReject && r.Raw.Split(' ')[1] == "-").ToList();
        Assert.Equal(6, dashed.Count);
        Assert.All(dashed, r => Assert.DoesNotContain("nginx.pre1", r.Extras.Keys));
        Assert.Equal("alice", rows.First(r => r.UserName.Length > 0).UserName);

        // The cut line keeps its bytes, its time and the reason of the field that is cut.
        Assert.True(rows[^1].IsReject);
        Assert.Equal(("unterminated quote", "reject", "2026-02-28T22:01:00.000Z"), (rows[^1].Extras["reject_reason"], rows[^1].Extras["timestamp.source"], rows[^1].Ts));
    }

    [Fact]
    public async Task TheDetectorReportsTheDerivedLayoutBelowTheConfidentScore()
    {
        var bytes = await File.ReadAllBytesAsync(Sample, TestContext.Current.CancellationToken);
        var detection = NginxSource.Detect(bytes, default, new SniffContext("sample.log", bytes.Length), null);

        Assert.Equal(("combined+1", true), (detection.Layout, detection.LayoutKnown));
        // 60 of the 61 sampled lines are read, at the weight of a derived layout.
        Assert.Equal(0.7f * 60 / 61, detection.Confidence, 0.001f);
    }

    [Fact]
    public async Task APlainCombinedLineInTheSameFileIsARowToo()
    {
        var site = await File.ReadAllTextAsync(Sample, TestContext.Current.CancellationToken);
        var combined = "198.51.100.9 - - [01/Mar/2026:00:02:00 +0200] \"GET /plain HTTP/1.1\" 200 77 \"-\" \"curl/8.11.0\"\n";
        var rows = await ParseTextAsync(site[..site.LastIndexOf('\n')] + "\n" + combined);

        Assert.Equal(61, rows.Rows.Count);
        Assert.Equal(0, rows.Result.Rejects);
        Assert.Equal("/plain", rows.Rows[^1].UrlPath);
        Assert.DoesNotContain("nginx.pre1", rows.Rows[^1].Extras.Keys);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task UpToFourAddedTokensAreDerivedAndNamedInLineOrder(int added)
    {
        var tokens = string.Concat(Enumerable.Range(1, added).Select(i => $" t{i}"));
        var text = string.Concat(Enumerable.Range(0, 20).Select(i => $"198.51.100.{i + 1}{tokens} - bob [01/Mar/2026:00:00:{i:00} +0000] \"GET /{i} HTTP/1.1\" 200 10 \"-\" \"curl/8.11.0\" 0.01\n"));
        var bytes = System.Text.Encoding.ASCII.GetBytes(text);

        var detection = NginxSource.Detect(bytes, default, new SniffContext("a.log", bytes.Length), null);
        Assert.Equal(($"combined+{added}", 0.7f, true), (detection.Layout, detection.Confidence, detection.LayoutKnown));

        var rows = await ParseTextAsync(text);
        Assert.Equal(0, rows.Result.Rejects);
        Assert.All(rows.Rows, row =>
        {
            Assert.Equal("bob", row.UserName);
            Assert.Equal("0.01", row.Extras["trailing"]);
            for (var i = 1; i <= added; i++)
            {
                Assert.Equal($"t{i}", row.Extras[$"nginx.pre{i}"]);
            }
        });
    }

    [Fact]
    public async Task FiveAddedTokensAreNotDerived()
    {
        var text = string.Concat(Enumerable.Range(0, 20).Select(i => $"198.51.100.{i + 1} a b c d e - - [01/Mar/2026:00:00:{i:00} +0000] \"GET /{i} HTTP/1.1\" 200 10 \"-\" \"curl/8.11.0\"\n"));
        var bytes = System.Text.Encoding.ASCII.GetBytes(text);
        var detection = NginxSource.Detect(bytes, default, new SniffContext("a.log", bytes.Length), null);

        Assert.Equal((null, false), (detection.Layout, detection.LayoutKnown));
        Assert.Equal(new Dictionary<string, long> { ["no layout fits"] = 20 }, (await ParseTextAsync(text)).Result.RejectReasons);
    }

    [Fact]
    public async Task MostLinesDecideAndALineWithAnotherCountSaysThatNoLayoutFits()
    {
        // 17 lines with one added token, 3 with two. Where a layout that was never the line's stopped fitting
        // says nothing about the line, so those three carry the one reason and not the name of a field.
        var lines = Enumerable.Range(0, 20).Select(i => $"198.51.100.{i + 1} {(i % 7 == 3 ? "RO extra" : "RO")} - - [01/Mar/2026:00:00:{i:00} +0000] \"GET /{i} HTTP/1.1\" 200 10 \"-\" \"curl/8.11.0\"").ToList();
        // A line with the chunk's count that is damaged keeps the reason of its field.
        lines.Add("198.51.100.40 RO - - [31/Feb/2026:00:00:00 +0000] \"GET /bad HTTP/1.1\" 200 10 \"-\" \"curl/8.11.0\"");
        var text = string.Join('\n', lines) + "\n";
        var bytes = System.Text.Encoding.ASCII.GetBytes(text);

        var detection = NginxSource.Detect(bytes, default, new SniffContext("a.log", bytes.Length), null);
        Assert.Equal("combined+1", detection.Layout);
        Assert.Equal(0.7f * 17 / 21, detection.Confidence, 0.001f);

        var rows = await ParseTextAsync(text);
        Assert.Equal(21, rows.Rows.Count);
        Assert.Equal(new Dictionary<string, long> { ["no layout fits"] = 3, ["bad timestamp"] = 1 }, rows.Result.RejectReasons);
        Assert.All(rows.Rows.Where(r => r.IsReject && r.Extras["reject_reason"] == "no layout fits"), r => Assert.Equal("reject", r.Extras["timestamp.source"]));
    }

    [Fact]
    public async Task AFileOfABuiltInWithAFewLinesOfAddedTokensKeepsTheBuiltIn()
    {
        var lines = Enumerable.Range(0, 20).Select(i => $"198.51.100.{i + 1}{(i % 5 == 0 ? " RO" : string.Empty)} - - [01/Mar/2026:00:00:{i:00} +0000] \"GET /{i} HTTP/1.1\" 200 10 \"-\" \"curl/8.11.0\"").ToList();
        var text = string.Join('\n', lines) + "\n";
        var bytes = System.Text.Encoding.ASCII.GetBytes(text);

        Assert.Equal("combined", NginxSource.Detect(bytes, default, new SniffContext("a.log", bytes.Length), null).Layout);
        var parsed = await ParseTextAsync(text);
        Assert.Equal((20L, 4L), (parsed.Result.Rows, parsed.Result.Rejects));
    }

    [Fact]
    public async Task AChunkWithALayoutKeepsTheReasonOfTheField()
    {
        // The layout is known here, so where a line stops fitting it is a statement about the line.
        var lines = Enumerable.Range(0, 20).Select(i => $"198.51.100.{i + 1} - - [01/Mar/2026:00:00:{i:00} +0000] \"GET /{i} HTTP/1.1\" 200 10 \"-\" \"curl/8.11.0\"").ToList();
        lines.Add("198.51.100.30 - - [31/Feb/2026:00:00:00 +0000] \"GET /bad HTTP/1.1\" 200 10 \"-\" \"curl/8.11.0\"");
        var rows = await ParseTextAsync(string.Join('\n', lines) + "\n");

        Assert.Equal(21, rows.Rows.Count);
        Assert.Equal(new Dictionary<string, long> { ["bad timestamp"] = 1 }, rows.Result.RejectReasons);
    }

    [Fact]
    public void TheDerivedLayoutIsAnOrdinaryLayoutCompiledOnce()
    {
        var layout = NginxLayout.CombinedPlus(2);

        Assert.Same(layout, NginxLayout.CombinedPlus(2));
        Assert.Equal("combined+2", layout.Name);
        Assert.Equal("$remote_addr $nginx_pre1 $nginx_pre2 $ident $remote_user [$time_local] \"$request\" $status $body_bytes_sent \"$http_referer\" \"$http_user_agent\"", layout.Format);
        Assert.Equal(["", "nginx.pre1", "nginx.pre2", "ident"], layout.Fields.Take(4).Select(f => f.Key).ToArray());
        Assert.Throws<ArgumentOutOfRangeException>(() => NginxLayout.CombinedPlus(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => NginxLayout.CombinedPlus(NginxLayout.MaxAdded + 1));
    }

    /// <summary>The text as one file in one chunk on one thread.</summary>
    private static async Task<(List<ParsedRow> Rows, Urlog.Core.Pipeline.PipelineResult Result)> ParseTextAsync(string text)
    {
        var path = Path.Combine(Path.GetTempPath(), "urlog-site-layout-" + Guid.NewGuid().ToString("n") + ".log");
        await File.WriteAllTextAsync(path, text, TestContext.Current.CancellationToken);
        try
        {
            return await Fixtures.ParseFileWithResultAsync(new NginxSource(), path, chunkBytes: 1 << 20, parallelism: 1);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
