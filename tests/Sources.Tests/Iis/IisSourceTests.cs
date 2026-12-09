using System.Buffers;
using System.Text;
using Urlog.Core.Pipeline;
using Urlog.Core.Sources;
using Urlog.Sources.Iis;

namespace Urlog.Sources.Tests.Iis;

public sealed class IisSourceTests
{
    private const string Header15 =
        "#Software: Microsoft Internet Information Services 10.0\n" +
        "#Version: 1.0\n" +
        "#Date: 2026-03-01 10:00:00\n" +
        "#Fields: date time s-ip cs-method cs-uri-stem cs-uri-query s-port cs-username c-ip cs(User-Agent) cs(Referer) sc-status sc-substatus sc-win32-status time-taken\n";

    private const string Line15 = "2026-03-01 10:00:01 192.0.2.10 GET /a x=1 443 EXAMPLE\\carol 198.51.100.7 curl/8.11.0 https://www.example.com/ 200 0 0 12\n";

    /// <summary>A zone and a year that must change nothing: the times of a W3C record are UTC and carry their year.</summary>
    private static readonly TimeSpan AnyZone = TimeSpan.FromHours(5);

    [Fact]
    public void RegisteredStatefulAndUtc()
    {
        var registration = Assert.Single(LogSourceRegistry.Registrations, r => r.Id == "iis");
        Assert.Equal(["w3c", "iis-w3c"], registration.Aliases);
        var source = registration.Factory();
        Assert.IsType<IisSource>(source);
        Assert.True(source.Info.Stateful, "a later #Fields replaces the layout, so chunks must arrive in order");
        Assert.True(source.Info.UtcTimestamps);
        Assert.False(source.Info.NaiveTimestamps, "the zone of the file changes no row, so the file carries no assumed-zone flag");
        Assert.Contains(EventColumn.DestinationIp, source.Schema.Columns);
    }

    [Theory]
    [InlineData("iis")]
    [InlineData("iis/cut")]
    public async Task SampleRoundTripsExpectedJsonl(string directory)
    {
        var expected = Fixtures.ReadExpectedFile(Fixtures.Path(directory, "expected.jsonl"));
        var actual = await Fixtures.ParseFileAsync(new IisSource(), Fixtures.Path(directory, "sample.log"), timeZoneHint: AnyZone, yearHint: 1999);

        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.True(expected[i].SameEveryColumn(actual[i]), $"row {i} differs.\nexpected: {expected[i]}\nactual:   {actual[i]}");
        }

        // raw is the file's bytes at file_offset, byte for byte, with no terminator; rows and blank lines are every line.
        var file = Fixtures.Bytes(directory, "sample.log");
        foreach (var row in actual)
        {
            Assert.Equal(file.AsSpan((int)row.FileOffset, row.RawBytes.Length).ToArray(), row.RawBytes.ToArray());
            var next = (int)row.FileOffset + row.RawBytes.Length;
            Assert.True(next == file.Length || file[next] == (byte)'\n' || file[next] == (byte)'\r', $"raw at {row.FileOffset} does not end at a line terminator");
        }

        Assert.Equal(NonBlankLines(file), actual.Count);
    }

    [Fact]
    public async Task TheSampleShowsBothFieldListsARepeatedHeaderAndAChangedOne()
    {
        var rows = await Fixtures.ParseFileAsync(new IisSource(), Fixtures.Path("iis", "sample.log"));

        Assert.Equal(5, rows.Count(r => r.Extras.TryGetValue("iis.directive", out var name) && name == "fields"));
        Assert.Equal(4, rows.Count(r => r.Extras.TryGetValue("iis.directive", out var name) && name == "software"));
        Assert.Equal(["field count", "field count", "bad timestamp"], rows.Where(r => r.IsReject).Select(r => r.Extras["reject_reason"]));
        Assert.Contains(rows, r => r.RawBytes.Length > 10_000 && !r.IsReject && r.UrlQuery.Length > 10_000);
        Assert.Contains(rows, r => r.SourceIp == "2001:db8:85a3::8a2e:370:7334" && r.DestinationIp == "2001:db8::10");

        // 15 fields: no byte counts. 17 fields: sc-bytes is the column, cs-bytes an extras key.
        var first = rows.First(r => r.UrlPath == "/login.aspx");
        Assert.Equal(("post", "EXAMPLE\\alice", "ReturnUrl=%2Fadmin", (ushort)302, "success", 0UL), (first.HttpMethod, first.UserName, first.UrlQuery, first.HttpStatus, first.EventOutcome, first.HttpResponseBodyBytes));
        Assert.Equal("187000000", first.Extras["event.duration"]);
        Assert.Equal("POST /login.aspx ReturnUrl=%2Fadmin", first.Message);
        var download = rows.First(r => r.UrlPath == "/download/report.zip");
        Assert.Equal((5_242_880UL, "412", "https://www.example.com/reports"), (download.HttpResponseBodyBytes, download.Extras["http.request.bytes"], download.HttpReferrer));
        Assert.Equal("iis", download.Program);

        // An address with a zone id keeps the address in the column and the text as logged beside it.
        var linkLocal = rows.First(r => r.HttpMethod == "head");
        Assert.Equal(("fe80::20c:29ff:fe1a:2b3c", "fe80::20c:29ff:fe1a:2b3c%3", "fe80::1"), (linkLocal.SourceIp, linkLocal.Extras["source.address"], linkLocal.DestinationIp));

        // Values that are not what the field holds leave the column at its default; the row stays.
        var odd = rows.First(r => r.UrlPath == "/odd-values");
        Assert.Equal(((ushort)0, "::", "localhost", "7000000"), (odd.HttpStatus, odd.SourceIp, odd.Extras["source.address"], odd.Extras["event.duration"]));
        Assert.DoesNotContain("-", rows.Where(r => !r.IsReject).SelectMany(r => r.Extras.Values));
    }

    [Fact]
    public async Task CustomFieldsGoToTheirKeysAndTheComputerNameIsTheHost()
    {
        var rows = await Fixtures.ParseFileAsync(new IisSource(), Fixtures.Path("iis", "sample.log"));
        var row = rows.First(r => r.UrlPath == "/a");

        Assert.Equal("web-02", row.Host);
        Assert.Equal("1.1", row.HttpVersion);
        Assert.Equal("www.example.com", row.Extras["url.domain"]);
        Assert.Equal("W3SVC1", row.Extras["iis.site"]);
        Assert.Equal("session=abc123;+theme=dark", row.Extras["http.request.cookie"]);
        Assert.Equal("203.0.113.9,+10.0.0.1", row.Extras["network.forwarded_ip"]);
        Assert.Equal("req-0001", row.Extras["cs-x-request-id"]); // cs(X-Request-Id): a form a search can type
        Assert.Equal("ams", row.Extras["x-edge-location"]);
        Assert.Equal("web-01", rows.First(r => r.UrlPath == "/default.htm").Host);
    }

    [Fact]
    public void AHeaderBlockIsDatedAsOneFromItsDate()
    {
        var rows = Parse(Header15 + Line15 + "2026-03-01 10:07:30 192.0.2.10 GET /b - 443 - 198.51.100.7 - - 200 0 0 1\n" + Header15.Replace("10:00:00", "11:45:00", StringComparison.Ordinal) + Line15.Replace("10:00:01", "11:45:02", StringComparison.Ordinal));

        // The two lines above #Date have no line before them at the top of a file, and take the restart time
        // further down, not the time of the last request before the restart.
        Assert.All(rows.Take(4), r => Assert.Equal("2026-03-01T10:00:00.000Z", r.Ts));
        Assert.All(rows.Skip(6).Take(4), r => Assert.Equal("2026-03-01T11:45:00.000Z", r.Ts));
        Assert.Equal(["software", "version", "date", "fields"], rows.Take(4).Select(r => r.Extras["iis.directive"]));
        Assert.Equal(["header", "header", null, "header"], rows.Take(4).Select(r => r.Extras.GetValueOrDefault("timestamp.source")));
        Assert.All(rows.Take(4), r => Assert.Equal((r.Raw, "iis", "web-01"), (r.Message, r.Program, r.Host)));
        Assert.DoesNotContain(rows, r => r.Ts == ParsedRow.Epoch);
    }

    [Fact]
    public void ABlockWithoutADateTakesTheTimeOfTheLineBeforeOrNone()
    {
        var rows = Parse("#Remark: before anything\n\n" + Header15 + Line15 + "#Remark: after a request\n#Shutdown by the service\n");

        Assert.Equal((ParsedRow.Epoch, "remark"), (rows[0].Ts, rows[0].Extras["iis.directive"]));
        Assert.False(rows[0].Extras.ContainsKey("timestamp.source"));
        Assert.Equal(("2026-03-01T10:00:01.000Z", "previous", "remark"), (rows[^2].Ts, rows[^2].Extras["timestamp.source"], rows[^2].Extras["iis.directive"]));
        Assert.Equal(("2026-03-01T10:00:01.000Z", "shutdown"), (rows[^1].Ts, rows[^1].Extras["iis.directive"])); // no colon: the name is the first word
    }

    [Fact]
    public void ALayoutWithoutDateTakesItFromTheHeaderAndMovesADayWhenTheTimeWraps()
    {
        var rows = Parse(
            "#Date: 2026-03-01 23:59:00\n" +
            "#Fields: time cs-method cs-uri-stem sc-status\n" +
            "23:59:58 GET /a 200\n" +
            "23:59:57 GET /a-little-late 200\n" +
            "00:00:01 GET /b 200\n" +
            "13:00:00 GET /c 200\n" +
            "00:30:00 GET /d 200\n" +
            "#Date: 2026-03-10 05:00:00\n" +
            "05:00:01 GET /e 200\n");

        Assert.Equal(
            ["2026-03-01T23:59:58.000Z", "2026-03-01T23:59:57.000Z", "2026-03-02T00:00:01.000Z", "2026-03-02T13:00:00.000Z", "2026-03-03T00:30:00.000Z", "2026-03-10T05:00:01.000Z"],
            rows.Where(r => !r.Extras.ContainsKey("iis.directive")).Select(r => r.Ts));
        Assert.All(rows.Where(r => !r.Extras.ContainsKey("iis.directive")), r => Assert.Equal("header", r.Extras["timestamp.source"]));
    }

    [Fact]
    public void WithoutADateAnywhereOrWithoutTimeTheRowsAreUndatedAndStillTyped()
    {
        var rows = Parse("#Fields: time cs-method cs-uri-stem sc-status\n10:00:00 GET /a 200\n#Fields: date cs-method cs-uri-stem sc-status\n2026-03-01 GET /b 404\n");

        var data = rows.Where(r => !r.Extras.ContainsKey("iis.directive")).ToList();
        Assert.All(data, r => Assert.Equal(ParsedRow.Epoch, r.Ts));
        Assert.All(data, r => Assert.False(r.IsReject));
        Assert.Equal([(ushort)200, (ushort)404], data.Select(r => r.HttpStatus));
        Assert.Equal(["10:00:00 GET /a 200", "2026-03-01 GET /b 404"], data.Select(r => r.Message)); // method, path and query do not stand together
    }

    [Fact]
    public async Task RejectedLinesAreDatedAsUtcWhateverTheZoneOfTheFile()
    {
        // Through the pipeline, which is what gives a source with UTC times a zero zone.
        var rows = await Fixtures.ParseFileAsync(new IisSource(), Fixtures.Path("iis", "cut/sample.log"), timeZoneHint: AnyZone);

        var rejected = rows.Where(r => r.IsReject).ToList();
        Assert.Equal(4, rejected.Count);
        Assert.All(rejected, r => Assert.Equal("no fields header", r.Extras["reject_reason"]));
        Assert.Equal([ParsedRow.Epoch, "2026-03-02T08:00:01.000Z", "2026-03-02T08:00:02.000Z", "2026-03-02T08:00:04.000Z"], rejected.Select(r => r.Ts));
        Assert.Equal("2026-03-02T08:15:01.000Z", rows[^2].Ts);
    }

    [Fact]
    public async Task ChunkBoundariesDoNotChangeRows()
    {
        // The layout, the header date and the time of the row before cross chunks; a header block never does.
        var path = Fixtures.Path("iis", "sample.log");
        Same(await Fixtures.ParseFileAsync(new IisSource(), path, chunkBytes: 1 << 20), await Fixtures.ParseFileAsync(new IisSource(), path, chunkBytes: 4096), "4096 through the pipeline");

        // Smaller than the pipeline cuts: 700 bytes hold the longest header and the line after it.
        var sample = Fixtures.Bytes("iis", "sample.log").AsSpan(3).ToArray();
        var once = Fixtures.ParseBytes(new IisSource(), sample);
        foreach (var maxChunk in new[] { 700, 1000, 2500 })
        {
            Same(once, Fixtures.ParseBytes(new IisSource(), sample, maxChunk), $"{maxChunk}");
        }

        static void Same(List<ParsedRow> once, List<ParsedRow> cut, string chunks)
        {
            Assert.Equal(once.Count, cut.Count);
            for (var i = 0; i < once.Count; i++)
            {
                Assert.True(once[i].SameEveryColumn(cut[i]), $"row {i} differs with chunks of {chunks}\n{once[i]}\n{cut[i]}");
            }
        }
    }

    [Fact]
    public void TheFramingNeverEndsAChunkOnADirectiveLine()
    {
        var framing = new IisSource().Framing;
        var text = Encoding.ASCII.GetBytes(Header15 + Line15 + "\n" + Header15 + Line15 + Header15);

        for (var length = 1; length <= text.Length; length++)
        {
            var end = framing.LastRecordEnd(text.AsSpan(0, length));
            Assert.True(end == 0 || text[end - 1] == (byte)'\n', $"{length}: the cut at {end} is inside a line");
            if (end > 0)
            {
                var start = text.AsSpan(0, end - 1).LastIndexOf((byte)'\n') + 1;
                Assert.True(text[start] != (byte)'#', $"{length}: the chunk ends on the directive line at {start}");
            }
        }

        // A file that is a header and nothing else is still read whole: core hands over what is left at the end.
        var rows = Parse(Header15);
        Assert.Equal(4, rows.Count);
        Assert.All(rows, r => Assert.Equal("2026-03-01T10:00:00.000Z", r.Ts));
    }

    [Fact]
    public void LinesAfterALocalTimeDirectiveAreRejectedUntilAnotherHeaderSaysOtherwise()
    {
        var rows = Parse(
            Header15 + Line15 +
            "#Version: 1.5\n#Software: Microsoft Windows Firewall\n#Time Format: Local\n#Fields: date time action protocol src-ip\n" +
            "2026-03-01 12:00:00 DROP TCP 198.51.100.7\n" +
            "2026-03-01 12:00:01 ALLOW UDP 198.51.100.8\n" +
            Header15 + Line15);

        var data = rows.Where(r => !r.Extras.ContainsKey("iis.directive")).ToList();
        Assert.Equal([null, "local time", "local time", null], data.Select(r => r.Extras.GetValueOrDefault("reject_reason")));
        Assert.Equal("time format", rows.First(r => r.Raw.StartsWith("#Time", StringComparison.Ordinal)).Extras["iis.directive"]);
    }

    [Fact]
    public void AHeaderWithCommasOrTooManyNamesReadsNoLine()
    {
        var many = "#Fields: " + string.Join(' ', Enumerable.Range(0, IisSource.MaxFields + 1).Select(i => $"f{i}")) + "\n";
        var rows = Parse(
            "#Software: Microsoft Exchange Server\n#Fields: date-time,client-ip,client-hostname,event-id\n" +
            "2026-03-01T10:00:00.000Z,198.51.100.7,mail.example.com,RECEIVE\n" +
            many + string.Join(' ', Enumerable.Repeat("v", IisSource.MaxFields + 1)) + "\n" +
            "#Fields:\nafter an empty header\n" +
            "#Fields: " + string.Join(' ', Enumerable.Range(0, IisSource.MaxFields).Select(i => $"f{i}")) + "\n" +
            string.Join(' ', Enumerable.Repeat("v", IisSource.MaxFields)) + "\n");

        var data = rows.Where(r => !r.Extras.ContainsKey("iis.directive")).ToList();
        Assert.Equal(["separator", "too many fields", "no fields header", null], data.Select(r => r.Extras.GetValueOrDefault("reject_reason")));
        Assert.Equal(IisSource.MaxFields, data[^1].Extras.Count);
    }

    [Fact]
    public void ANameCoreWritesItselfIsNotStoredAndADuplicateKeepsTheFirst()
    {
        var rows = Parse(
            "#Fields: date time reject_reason timestamp.source iis.directive c-ip c-ip cs(X-A) CS(x-a) X-Forwarded-For cs(X_Forwarded_For) note\n" +
            "2026-03-01 10:00:00 forged forged forged 198.51.100.7 203.0.113.1 first second one two kept\n");

        var row = rows[^1];
        Assert.False(row.IsReject);
        Assert.Equal("::ffff:198.51.100.7", row.SourceIp);
        Assert.Equal(new SortedDictionary<string, string>(StringComparer.Ordinal) { ["cs-x-a"] = "first", ["network.forwarded_ip"] = "one", ["note"] = "kept" }, row.Extras);
    }

    [Fact]
    public void OneSpaceAtTheEndOfALineIsNotAField()
    {
        var rows = Parse("#Fields: date time cs-uri-stem sc-status\n2026-03-01 10:00:00 /a 200 \n2026-03-01 10:00:01 /b 200  \n2026-03-01 10:00:02  /c 200\n");

        Assert.Equal(("/a", (ushort)200, false), (rows[1].UrlPath, rows[1].HttpStatus, rows[1].IsReject));
        Assert.Equal("field count", rows[2].Extras["reject_reason"]);
        Assert.Equal("field count", rows[3].Extras["reject_reason"]);
    }

    [Fact]
    public void ParsingAllocatesNothingPerRow()
    {
        // One layout, its header repeated as a service start writes it: a layout is compiled per changed header, never per row.
        var block = Encoding.ASCII.GetBytes(Header15 + string.Concat(Enumerable.Repeat(Line15, 40)) + "2026-03-01 10:00:02 short line\n");
        var data = new byte[block.Length * 100];
        for (var i = 0; i < 100; i++)
        {
            block.CopyTo(data, i * block.Length);
        }

        var source = new IisSource();
        var writer = new NullBatchWriter();
        var ctx = new ParseContext { CaseId = 1, HostId = 1, FileId = 1, DefaultHost = "web-01"u8.ToArray(), InFileOrder = true };
        ctx.Bind(writer);

        source.Parse(new ReadOnlySequence<byte>(data), ctx, writer); // warm-up: JIT and tiering, and the one layout
        var rowsBefore = writer.Rows;
        var allocated = AllocationProbe.Least(_ => source.Parse(new ReadOnlySequence<byte>(data), ctx, writer));

        Assert.Equal(45 * 100 * AllocationProbe.Passes, writer.Rows - rowsBefore);
        Assert.Equal(0, allocated);
    }

    internal static int NonBlankLines(ReadOnlySpan<byte> file)
    {
        if (file.StartsWith("﻿"u8))
        {
            file = file[3..];
        }

        var lines = 0;
        foreach (var record in new RecordEnumerator(file, Framing.Line, 0))
        {
            if (!record.Bytes.IsEmpty)
            {
                lines++;
            }
        }

        return lines;
    }

    private static List<ParsedRow> Parse(string text) => Fixtures.ParseBytes(new IisSource(), Encoding.UTF8.GetBytes(text), timeZoneHint: AnyZone, yearHint: 1999);
}
