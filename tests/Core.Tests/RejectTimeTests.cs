using System.Buffers;
using System.Globalization;
using System.Text;
using Urlog.Core.Pipeline;
using Urlog.Core.Sources;

namespace Urlog.Core.Tests;

/// <summary>
/// The time of a rejected record (ADR 0005): read with the finder the generic source uses and marked
/// <c>reject</c>; without one the row stays undated, and only a file read in order carries the time of the
/// rejected record before it. No row depends on how the file was cut into chunks.
/// </summary>
public sealed class RejectTimeTests
{
    private const string Epoch = "1970-01-01T00:00:00.000Z";

    private sealed record Row(long Offset, string Ts, string Raw, string? TimeSource, string? Reason);

    private static List<Row> Reject(IEnumerable<string> records, bool inFileOrder = false, TimeSpan zone = default, int year = 1970)
    {
        var buffers = new PipelineBuffers(new PipelineOptions { BatchRows = 1000, Parallelism = 1, InFlightChunks = 3, InFlightBatches = 8 });
        var sink = new CollectingBatchSink();
        var writer = new EventBatchWriter(buffers.Batches, sink);
        var ctx = new ParseContext { CaseId = 1, InFileOrder = inFileOrder, TimeZoneHint = zone, YearHint = year };
        writer.Bind(ctx);
        long offset = 0;
        foreach (var record in records)
        {
            var bytes = Encoding.UTF8.GetBytes(record);
            ctx.Reject(bytes, offset, "not understood"u8);
            offset += bytes.Length + 1;
        }

        writer.Flush();
        var rows = Rows(sink);
        sink.ReturnAll();
        return rows;
    }

    private static List<Row> Rows(CollectingBatchSink sink)
    {
        var rows = new List<Row>();
        foreach (var batch in sink.Batches)
        {
            for (var i = 0; i < batch.RowCount; i++)
            {
                string? timeSource = null, reason = null;
                for (var e = i == 0 ? 0 : batch.ExtrasOffsets[i - 1]; e < batch.ExtrasOffsets[i]; e++)
                {
                    switch (batch.ExtrasKeys.RowString(e))
                    {
                        case "timestamp.source":
                            timeSource = batch.ExtrasValues.RowString(e);
                            break;
                        case "reject_reason":
                            reason = batch.ExtrasValues.RowString(e);
                            break;
                    }
                }

                var ts = DateTimeOffset.FromUnixTimeMilliseconds(batch.Ts[i]).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
                rows.Add(new Row((long)batch.FileOffset[i], ts, batch.StringSlot(EventColumns.StringSlot(EventColumn.Raw)).RowString(i), timeSource, reason));
            }
        }

        rows.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        return rows;
    }

    [Theory]
    [InlineData("203.0.113.7 XX - - [01/Mar/2026:10:00:04 +0200] \"GET / HTTP/1.1\" 200 1", "2026-03-01T08:00:04.000Z")]
    [InlineData("<38>1 2026-01-01T00:01:26Z web-01 sshd", "2026-01-01T00:01:26.000Z")]
    [InlineData("2026/03/01 10:00:04 [error] 12#12: *7 upstream timed out", "2026-03-01T10:00:04.000Z")]
    [InlineData("1772359204 something happened", "2026-03-01T10:00:04.000Z")]
    public void ATimeInTheRecordBecomesItsTimeAndIsMarked(string record, string expected)
    {
        var row = Assert.Single(Reject([record]));

        Assert.Equal((expected, "reject", "not understood"), (row.Ts, row.TimeSource, row.Reason));
        Assert.Equal(record, row.Raw);
    }

    [Fact]
    public void ATimeWithoutAZoneTakesTheZoneHintAndABsdTimeTakesTheYearHint()
    {
        var rows = Reject(["2026-03-01 10:00:04 naive", "Mar  1 10:00:05 web-01 odd"], zone: TimeSpan.FromHours(2), year: 2024);

        Assert.Equal("2026-03-01T08:00:04.000Z", rows[0].Ts);
        Assert.Equal("2024-03-01T08:00:05.000Z", rows[1].Ts);
    }

    [Fact]
    public void TheYearHintIsNotMovedByTheMonthsOfEarlierRecords()
    {
        // The generic source tracks the year across a file; a rejected record takes the hint as it stands.
        var rows = Reject(["Dec 31 23:59:59 web-01 last", "Jan  1 00:00:01 web-01 first"], inFileOrder: true, year: 2025);

        Assert.Equal(["2025-12-31T23:59:59.000Z", "2025-01-01T00:00:01.000Z"], rows.Select(r => r.Ts));
    }

    [Fact]
    public void ARecordWithoutATimeStaysUndatedWhereChunksComeInAnyOrder()
    {
        var rows = Reject(["2026-03-01T10:00:04Z dated", "no time here", string.Empty]);

        Assert.Equal(("2026-03-01T10:00:04.000Z", "reject"), (rows[0].Ts, rows[0].TimeSource));
        Assert.Equal((Epoch, null), (rows[1].Ts, rows[1].TimeSource));
        Assert.Equal((Epoch, null), (rows[2].Ts, rows[2].TimeSource));
        Assert.All(rows, row => Assert.Equal("not understood", row.Reason));
    }

    [Fact]
    public void InAFileReadInOrderARecordWithoutATimeTakesTheOneBefore()
    {
        var rows = Reject(["no time yet", "2026-03-01T10:00:04Z dated", "no time here", string.Empty, "2026-03-01T10:00:09Z dated", "after"], inFileOrder: true);

        Assert.Equal((Epoch, null), (rows[0].Ts, rows[0].TimeSource));
        Assert.Equal(("2026-03-01T10:00:04.000Z", "reject"), (rows[1].Ts, rows[1].TimeSource));
        Assert.Equal(("2026-03-01T10:00:04.000Z", "previous"), (rows[2].Ts, rows[2].TimeSource));
        Assert.Equal(("2026-03-01T10:00:04.000Z", "previous"), (rows[3].Ts, rows[3].TimeSource));
        Assert.Equal(("2026-03-01T10:00:09.000Z", "reject"), (rows[4].Ts, rows[4].TimeSource));
        Assert.Equal(("2026-03-01T10:00:09.000Z", "previous"), (rows[5].Ts, rows[5].TimeSource));
    }

    [Fact]
    public void ATimeBeyondTheFirst256BytesIsNotRead()
    {
        var row = Assert.Single(Reject([new string('x', 256) + " 2026-03-01T10:00:04Z"]));

        Assert.Equal((Epoch, null), (row.Ts, row.TimeSource));
    }

    [Fact]
    public void TheRestOfACutRecordIsNotSearchedForATime()
    {
        var buffers = new PipelineBuffers(new PipelineOptions { BatchRows = 1000, Parallelism = 1, InFlightChunks = 3, InFlightBatches = 8 });
        var sink = new CollectingBatchSink();
        var writer = new EventBatchWriter(buffers.Batches, sink);
        var ctx = new ParseContext { CaseId = 1 };
        writer.Bind(ctx);
        var rest = "rest of a long line 2026-03-01T10:00:04Z that began in the chunk before"u8;

        ctx.ChunkFileOffset = 4096;
        ctx.ChunkContinuesSplit = true;
        ctx.Reject(rest, 4096, "not understood"u8);
        ctx.Reject(rest, 4096 + rest.Length + 1, "not understood"u8);
        writer.Flush();

        var rows = Rows(sink);
        sink.ReturnAll();
        Assert.Equal((Epoch, null), (rows[0].Ts, rows[0].TimeSource));
        Assert.Equal(("2026-03-01T10:00:04.000Z", "reject"), (rows[1].Ts, rows[1].TimeSource));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheRowsDoNotDependOnWhereTheFileIsCut(bool stateful)
    {
        // Every seventh line is rejected: half of those carry a time, half do not.
        var text = new StringBuilder();
        for (var i = 0; i < 4000; i++)
        {
            text.Append(CultureInfo.InvariantCulture, $"{i} ok line {i}\n");
            if (i % 7 == 0)
            {
                text.Append(i % 14 == 0 ? string.Create(CultureInfo.InvariantCulture, $"BAD 2026-03-01T10:{i / 60 % 60:00}:{i % 60:00}Z at {i}\n") : string.Create(CultureInfo.InvariantCulture, $"BAD and no time at {i}\n"));
            }
        }

        var data = Encoding.ASCII.GetBytes(text.ToString());
        var small = await RunAsync(data, stateful, chunkBytes: 4096);
        var large = await RunAsync(data, stateful, chunkBytes: 1 << 20);

        Assert.Equal(large, small);
        var rejects = large.Where(r => r.Reason is not null).ToList();
        Assert.Equal(572, rejects.Count);
        Assert.Equal(286, rejects.Count(r => r.TimeSource == "reject"));
        Assert.Equal(stateful ? 286 : 0, rejects.Count(r => r.TimeSource == "previous"));
    }

    private static async Task<List<Row>> RunAsync(byte[] data, bool stateful, int chunkBytes)
    {
        var options = new PipelineOptions { ChunkBytes = chunkBytes, MaxRecordBytes = 4096, BatchRows = 100, Parallelism = 4, InFlightChunks = 6, InFlightBatches = 1000 };
        var sink = new CollectingBatchSink();
        await new ParsePipeline(new PipelineBuffers(options)).RunAsync(new MemoryStream(data), new NumberedLineSource(stateful), new FileIdentity(1, 1, 1, 1, "web-01"), sink, TestContext.Current.CancellationToken);
        var rows = Rows(sink);
        sink.ReturnAll();
        return rows;
    }

    [Fact]
    public void TheInOrderFinderAndTheOneForRejectsGiveTheSameAnswer()
    {
        Assert.True(FallbackTimestamps.GeneratedInstancesAreApart);
        // The finder holds its loop twice: once for a file read in order (the generic source), once for a caller
        // without state (Reject), which runs it on a generated regex or, when that one is taken, on a compiled
        // one. All three must read every line alike, or a rejected line and a generic row of the same bytes would
        // carry different times.
        // Lines with each shape at several places, shapes that only look like a time, lines without any, and a
        // time that starts before the end of the 256-byte window or after it.
        string[] shapes =
        [
            "2026-03-01T10:00:04Z", "2026-03-01 10:00:04,123+02:00", "2026/03/01 10:00:04", "2026-13-01T10:00:04Z", "x2026-03-01T10:00:04Z",
            "Mar  1 10:00:04", "Mar 1 2026 10:00:04", "Foo  1 10:00:04", "01/Mar/2026:10:00:04 +0200", "01/Foo/2026:10:00:04 +0200",
            "1772359204", "1772359204123", "1772359204.5", "ts=1772359204", "\"time\": 1772359204", "0000000001", "10:00:04", string.Empty,
        ];
        string[] frames =
        [
            "{0}", "{0} tail", "[{0}] tail", "head {0} tail", "<34>{0} web-01 app: tail", "203.0.113.7 XX - - [{0}] \"GET / HTTP/1.1\" 200 1", "a=1 {0}",
            new string('x', 250) + " {0}", new string('x', 300) + " {0} tail",
        ];
        var checkedLines = 0;
        var dated = 0;
        foreach (var frame in frames)
        {
            foreach (var shape in shapes)
            {
                var line = Encoding.UTF8.GetBytes(string.Format(CultureInfo.InvariantCulture, frame, shape));
                // A tracker that has seen no line gives the hint's year, as the caller without state does.
                var inOrder = FallbackTimestamps.TryFind(line, 7_200_000, new YearTracker(2026), out var a);
                var stateless = FallbackTimestamps.TryFind(line, 7_200_000, 2026, out var b);
                var compiled = FallbackTimestamps.TryFindCompiled(line, 7_200_000, 2026, out var c);
                Assert.True((inOrder, a) == (stateless, b) && (inOrder, a) == (compiled, c), $"the finders differ on: {Encoding.UTF8.GetString(line)}");
                checkedLines++;
                dated += inOrder ? 1 : 0;
            }
        }

        Assert.Equal(162, checkedLines);
        // Guards the set itself: lines with a time and lines without one are both in it.
        Assert.InRange(dated, 60, 110);
        Assert.False(FallbackTimestamps.TryFind(Encoding.UTF8.GetBytes(new string('x', 300) + " 2026-03-01T10:00:04Z"), 0, 2026, out _));
    }

    [Fact]
    public void RejectingOnSeveralThreadsAtOnceAllocatesNothingPerRow()
    {
        // One regex instance serves one caller at a time without allocating, so the finder keeps one per caller.
        const int Threads = 8;
        const int PerThread = 20_000;
        var record = "203.0.113.7 XX - - [01/Mar/2026:10:00:04 +0200] \"GET / HTTP/1.1\" 200 1"u8.ToArray();
        var contexts = new ParseContext[Threads];
        for (var t = 0; t < Threads; t++)
        {
            contexts[t] = new ParseContext { CaseId = 1 };
            contexts[t].Bind(new NullBatchWriter());
        }

        long Pass()
        {
            long allocated = 0;
            using var start = new Barrier(Threads);
            var threads = new Thread[Threads];
            for (var t = 0; t < Threads; t++)
            {
                var ctx = contexts[t];
                threads[t] = new Thread(() =>
                {
                    start.SignalAndWait();
                    var before = GC.GetAllocatedBytesForCurrentThread();
                    for (var i = 0; i < PerThread; i++)
                    {
                        ctx.Reject(record, i, "not understood"u8);
                    }

                    Interlocked.Add(ref allocated, GC.GetAllocatedBytesForCurrentThread() - before);
                });
                threads[t].Start();
            }

            foreach (var thread in threads)
            {
                thread.Join();
            }

            return allocated;
        }

        Pass(); // warm-up: JIT, and one regex instance per thread
        var least = Math.Min(Pass(), Math.Min(Pass(), Pass()));

        // A shared instance costs about 300 B per call here. The allowance is for a parallel test that takes an
        // instance in the same moment, which makes the pool compile one more.
        Assert.InRange(least / (double)(Threads * PerThread), 0, 1.0);
    }
}
