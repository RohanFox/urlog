using Urlog.Core.Audit;
using Urlog.Core.Metadata;
using Urlog.Core.Pipeline;
using Microsoft.EntityFrameworkCore;

namespace Urlog.Metadata.Tests;

/// <summary>
/// The thresholds of the three flags a committed parse can carry, what the commit writes for them on the file
/// row, and what the audit row of a re-parse keeps.
/// </summary>
public sealed class ParseQualityTests
{
    private static readonly DateTime Now = new(2026, 3, 2, 9, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    // rows, rejects, not understood, rejects high
    [InlineData(0, 0, false, false)]
    [InlineData(100, 0, false, false)]
    [InlineData(100_000, 99, false, false)]     // under the least count, whatever the share
    [InlineData(100_000, 999, false, false)]    // 0.999 %
    [InlineData(1_000_000, 999, false, false)]  // under 1 % and under the count that needs no share
    [InlineData(1_000_000, 1000, false, true)]  // 0.1 %: a thousand rejected rows want a look whatever the share
    [InlineData(1_629_601, 15_719, false, true)] // 0.96 %
    [InlineData(1500, 1000, true, false)]       // the higher level still excludes it
    [InlineData(100_000, 1000, false, true)]    // 1 %
    [InlineData(10_000, 100, false, true)]      // 1 % and exactly the least count
    [InlineData(5000, 100, false, true)]
    [InlineData(1000, 499, false, true)]        // 49.9 %
    [InlineData(1000, 500, true, false)]        // 50 %: the higher level alone
    [InlineData(1000, 1000, true, false)]
    [InlineData(4, 2, true, false)]             // no least count for a file that was not understood
    [InlineData(150, 60, false, false)]         // 40 % of a short file, under the least count
    public void TheTwoRejectLevelsExcludeEachOther(long rows, long rejects, bool notUnderstood, bool rejectsHigh)
    {
        Assert.Equal((notUnderstood, rejectsHigh), (ParseQuality.NotUnderstood(rows, rejects), ParseQuality.RejectsHigh(rows, rejects)));
    }

    [Theory]
    [InlineData(100L, 50L, true)]
    [InlineData(100L, 49L, false)]
    [InlineData(1L, 1L, true)]       // no least count: one row dated from the file is the whole file
    [InlineData(100L, 0L, false)]
    [InlineData(0L, 0L, false)]
    [InlineData(100L, null, false)]  // a parse from before the count was kept says nothing
    public void TimeFromFileIsHalfTheRowsOrMore(long rows, long? fromFile, bool expected)
    {
        Assert.Equal(expected, ParseQuality.TimeFromFile(rows, fromFile));
    }

    [Fact]
    public void TheReasonsAreStoredInNameOrderAndReadBack()
    {
        var json = ParseQuality.ReasonsJson(new Dictionary<string, long> { ["no layout fits"] = 3_006_121, ["bad timestamp"] = 15_000 });

        Assert.Equal("{\"bad timestamp\":15000,\"no layout fits\":3006121}", json);
        Assert.Equal(["bad timestamp", "no layout fits"], ParseQuality.Reasons(json)!.Keys);
        Assert.Equal("{}", ParseQuality.ReasonsJson(new Dictionary<string, long>()));
        Assert.Empty(ParseQuality.Reasons("{}")!);
        Assert.Null(ParseQuality.Reasons(null));
        Assert.Null(ParseQuality.Reasons("[1]"));
        Assert.Null(ParseQuality.Reasons("{\"a\":\"b\"}"));
        Assert.Null(ParseQuality.Reasons("not json"));
    }

    [Fact]
    public async Task TheCommitKeepsTheCountsOnTheFileRowAndAReparseKeepsThemOnItsAuditRow()
    {
        await using var temp = await TempDb.CreateAsync();
        await using var db = temp.Open();
        var @case = await TempDb.AddCaseAsync(db, await TempDb.AddUserAsync(db));
        var file = (await FileOperations.AddAsync(db, temp.Store.Audit, new AuditActor("alice"), new EvidenceFile
        {
            CaseId = @case.Id,
            Sha256 = new string('b', 64),
            Size = 4096,
            OriginalName = "access.log",
            StoredPath = "access.log",
            Source = FileSource.Cli,
            Uploader = "alice",
            ReceivedAt = Now,
            Encoding = "utf8",
        }, Ct)).File;
        var end = InputEnd.Complete(4096, 4096);

        // A first parse: the counts are on the file row, and no audit row is written for it.
        await JobOperations.EnqueueAsync(db, file.Id, Now, Ct);
        var first = (await JobOperations.ClaimAsync(db, "w:1", Now, Ct))!.Job;
        var reasons = new Dictionary<string, long> { ["no layout fits"] = 980, ["bad timestamp"] = 20 };
        await JobOperations.CompleteAsync(db, temp.Store.Audit, first.Id, "w:1", new JobCounts(1, 1, 1000, 1000, 4096), new JobOutcome(end, RejectReasons: reasons, TimeFromFileRows: 0), Now, Ct);

        var parsed = await db.Files.AsNoTracking().SingleAsync(f => f.Id == file.Id, Ct);
        Assert.Equal((FileState.Parsed, 1000L, 1000L, "{\"bad timestamp\":20,\"no layout fits\":980}", (long?)0), (parsed.State, parsed.RowCount, parsed.RejectCount, parsed.RejectReasons, parsed.TimeFromFileRows));
        Assert.DoesNotContain(await db.Audit.AsNoTracking().Select(a => a.Action).ToListAsync(Ct), a => a == AuditActions.FileReparse);

        // A re-parse as text: nothing rejected, most rows dated from the file. Its audit row holds both counts.
        var again = await JobOperations.EnqueueAsync(db, file.Id, Now, Ct);
        await JobOperations.ClaimAsync(db, "w:1", Now, Ct);
        await JobOperations.CompleteAsync(db, temp.Store.Audit, again.Id, "w:1", new JobCounts(1, 1, 1000, 0, 4096), new JobOutcome(end, RejectReasons: new Dictionary<string, long>(), TimeFromFileRows: 700), Now, Ct);

        parsed = await db.Files.AsNoTracking().SingleAsync(f => f.Id == file.Id, Ct);
        Assert.Equal((0L, "{}", (long?)700), (parsed.RejectCount, parsed.RejectReasons, parsed.TimeFromFileRows));
        var row = await db.Audit.AsNoTracking().SingleAsync(a => a.Action == AuditActions.FileReparse, Ct);
        Assert.Contains("\"reject_reasons\":{}", row.DetailsJson, StringComparison.Ordinal);
        Assert.Contains("\"time_from_file_rows\":700", row.DetailsJson, StringComparison.Ordinal);

        // A third parse that rejects again: the reasons are in the row, by name and count, and nothing else of a line.
        var third = await JobOperations.EnqueueAsync(db, file.Id, Now, Ct);
        await JobOperations.ClaimAsync(db, "w:1", Now, Ct);
        await JobOperations.CompleteAsync(db, temp.Store.Audit, third.Id, "w:1", new JobCounts(1, 1, 1000, 1000, 4096), new JobOutcome(end, RejectReasons: reasons, TimeFromFileRows: 0), Now, Ct);
        var last = await db.Audit.AsNoTracking().Where(a => a.Action == AuditActions.FileReparse).OrderBy(a => a.Seq).LastAsync(Ct);
        Assert.Contains("\"reject_reasons\":{\"bad timestamp\":20,\"no layout fits\":980}", last.DetailsJson, StringComparison.Ordinal);
        Assert.Contains("\"rejects\":1000", last.DetailsJson, StringComparison.Ordinal);
        Assert.True((await AuditVerifier.VerifyAsync(temp.Path, Ct)).Ok);

        // A caller that counted neither leaves both empty: no statement, and no flag from it.
        var fourth = await JobOperations.EnqueueAsync(db, file.Id, Now, Ct);
        await JobOperations.ClaimAsync(db, "w:1", Now, Ct);
        await JobOperations.CompleteAsync(db, temp.Store.Audit, fourth.Id, "w:1", new JobCounts(1, 1, 10, 0, 4096), new JobOutcome(end), Now, Ct);
        parsed = await db.Files.AsNoTracking().SingleAsync(f => f.Id == file.Id, Ct);
        Assert.Equal((null, null), (parsed.RejectReasons, parsed.TimeFromFileRows));
        var bare = await db.Audit.AsNoTracking().Where(a => a.Action == AuditActions.FileReparse).OrderBy(a => a.Seq).LastAsync(Ct);
        Assert.DoesNotContain("reject_reasons", bare.DetailsJson, StringComparison.Ordinal);
        Assert.DoesNotContain("time_from_file_rows", bare.DetailsJson, StringComparison.Ordinal);
    }
}
