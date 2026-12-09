using System.Buffers;
using Urlog.Core.Pipeline;
using Urlog.Core.Sources;
using Urlog.Sources.Iis;

namespace Urlog.Sources.Tests.Iis;

/// <summary>Every file under <c>fixtures/iis/adversarial/</c> produces rows or rejects, never an exception.</summary>
public sealed class IisAdversarialTests
{
    public static TheoryData<string> AdversarialFiles()
    {
        var data = new TheoryData<string>();
        foreach (var file in Directory.GetFiles(Path.Combine(Fixtures.Root, "fixtures", "iis", "adversarial")).Order(StringComparer.Ordinal))
        {
            data.Add(Path.GetFileName(file));
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AdversarialFiles))]
    public void RawBytesNeverThrowAndEveryLineIsARow(string file)
    {
        // Fed to Parse as they are, with no decoding: the parser must cope with any byte sequence.
        var data = Fixtures.Bytes("iis", Path.Combine("adversarial", file));
        var writer = new NullBatchWriter();
        var ctx = new ParseContext { CaseId = 1, DefaultHost = "web-01"u8.ToArray(), InFileOrder = true };
        ctx.Bind(writer);
        new IisSource().Parse(new ReadOnlySequence<byte>(data), ctx, writer);
        Assert.Equal(IisSourceTests.NonBlankLines(data), writer.Rows);
    }

    [Theory]
    [MemberData(nameof(AdversarialFiles))]
    public void RawBytesNeverAllocatePerRow(string file)
    {
        if (file == "hostile.log")
        {
            return; // its headers change on purpose, and a changed header compiles a layout
        }

        var data = Fixtures.Bytes("iis", Path.Combine("adversarial", file));
        var writer = new NullBatchWriter();
        var ctx = new ParseContext { CaseId = 1, DefaultHost = "web-01"u8.ToArray(), InFileOrder = true };
        ctx.Bind(writer);
        var source = new IisSource();
        source.Parse(new ReadOnlySequence<byte>(data), ctx, writer);
        Assert.Equal(0, AllocationProbe.Least(_ => source.Parse(new ReadOnlySequence<byte>(data), ctx, writer)));
    }

    [Fact]
    public async Task TruncatedLastLineIsARejectAndTheRestParse()
    {
        var rows = await Fixtures.ParseFileAsync(new IisSource(), Fixtures.Path("iis", "adversarial/truncated-last-line.log"));
        Assert.Equal(8, rows.Count);
        Assert.Equal(3, rows.Count(r => r.HttpStatus == 200));
        Assert.Equal(("field count", "2026-03-01 00:0"), (rows[^1].Extras["reject_reason"], rows[^1].Raw));
    }

    [Fact]
    public async Task Utf16IsTranscodedByCoreAndParsesCleanly()
    {
        var rows = await Fixtures.ParseFileAsync(new IisSource(), Fixtures.Path("iis", "adversarial/utf16.log"));
        Assert.Equal(7, rows.Count);
        Assert.All(rows, r => Assert.False(r.IsReject, r.ToString()));
        Assert.Equal(["/one", "/two", "/three"], rows.Skip(4).Select(r => r.UrlPath));
    }

    [Fact]
    public void Utf16FedRawReadsNoLine()
    {
        var rows = Fixtures.ParseBytes(new IisSource(), Fixtures.Bytes("iis", "adversarial/utf16.log"));
        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.Equal(0, r.HttpStatus));
    }

    [Fact]
    public async Task Latin1BytesPassThroughRawUnchanged()
    {
        var path = Fixtures.Path("iis", "adversarial/latin1.log");
        var rows = await Fixtures.ParseFileAsync(new IisSource(), path);
        Assert.Equal(7, rows.Count);
        Assert.All(rows, r => Assert.False(r.IsReject, r.ToString()));
        var file = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        var row = rows[4];
        Assert.Contains((byte)0xE9, row.RawBytes.ToArray());
        Assert.Equal(file.AsSpan((int)row.FileOffset, row.RawBytes.Length).ToArray(), row.RawBytes.ToArray());
    }

    [Fact]
    public async Task MixedNginxLinesAreRejectedAndW3cLinesParsed()
    {
        var rows = await Fixtures.ParseFileAsync(new IisSource(), Fixtures.Path("iis", "adversarial/mixed-nginx.log"));
        Assert.Equal(10, rows.Count);
        Assert.Equal(3, rows.Count(r => r.IsReject));
        Assert.All(rows.Where(r => r.IsReject), r => Assert.Equal("field count", r.Extras["reject_reason"]));
        Assert.All(rows.Where(r => r.IsReject), r => Assert.StartsWith("2026-03-01T00:00:0", r.Ts, StringComparison.Ordinal)); // the access time, read by core
        Assert.Equal(3, rows.Count(r => r.HttpStatus == 200));
    }

    [Fact]
    public async Task GarbageReadsNoLine()
    {
        var rows = await Fixtures.ParseFileAsync(new IisSource(), Fixtures.Path("iis", "adversarial/garbage.bin"));
        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.True(r.IsReject || r.Extras.ContainsKey("iis.directive"), r.ToString()));
    }

    [Fact]
    public async Task HostileHeadersAndValuesAreRowsOrRejects()
    {
        var rows = await Fixtures.ParseFileAsync(new IisSource(), Fixtures.Path("iis", "adversarial/hostile.log"));
        ParsedRow Line(string start) => rows.Single(r => r.Raw.StartsWith(start, StringComparison.Ordinal));
        string? Reason(string start) => Line(start).Extras.GetValueOrDefault("reject_reason");

        Assert.Equal("no fields header", Reason("2026-03-01 00:00:00 after-an-empty-header"));
        Assert.Equal("separator", Reason("2026-03-01,00:00:01"));
        Assert.Equal("separator", Reason("2026-03-01 00:00:02 spaces"));
        Assert.Equal("too many fields", Reason("2026-03-01 00:00:03 v0"));

        // A header that repeats names and uses the names core writes: the first of a name counts, the forged keys are not stored.
        var forged = Line("2026-03-01 00:00:04");
        Assert.False(forged.IsReject);
        Assert.Equal(("2026-03-01T00:00:04.000Z", "::ffff:198.51.100.7", (ushort)200), (forged.Ts, forged.SourceIp, forged.HttpStatus));
        Assert.Equal(new SortedDictionary<string, string>(StringComparer.Ordinal) { ["cs-x-a"] = "first", ["http.request.cookie"] = "a=1", ["plain"] = "kept" }, forged.Extras);

        Assert.Equal((ushort)0, Line("2026-03-01 00:00:05").HttpStatus); // 99999 is no status
        Assert.Equal((ushort)0, Line("2026-03-01 00:00:06").HttpStatus);
        Assert.Equal("bad timestamp", Reason("2026-03-01 24:00:00"));
        Assert.Equal("bad timestamp", Reason("0000-00-00"));
        Assert.Equal("bad timestamp", Reason("9999-12-31"));
        Assert.Equal("bad timestamp", Reason("1969-12-31"));
        Assert.Equal("2026-03-01T00:00:07.500Z", Line("2026-03-01 00:00:07.5").Ts);
        Assert.Equal("bad timestamp", Reason("2026-03-01 00:00:08."));
        Assert.Equal((false, (ushort)0), (Line("2026-03-01 00:00:09").IsReject, Line("2026-03-01 00:00:09").HttpStatus)); // two spaces are an empty field
        Assert.Null(Reason("2026-03-01 00:00:10"));
        Assert.Null(Reason("2026-03-01 00:00:11"));

        // Numbers too long to be one, a sign, leading zeros.
        var longNumber = Line("2026-03-01 00:00:12");
        Assert.Equal(("::", "300.1.1.1", false), (longNumber.SourceIp, longNumber.Extras["source.address"], longNumber.Extras.ContainsKey("event.duration")));
        var signed = Line("2026-03-01 00:00:13");
        Assert.Equal(("::ffff:198.51.100.7", (ushort)0, false), (signed.SourceIp, signed.HttpStatus, signed.Extras.ContainsKey("event.duration")));
        var zeros = Line("2026-03-01 00:00:14");
        Assert.Equal(((ushort)200, "0"), (zeros.HttpStatus, zeros.Extras["event.duration"]));

        Assert.Equal("local time", Reason("2026-03-01 00:00:15"));
        Assert.Null(Reason("2026-03-01 00:00:16")); // another program's header without a time format
        Assert.Equal("local time", Reason("2026-03-01 00:00:17"));
        Assert.Null(Reason("2026-03-01 00:00:18"));
        Assert.Equal(new string('d', 300), rows.Single(r => r.Raw.Length == 301).Extras["iis.directive"].ToLowerInvariant());
    }
}
