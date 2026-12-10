using Urlog.Core.Intake;
using Urlog.Core.Metadata;
using Urlog.Core.Sources;
using Urlog.Sources.Tests.Detection;
using Microsoft.EntityFrameworkCore;

namespace Urlog.Core.Tests;

/// <summary>
/// A zone offset as the runner and intake meet it. A file stored under a short offset is parsed with the offset
/// the text says. A file stored under a text that is no offset is parsed as it always was, and its job is done.
/// A new offset is stored in full, also on the members of an archive that was stored with a short one.
/// </summary>
public sealed class StoredZoneOffsetTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("+2", 7200)]
    [InlineData("+0200", 7200)]
    [InlineData("-5", -18000)]
    [InlineData("+530", 19800)]
    [InlineData("+2 ", 7200)]
    [InlineData("+02:00", 7200)]
    [InlineData("+15:00", 54000)]
    [InlineData("+02:00:30", 7230)]
    [InlineData("+1.02:00", 93600)]
    public async Task AParseReadsAStoredOffsetAsItSaysAndATextThatIsNoneAsBefore(string stored, int seconds)
    {
        TimeSpan? handed = null;
        await using var h = await RunnerHarness.CreateAsync();
        var @case = await h.AddCaseAsync("one");
        var (_, job, _) = await h.AddFileAsync(@case.Id, "1 a\n2 b\n"u8.ToArray(), "a.log", HookedSource.Id, timezone: stored);
        h.BeforeChunk = ctx => handed = ctx.TimeZoneHint;

        await h.Runner().RunAsync(Ct);

        var done = await h.JobAsync(job.Id);
        Assert.True(done.State == JobState.Done, $"{stored}: {done.State}, {done.Message}");
        Assert.Equal(TimeSpan.FromSeconds(seconds), handed);
    }

    [Theory]
    [InlineData("+15:00")]
    [InlineData("+2")]
    public async Task AFileOfASourceThatReadsTheZoneIsCommittedUnderAnyStoredOffset(string stored)
    {
        // Two times half a year apart: the check for a change of the zone's offset runs, and has nothing to find.
        var first = new DateTimeOffset(2026, 1, 15, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var last = new DateTimeOffset(2026, 7, 15, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        await using var h = await RunnerHarness.CreateAsync();
        var @case = await h.AddCaseAsync("one");
        var (file, job, _) = await h.AddFileAsync(@case.Id, System.Text.Encoding.ASCII.GetBytes($"{first} a\n{last} b\n"), "a.log", NaiveLineSource.Id, timezone: stored);

        await h.Runner().RunAsync(Ct);

        var done = await h.JobAsync(job.Id);
        Assert.True(done.State == JobState.Done, $"{stored}: {done.State}, {done.Message}");
        var record = await h.FileAsync(file.Id);
        Assert.Equal((FileState.Parsed, false), (record.State, record.SpansDst));
    }

    [Fact]
    public async Task IntakeStoresAnOffsetInFullAndRefusesThreeDigitsWithTheFormsToWrite()
    {
        await using var h = await RunnerHarness.CreateAsync();
        var @case = await h.AddCaseAsync("one");
        var shortForm = await h.Intake().AcceptAsync(Request(@case.Id, await h.WriteAsync("a.log", "1 a\n"u8.ToArray())) with { Timezone = "+2" }, Ct);
        var compact = await h.Intake().AcceptAsync(Request(@case.Id, await h.WriteAsync("b.log", "2 b\n"u8.ToArray())) with { Timezone = "-0930" }, Ct);
        var spaced = await h.Intake().AcceptAsync(Request(@case.Id, await h.WriteAsync("s.log", "5 e\n"u8.ToArray())) with { Timezone = " +3 " }, Ct);
        Assert.Equal(("+02:00", "-09:30", "+03:00"), (shortForm.File!.Timezone, compact.File!.Timezone, spaced.File!.Timezone));

        var path = await h.WriteAsync("c.log", "3 c\n"u8.ToArray());
        var three = await Assert.ThrowsAsync<IntakeRefusedException>(() => h.Intake().AcceptAsync(Request(@case.Id, path) with { Timezone = "+530" }, Ct));
        Assert.Contains("write +05:30 or +0530", three.Message, StringComparison.Ordinal);
        foreach (var text in new[] { "+15:00", "+02:00:30", "+1.02:00", "+99" })
        {
            var refused = await Assert.ThrowsAsync<IntakeRefusedException>(() => h.Intake().AcceptAsync(Request(@case.Id, path) with { Timezone = text }, Ct));
            Assert.Contains("unknown timezone", refused.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("+2", "+02:00")]
    [InlineData("+530", "+05:30")]
    [InlineData("+2 ", "+02:00")]
    public async Task TheMembersOfAnArchiveStoredWithAShortOffsetCarryTheFullOne(string stored, string full)
    {
        var archive = FixtureContainers.Tar(("web-01/var/log/messages", "1 a\n2 b\n"u8.ToArray()), ("web-01/var/log/secure", "3 c\n4 d\n"u8.ToArray()));
        await using var h = await RunnerHarness.CreateAsync();
        var @case = await h.AddCaseAsync("one");
        var arrived = await h.Intake().AcceptAsync(Request(@case.Id, await h.WriteAsync("collect.tar", archive)) with { Timezone = "+02:00" }, Ct);

        // As a record written before offsets were stored in full has it.
        await using (var db = h.Open())
        {
            await db.Files.Where(f => f.Id == arrived.File!.Id).ExecuteUpdateAsync(s => s.SetProperty(f => f.Timezone, stored), Ct);
        }

        await h.Runner().RunAsync(Ct);

        await using var read = h.Open();
        var members = await read.Files.AsNoTracking().Where(f => f.ParentFileId == arrived.File!.Id).ToListAsync(Ct);
        Assert.Equal(2, members.Count);
        Assert.All(members, m => Assert.Equal(full, m.Timezone));
        Assert.All(members, m => Assert.False(IntakeHints.WasMisread(m.Timezone)));
        Assert.Equal(stored, (await read.Files.AsNoTracking().SingleAsync(f => f.Id == arrived.File!.Id, Ct)).Timezone);
    }

    private static IntakeRequest Request(long caseId, string path) =>
        new() { CaseId = caseId, Path = path, Source = FileSource.Cli, Uploader = "alice" };
}
