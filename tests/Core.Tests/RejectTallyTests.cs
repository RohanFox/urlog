using System.Buffers;
using System.Text;
using Urlog.Core.Pipeline;
using Urlog.Core.Sources;

namespace Urlog.Core.Tests;

/// <summary>
/// The counts a parse context keeps besides its rows: rejects by reason and rows dated from the file's own time.
/// The pipeline adds up the contexts of its parser threads.
/// </summary>
public sealed class RejectTallyTests
{
    private static (ParseContext Context, CollectingBatchSink Sink, EventBatchWriter Writer) Bound()
    {
        var buffers = new PipelineBuffers(new PipelineOptions { BatchRows = 1000, Parallelism = 1, InFlightChunks = 3, InFlightBatches = 8 });
        var sink = new CollectingBatchSink();
        var writer = new EventBatchWriter(buffers.Batches, sink);
        var ctx = new ParseContext { CaseId = 1 };
        writer.Bind(ctx);
        return (ctx, sink, writer);
    }

    private static Dictionary<string, long> Reasons(ParseContext ctx)
    {
        var reasons = new Dictionary<string, long>(StringComparer.Ordinal);
        ctx.AddRejectReasonsTo(reasons);
        return reasons;
    }

    [Fact]
    public void RejectsAreCountedByReasonAndAddUpToTheTotal()
    {
        var (ctx, sink, writer) = Bound();
        for (var i = 0; i < 10; i++)
        {
            ctx.Reject("x"u8, i, i % 3 == 0 ? "bad timestamp"u8 : "no layout fits"u8);
        }

        ctx.Reject("x"u8, 10, "a reason given as text");
        writer.Flush();

        Assert.Equal(11, ctx.Rejects);
        Assert.Equal(new Dictionary<string, long> { ["bad timestamp"] = 4, ["no layout fits"] = 6, ["a reason given as text"] = 1 }, Reasons(ctx));
        sink.ReturnAll();
    }

    [Fact]
    public void ReasonsPastTheLimitAreCountedAsOther()
    {
        var (ctx, sink, writer) = Bound();
        for (var i = 0; i < ParseContext.MaxRejectReasons + 5; i++)
        {
            ctx.Reject("x"u8, i, Encoding.UTF8.GetBytes("reason " + i));
        }

        ctx.Reject("x"u8, 99, "reason 0"u8);
        writer.Flush();

        var reasons = Reasons(ctx);
        Assert.Equal(ParseContext.MaxRejectReasons + 1, reasons.Count);
        Assert.Equal(5, reasons[ParseContext.OtherRejectReason]);
        Assert.Equal(2, reasons["reason 0"]);
        Assert.Equal(ctx.Rejects, reasons.Values.Sum());
        sink.ReturnAll();
    }

    [Fact]
    public void ARunOfRejectsWithKnownReasonsAllocatesNothing()
    {
        var (ctx, sink, writer) = Bound();
        ctx.Reject("x"u8, 0, "bad timestamp"u8);
        ctx.Reject("x"u8, 1, "no layout fits"u8);
        writer.Flush();
        sink.ReturnAll();

        var allocated = AllocationProbe.Least(_ =>
        {
            for (var i = 0; i < 100; i++)
            {
                ctx.Reject("x"u8, i, i % 2 == 0 ? "bad timestamp"u8 : "no layout fits"u8);
            }

            writer.Flush();
            sink.ReturnAll();
        });

        Assert.Equal(0, allocated);
    }

    [Fact]
    public async Task ThePipelineAddsUpTheContextsOfItsParserThreads()
    {
        var (data, lines) = TestData.NumberedLines(2 << 20, seed: 10, badEvery: 97);
        var options = new PipelineOptions { ChunkBytes = 4096, MaxRecordBytes = 4096, BatchRows = 100, Parallelism = 4, InFlightChunks = 6, InFlightBatches = 1000 };
        var sink = new CollectingBatchSink();
        var identity = new FileIdentity(1, 1, 1, 1, "web-01");

        var result = await new ParsePipeline(new PipelineBuffers(options)).RunAsync(new MemoryStream(data), new NumberedLineSource(), identity, sink, TestContext.Current.CancellationToken);

        Assert.Equal(lines / 97, result.Rejects);
        Assert.Equal(new Dictionary<string, long> { ["no leading number"] = result.Rejects }, result.RejectReasons);
        Assert.Equal(0, result.TimeFromFileRows);
        sink.ReturnAll();
    }

    [Fact]
    public async Task RowsDatedFromTheFileAreCountedOnlyWhenTheSourceReportsThem()
    {
        var data = Encoding.ASCII.GetBytes("one\ntwo\nthree\n");
        var options = new PipelineOptions { ChunkBytes = 4096, MaxRecordBytes = 4096, BatchRows = 100, Parallelism = 1, InFlightChunks = 3, InFlightBatches = 10 };
        var sink = new CollectingBatchSink();
        var identity = new FileIdentity(1, 1, 1, 1, "web-01");

        var result = await new ParsePipeline(new PipelineBuffers(options)).RunAsync(new MemoryStream(data), new FileTimeSource(), identity, sink, TestContext.Current.CancellationToken);

        Assert.Equal((3L, 2L), (result.Rows, result.TimeFromFileRows));
        Assert.Empty(result.RejectReasons);
        sink.ReturnAll();
    }

    /// <summary>Writes every line as a row and reports all but the first as dated from the file.</summary>
    private sealed class FileTimeSource : ILogSource
    {
        public SourceInfo Info { get; } = new("file-time", [], "lines without a time", 1, Stateful: true);

        public Framing Framing => Framing.Line;

        public FieldSchema Schema { get; } = new(1, [EventColumn.Raw]);

        public float Sniff(ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail, SniffContext ctx) => 0f;

        public void Parse(ReadOnlySequence<byte> framedChunk, ParseContext ctx, IBatchWriter batch)
        {
            foreach (var record in framedChunk.Records(Framing, ctx))
            {
                batch.AppendUInt64(EventColumn.FileOffset, (ulong)record.FileOffset);
                batch.AppendMessage(0, record.Bytes.Length);
                batch.AppendString(EventColumn.Raw, record.Bytes);
                batch.CommitRow();
                if (record.FileOffset > 0)
                {
                    ctx.CountTimeFromFile();
                }
            }
        }
    }
}
