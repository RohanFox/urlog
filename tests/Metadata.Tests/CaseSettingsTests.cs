using System.Buffers;
using System.Collections.Immutable;
using Urlog.Core.Audit;
using Urlog.Core.Detection;
using Urlog.Core.Metadata;
using Urlog.Core.Sources;
using Microsoft.EntityFrameworkCore;

namespace Urlog.Metadata.Tests;

/// <summary>
/// The changes a person makes to hosts, files and jobs after intake: each is one transaction with its audit row,
/// names the version it was made against, is refused outside an active case, and queues the parse it calls for
/// without ever putting a second job beside a running one.
/// </summary>
public sealed class CaseSettingsTests
{
    private static readonly DateTime Now = new(2026, 11, 18, 10, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Berlin = "Europe/Berlin";
    private const string Tokyo = "Asia/Tokyo";

    private static JobOutcome Whole => new(Urlog.Core.Pipeline.InputEnd.Complete(100, 100));

    /// <summary>The version the scene registers nginx at; the other sources are at 1.</summary>
    private const int NginxVersion = 3;

    [Fact]
    public async Task AHostChangeOnAFileQueuesItsReparseAndIsOnTheTrail()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var file = await scene.ParsedAsync(db, "a", "access.log", source: "nginx");
        var before = await db.Audit.CountAsync(Ct);

        var change = await FileSettingsOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, file.Id, 1, new FileEdit(Change.To<string?>("Web-02"), false, default, default), scene.Clock, Ct);

        Assert.True(change.Changed);
        Assert.Equal((JobKind.Reparse, JobState.Queued), (change.Job!.Kind, change.Job.State));
        Assert.Equal(new ReparseCost(1, file.Size), change.Cost);
        var stored = await db.Files.AsNoTracking().SingleAsync(f => f.Id == file.Id, Ct);
        var host = await db.Hosts.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(("web-02", (long?)host.Id, 2, false), (host.Name, stored.HostId, stored.SettingsVersion, stored.HostInferred));
        var rows = await db.Audit.AsNoTracking().OrderBy(a => a.Seq).Skip(before).ToListAsync(Ct);
        Assert.Equal([AuditActions.HostCreate, AuditActions.FileUpdate], rows.Select(r => r.Action).ToArray());
        Assert.Equal((AuditTargets.Case, (long?)scene.CaseId), (rows[0].TargetType, rows[0].TargetId));
        Assert.Equal((AuditTargets.File, (long?)file.Id), (rows[1].TargetType, rows[1].TargetId));
        Assert.Contains("\"host\":{\"from\":null,\"to\":\"web-02\"}", rows[1].DetailsJson, StringComparison.Ordinal);
        Assert.Contains($"\"job_id\":{change.Job.Id},", rows[1].DetailsJson, StringComparison.Ordinal);
        Assert.Contains($"\"reparse_bytes\":{file.Size},\"reparse_files\":1", rows[1].DetailsJson, StringComparison.Ordinal);

        // The same value again changes nothing and writes nothing.
        var again = await FileSettingsOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, file.Id, 2, new FileEdit(Change.To<string?>("web-02"), false, default, default), scene.Clock, Ct);
        Assert.False(again.Changed);
        Assert.Equal(before + 2, await db.Audit.CountAsync(Ct));
        Assert.True((await AuditVerifier.VerifyAsync(scene.Path, Ct)).Ok);
    }

    [Fact]
    public async Task ZoneAndYearReparseOnlyAFileWhoseSourceReadsThem()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var nginx = await scene.ParsedAsync(db, "a", "access.log", source: "nginx");
        var syslog = await scene.ParsedAsync(db, "b", "messages", source: "syslog");

        var offsetCarrying = await FileSettingsOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, nginx.Id, 1, new FileEdit(default, false, Change.To<string?>(Berlin), default), scene.Clock, Ct);
        Assert.True(offsetCarrying.Changed);
        Assert.Null(offsetCarrying.Job);
        Assert.Equal(2, (await db.Files.AsNoTracking().SingleAsync(f => f.Id == nginx.Id, Ct)).SettingsVersion);

        var naive = await FileSettingsOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, syslog.Id, 1, new FileEdit(default, false, Change.To<string?>(Berlin), Change.To<int?>(2025)), scene.Clock, Ct);
        Assert.NotNull(naive.Job);
        var stored = await db.Files.AsNoTracking().SingleAsync(f => f.Id == syslog.Id, Ct);
        Assert.Equal((Berlin, (int?)2025, true, false), (stored.Timezone, stored.YearHint, stored.YearGiven, stored.YearAssumed));

        await Assert.ThrowsAsync<ArgumentException>(() => FileSettingsOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, syslog.Id, 2, new FileEdit(default, false, Change.To<string?>("Mars/Olympus"), default), scene.Clock, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => FileSettingsOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, syslog.Id, 2, new FileEdit(default, false, default, Change.To<int?>(1492)), scene.Clock, Ct));
    }

    [Fact]
    public async Task AWriteThatNamesAnOlderVersionIsRefusedAndChangesNothing()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var file = await scene.ParsedAsync(db, "a", "access.log", source: "nginx");
        await FileSettingsOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, file.Id, 1, new FileEdit(Change.To<string?>("web-01"), false, default, default), scene.Clock, Ct);
        var dump = await scene.DumpAsync();

        var stale = await Assert.ThrowsAsync<StaleWriteException>(() => FileSettingsOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, file.Id, 1, new FileEdit(Change.To<string?>("web-09"), false, default, default), scene.Clock, Ct));
        Assert.Equal("2", stale.Current);
        await Assert.ThrowsAsync<StaleWriteException>(() => FileSettingsOperations.OverrideAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, file.Id, 1, "syslog", null, scene.Clock, Ct));
        var host = await db.Hosts.AsNoTracking().SingleAsync(Ct);
        await Assert.ThrowsAsync<StaleWriteException>(() => HostOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, host.Id, 7, new HostEdit(Change.To("web-x"), default, default), true, scene.Clock, Ct));
        await Assert.ThrowsAsync<RecordNotFoundException>(() => FileSettingsOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, 4242, 1, new FileEdit(default, true, default, default), scene.Clock, Ct));
        Assert.Equal(dump, await scene.DumpAsync());
    }

    [Fact]
    public async Task AnOverrideLeavesTheDetectionRecordAsItIsAndIsOnTheTrail()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var file = await scene.ParsedAsync(db, "a", "access.log", source: "generic", detection: """{"detector_version":1,"registered_sources":["generic","nginx","syslog"],"kind":"log","source":"generic"}""");
        var options = new Dictionary<string, string> { ["nginx.log_format"] = "$remote_addr [$time_local] \"$request\"" };

        var change = await FileSettingsOperations.OverrideAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, file.Id, 1, "NGINX", options, scene.Clock, Ct);

        var stored = await db.Files.AsNoTracking().SingleAsync(f => f.Id == file.Id, Ct);
        Assert.Equal(("nginx", 2), (stored.OverrideSource, stored.SettingsVersion));
        Assert.Equal(options, SourceOptionSet.Parse(stored.OverrideOptions));
        Assert.Equal((file.DetectedKind, file.DetectedSource, file.DetectedConfidence, file.DetectedLayout, file.Detection), (stored.DetectedKind, stored.DetectedSource, stored.DetectedConfidence, stored.DetectedLayout, stored.Detection));
        Assert.Equal(JobKind.Reparse, change.Job!.Kind);
        var row = await db.Audit.AsNoTracking().OrderBy(a => a.Seq).LastAsync(Ct);
        Assert.Equal(AuditActions.FileOverride, row.Action);
        Assert.Contains("\"from\":{\"options\":null,\"source\":null}", row.DetailsJson, StringComparison.Ordinal);
        Assert.Contains("\"source\":\"nginx\"", row.DetailsJson, StringComparison.Ordinal);
        Assert.Contains("\"detected_source\":\"generic\"", row.DetailsJson, StringComparison.Ordinal);

        // Unchanged: no row. Cleared: a row, and the file is parsed by what the detector chose again.
        var count = await db.Audit.CountAsync(Ct);
        Assert.False((await FileSettingsOperations.OverrideAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, file.Id, 2, "nginx", options, scene.Clock, Ct)).Changed);
        Assert.Equal(count, await db.Audit.CountAsync(Ct));
        var cleared = await FileSettingsOperations.OverrideAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, file.Id, 2, null, null, scene.Clock, Ct);
        Assert.True(cleared.Changed);
        Assert.Null((await db.Files.AsNoTracking().SingleAsync(f => f.Id == file.Id, Ct)).OverrideSource);

        await Assert.ThrowsAsync<ArgumentException>(() => FileSettingsOperations.OverrideAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, file.Id, 3, "dovecot", null, scene.Clock, Ct));
        var bad = await Assert.ThrowsAsync<ArgumentException>(() => FileSettingsOperations.OverrideAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, file.Id, 3, "nginx", new Dictionary<string, string> { ["nginx.log_format"] = "bad" }, scene.Clock, Ct));
        Assert.Contains("nginx.log_format", bad.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOverrideMakesAnArtifactALogAndAFileThatIsNeverParsedTakesNone()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var artifact = await scene.AddAsync(db, "pdf-like", "notes.txt", f =>
        {
            f.DetectedKind = FileKind.Artifact;
            f.State = FileState.Artifact;
        });
        var quarantined = await scene.AddAsync(db, "q", "q.log", f => f.State = FileState.Quarantined);
        var container = await scene.AddAsync(db, "zip", "bundle.zip", f => f.DetectedKind = FileKind.Container);

        var change = await FileSettingsOperations.OverrideAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, artifact.Id, 1, "generic", null, scene.Clock, Ct);
        Assert.Equal(JobKind.Parse, change.Job!.Kind);
        var stored = await db.Files.AsNoTracking().SingleAsync(f => f.Id == artifact.Id, Ct);
        Assert.Equal((FileState.Received, FileKind.Artifact), (stored.State, stored.DetectedKind!.Value));

        var clear = await Assert.ThrowsAsync<SettingsRefusedException>(() => FileSettingsOperations.OverrideAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, artifact.Id, 2, null, null, scene.Clock, Ct));
        Assert.Contains("name one", clear.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<SettingsRefusedException>(() => FileSettingsOperations.OverrideAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, quarantined.Id, 1, "nginx", null, scene.Clock, Ct));
        await Assert.ThrowsAsync<SettingsRefusedException>(() => FileSettingsOperations.OverrideAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, container.Id, 1, "nginx", null, scene.Clock, Ct));
    }

    [Fact]
    public async Task AChangeWhileTheFileIsParsingIsFollowedByAnotherParseWhenThatJobEnds()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var file = await scene.AddAsync(db, "a", "access.log", f => f.DetectedSource = "nginx", queue: true);
        var running = (await JobOperations.ClaimAsync(db, "w:1", Now, Ct))!.Job;
        Assert.Equal(1, running.SettingsVersion);

        var change = await FileSettingsOperations.OverrideAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, file.Id, 1, "syslog", null, scene.Clock, Ct);
        Assert.Null(change.Job);
        Assert.Equal(new ReparseCost(1, file.Size), change.Cost);
        Assert.Equal(1, await db.Jobs.CountAsync(Ct));

        await JobOperations.CompleteAsync(db, scene.Audit, running.Id, "w:1", new JobCounts(1, 1, 10, 0, 100), Whole, Now, Ct);
        var jobs = await db.Jobs.AsNoTracking().OrderBy(j => j.Id).ToListAsync(Ct);
        Assert.Equal([(JobKind.Parse, JobState.Done), (JobKind.Reparse, JobState.Queued)], jobs.Select(j => (j.Kind, j.State)).ToArray());
        var afterFirst = await db.Files.AsNoTracking().SingleAsync(f => f.Id == file.Id, Ct);
        Assert.Equal(((int?)1, 2), (afterFirst.ParsedSettingsVersion, afterFirst.SettingsVersion));

        // The follow-up reads the settings as they are now and is the last one.
        var second = (await JobOperations.ClaimAsync(db, "w:1", Now, Ct))!.Job;
        Assert.Equal(2, second.SettingsVersion);
        await JobOperations.CompleteAsync(db, scene.Audit, second.Id, "w:1", new JobCounts(1, 1, 10, 0, 100), Whole, Now, Ct);
        Assert.Equal(2, await db.Jobs.CountAsync(Ct));
        Assert.Equal(2, (await db.Files.AsNoTracking().SingleAsync(f => f.Id == file.Id, Ct)).ParsedSettingsVersion);
    }

    [Fact]
    public async Task AJobThatFailsUnderOldSettingsIsFollowedTooAndAWaitingJobNeedsNoSecondOne()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var file = await scene.AddAsync(db, "a", "access.log", f => f.DetectedSource = "nginx", queue: true);

        // Waiting: the job reads the settings when it is claimed.
        var waiting = await FileSettingsOperations.OverrideAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, file.Id, 1, "syslog", null, scene.Clock, Ct);
        Assert.Null(waiting.Job);
        Assert.Equal(ReparseCost.None, waiting.Cost);

        var running = (await JobOperations.ClaimAsync(db, "w:1", Now, Ct))!.Job;
        await FileSettingsOperations.OverrideAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, file.Id, 2, "generic", null, scene.Clock, Ct);
        await JobOperations.FailAsync(db, running.Id, "w:1", "bad timestamp on every line", Now, Ct);
        var jobs = await db.Jobs.AsNoTracking().OrderBy(j => j.Id).ToListAsync(Ct);
        Assert.Equal([(JobKind.Parse, JobState.Failed), (JobKind.Parse, JobState.Queued)], jobs.Select(j => (j.Kind, j.State)).ToArray());

        // A failure under the current settings is not repeated.
        var again = (await JobOperations.ClaimAsync(db, "w:1", Now, Ct))!.Job;
        await JobOperations.FailAsync(db, again.Id, "w:1", "still bad", Now, Ct);
        Assert.Equal(2, await db.Jobs.CountAsync(Ct));
    }

    [Fact]
    public async Task NothingOfACaseThatIsNotActiveChangesButAHeldJobCanBeCancelled()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var file = await scene.ParsedAsync(db, "a", "access.log", source: "nginx");
        var held = await scene.AddAsync(db, "b", "b.log", queue: true);
        var host = await HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "web-01", null, null, scene.Clock, Ct);
        var other = await HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "web-02", null, null, scene.Clock, Ct);
        await LifecycleOperations.CloseAsync(db, scene.Audit, scene.Alice, scene.CaseId, Now, Ct);
        var dump = await scene.DumpAsync();

        var refused = await Assert.ThrowsAsync<CaseFrozenException>(() => FileSettingsOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, file.Id, 1, new FileEdit(Change.To<string?>("web-01"), false, default, default), scene.Clock, Ct));
        Assert.Contains("is closed", refused.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<CaseFrozenException>(() => FileSettingsOperations.OverrideAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, file.Id, 1, "syslog", null, scene.Clock, Ct));
        await Assert.ThrowsAsync<CaseFrozenException>(() => FileSettingsOperations.AssignHostAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, new FileSelection { Pattern = "*.log" }, "web-01", false, null, scene.Clock, Ct));
        await Assert.ThrowsAsync<CaseFrozenException>(() => FileSettingsOperations.BulkOverrideAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, new FileSelection { Extension = "log" }, "syslog", null, false, null, scene.Clock, Ct));
        await Assert.ThrowsAsync<CaseFrozenException>(() => FileSettingsOperations.RedetectAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, new FileSelection { StaleDetection = true }, false, null, scene.Clock, Ct));
        await Assert.ThrowsAsync<CaseFrozenException>(() => HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "web-03", null, null, scene.Clock, Ct));
        await Assert.ThrowsAsync<CaseFrozenException>(() => HostOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, host.Id, 1, new HostEdit(default, Change.To(Berlin), default), true, scene.Clock, Ct));
        await Assert.ThrowsAsync<CaseFrozenException>(() => HostOperations.MergeAsync(db, scene.Audit, scene.Alice, scene.CaseId, host.Id, 1, other.Id, scene.Clock, Ct));
        var heldJob = await db.Jobs.AsNoTracking().SingleAsync(j => j.FileId == held.Id, Ct);
        var failed = await db.Jobs.AsNoTracking().FirstAsync(j => j.FileId == file.Id, Ct);
        await Assert.ThrowsAsync<CaseFrozenException>(() => JobOperations.RetryAsync(db, scene.Audit, scene.Alice, scene.CaseId, failed.Id, scene.Clock, Ct));
        Assert.Equal(dump, await scene.DumpAsync());

        var cancelled = await JobOperations.CancelAsync(db, scene.Audit, scene.Alice, scene.CaseId, heldJob.Id, scene.Clock, Ct);
        Assert.Equal(JobState.Cancelled, cancelled.State);
        var row = await db.Audit.AsNoTracking().OrderBy(a => a.Seq).LastAsync(Ct);
        Assert.Equal((AuditActions.JobCancelled, AuditTargets.File, (long?)held.Id, "alice"), (row.Action, row.TargetType, row.TargetId, row.Actor));
    }

    [Fact]
    public async Task AFailedAuditAppendLeavesNoChangeAndNoJob()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var file = await scene.ParsedAsync(db, "a", "web-02/access.log", source: "nginx");
        var queued = await scene.AddAsync(db, "b", "b.log", queue: true);
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.FileId == queued.Id, Ct);
        var host = await HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "web-01", null, null, scene.Clock, Ct);
        var other = await HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "web-09", null, null, scene.Clock, Ct);
        await FileSettingsOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, queued.Id, 1, new FileEdit(Change.To<string?>("web-01"), false, default, default), scene.Clock, Ct);
        var preview = await FileSettingsOperations.AssignHostAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, new FileSelection { Pattern = "web-02/*" }, "web-02", false, null, scene.Clock, Ct);
        var bulk = await FileSettingsOperations.BulkOverrideAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, new FileSelection { Extension = "log" }, "syslog", null, false, null, scene.Clock, Ct);
        Assert.Equal(2, bulk.Changed);
        var dump = await scene.DumpAsync();
        var failing = new ThrowingWriter(scene.Audit);

        Func<Task>[] attempts =
        [
            () => FileSettingsOperations.UpdateAsync(db, failing, scene.Alice, scene.Rules, scene.CaseId, file.Id, 1, new FileEdit(Change.To<string?>("web-01"), false, default, default), scene.Clock, Ct),
            () => FileSettingsOperations.UpdateAsync(db, failing, scene.Alice, scene.Rules, scene.CaseId, file.Id, 1, new FileEdit(Change.To<string?>("brand-new"), false, default, default), scene.Clock, Ct),
            () => FileSettingsOperations.OverrideAsync(db, failing, scene.Alice, scene.Rules, scene.CaseId, file.Id, 1, "syslog", null, scene.Clock, Ct),
            () => FileSettingsOperations.AssignHostAsync(db, failing, scene.Alice, scene.Rules, scene.CaseId, new FileSelection { Pattern = "web-02/*" }, "web-02", true, preview.Digest, scene.Clock, Ct),
            () => FileSettingsOperations.BulkOverrideAsync(db, failing, scene.Alice, scene.Rules, scene.CaseId, new FileSelection { Extension = "log" }, "syslog", null, true, bulk.Digest, scene.Clock, Ct),
            () => HostOperations.CreateAsync(db, failing, scene.Alice, scene.Rules, scene.CaseId, "web-03", null, null, scene.Clock, Ct),
            () => HostOperations.UpdateAsync(db, failing, scene.Alice, scene.Rules, scene.CaseId, host.Id, 1, new HostEdit(Change.To("web-1"), default, default), true, scene.Clock, Ct),
            () => HostOperations.MergeAsync(db, failing, scene.Alice, scene.CaseId, host.Id, 1, other.Id, scene.Clock, Ct),
            () => JobOperations.CancelAsync(db, failing, scene.Alice, scene.CaseId, job.Id, scene.Clock, Ct),
            () => FileSettingsOperations.ReparseAsync(db, failing, scene.Alice, scene.Rules, scene.CaseId, file.Id, 1, scene.Clock, Ct),
        ];
        foreach (var attempt in attempts)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(attempt);
            Assert.Equal(dump, await scene.DumpAsync());
        }

        Assert.True((await AuditVerifier.VerifyAsync(scene.Path, Ct)).Ok);
    }

    [Fact]
    public async Task AParseAgainQueuesOneJobChangesNoSettingAndIsOnTheTrail()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var file = await scene.ParsedAsync(db, "a", "access.log", source: "nginx", version: 2, edit: f =>
        {
            f.Timezone = Berlin;
            f.YearHint = 2025;
            f.YearGiven = true;
        });
        var waiting = await scene.AddAsync(db, "b", "b.log", f =>
        {
            f.DetectedKind = FileKind.Log;
            f.DetectedSource = "syslog";
        });
        var before = await db.Audit.CountAsync(Ct);

        var change = await FileSettingsOperations.ReparseAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, file.Id, 1, scene.Clock, Ct);

        Assert.False(change.Changed);
        Assert.Equal((JobKind.Reparse, JobState.Queued, file.Id), (change.Job!.Kind, change.Job.State, change.Job.FileId));
        Assert.Equal(new ReparseCost(1, file.Size), change.Cost);
        var stored = await db.Files.AsNoTracking().SingleAsync(f => f.Id == file.Id, Ct);
        Assert.Equal(
            (file.HostId, file.Timezone, file.YearHint, file.YearGiven, file.OverrideSource, file.OverrideOptions, file.SettingsVersion, file.ParsedSettingsVersion, file.ParseGeneration, file.State, file.ParsedSource, file.ParsedSourceVersion),
            (stored.HostId, stored.Timezone, stored.YearHint, stored.YearGiven, stored.OverrideSource, stored.OverrideOptions, stored.SettingsVersion, stored.ParsedSettingsVersion, stored.ParseGeneration, stored.State, stored.ParsedSource, stored.ParsedSourceVersion));
        Assert.Equal(1, await db.Jobs.CountAsync(j => j.FileId == file.Id && j.State == JobState.Queued, Ct));
        var row = Assert.Single(await db.Audit.AsNoTracking().OrderBy(a => a.Seq).Skip(before).ToListAsync(Ct));
        Assert.Equal((AuditActions.FileReparseRequest, AuditTargets.File, (long?)file.Id, "alice"), (row.Action, row.TargetType, row.TargetId, row.Actor));
        using (var details = System.Text.Json.JsonDocument.Parse(row.DetailsJson))
        {
            var d = details.RootElement;
            Assert.Equal((change.Job.Id, "reparse", file.ParseGeneration, 1), (d.GetProperty("job_id").GetInt64(), d.GetProperty("kind").GetString(), d.GetProperty("generation").GetInt32(), d.GetProperty("settings_version").GetInt32()));
            Assert.Equal(("nginx", 2, "nginx", NginxVersion), (d.GetProperty("parsed_source").GetString(), d.GetProperty("parsed_source_version").GetInt32(), d.GetProperty("source").GetString(), d.GetProperty("source_version").GetInt32()));
            Assert.Equal((1, file.Size), (d.GetProperty("reparse_files").GetInt32(), d.GetProperty("reparse_bytes").GetInt64()));
            Assert.Equal((file.Sha256, "access.log", file.Size), (d.GetProperty("sha256").GetString(), d.GetProperty("original_name").GetString(), d.GetProperty("size").GetInt64()));
            Assert.True(d.TryGetProperty("case_name", out _));
        }

        // The version did not move, so a second request from the same view is told of the job the first queued.
        var dump = await scene.DumpAsync();
        var second = await Assert.ThrowsAsync<SettingsRefusedException>(() => FileSettingsOperations.ReparseAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, file.Id, 1, scene.Clock, Ct));
        Assert.Contains($"job {change.Job.Id} of it is queued", second.Message, StringComparison.Ordinal);
        Assert.Equal(dump, await scene.DumpAsync());

        // A file that waits for its first parse and has no job gets a parse; nothing was written of it before.
        var first = await FileSettingsOperations.ReparseAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, waiting.Id, 1, scene.Clock, Ct);
        Assert.Equal(JobKind.Parse, first.Job!.Kind);
        var firstRow = await db.Audit.AsNoTracking().OrderBy(a => a.Seq).LastAsync(Ct);
        Assert.Contains("\"generation\":null", firstRow.DetailsJson, StringComparison.Ordinal);
        Assert.Contains("\"parsed_source\":null,\"parsed_source_version\":null", firstRow.DetailsJson, StringComparison.Ordinal);
        Assert.Contains("\"source\":\"syslog\",\"source_version\":1", firstRow.DetailsJson, StringComparison.Ordinal);
        Assert.True((await AuditVerifier.VerifyAsync(scene.Path, Ct)).Ok);
    }

    [Fact]
    public async Task AParseAgainThatIsRefusedQueuesNothingAndWritesNothing()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var parsed = await scene.ParsedAsync(db, "a", "access.log", source: "nginx", version: 2);
        var quarantined = await scene.AddAsync(db, "q", "q.log", f => f.State = FileState.Quarantined);
        var artifact = await scene.AddAsync(db, "p", "report.pdf", f =>
        {
            f.DetectedKind = FileKind.Artifact;
            f.State = FileState.Artifact;
        });
        var archive = await scene.AddAsync(db, "z", "logs.zip", f => f.DetectedKind = FileKind.Container);
        var failing = await scene.AddAsync(db, "f", "f.log", queue: true);
        var failedJob = (await JobOperations.ClaimAsync(db, "w:1", Now, Ct))!.Job;
        await JobOperations.FailAsync(db, failedJob.Id, "w:1", "bad timestamp on every line", Now, Ct);
        var running = await scene.AddAsync(db, "r", "r.log", queue: true);
        var runningJob = (await JobOperations.ClaimAsync(db, "w:1", Now, Ct))!.Job;
        db.ChangeTracker.Clear();
        var dump = await scene.DumpAsync();

        Task<FileChange> Ask(long fileId, int version = 1) => FileSettingsOperations.ReparseAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, fileId, version, scene.Clock, Ct);

        Assert.Equal($"file {quarantined.Id}: it is quarantined and is never parsed", (await Assert.ThrowsAsync<SettingsRefusedException>(() => Ask(quarantined.Id))).Message);
        Assert.Contains("is parsed only by a source that is named", (await Assert.ThrowsAsync<SettingsRefusedException>(() => Ask(artifact.Id))).Message, StringComparison.Ordinal);
        Assert.Contains("it is an archive", (await Assert.ThrowsAsync<SettingsRefusedException>(() => Ask(archive.Id))).Message, StringComparison.Ordinal);
        Assert.Equal($"file {running.Id}: job {runningJob.Id} of it is parsing; a second parse is not queued beside it", (await Assert.ThrowsAsync<SettingsRefusedException>(() => Ask(running.Id))).Message);
        // A failed parse is run again through its job, which is another row on the trail.
        Assert.Equal($"file {failing.Id}: its last parse failed (job {failedJob.Id}); run job {failedJob.Id} again", (await Assert.ThrowsAsync<SettingsRefusedException>(() => Ask(failing.Id))).Message);
        Assert.Equal("1", (await Assert.ThrowsAsync<StaleWriteException>(() => Ask(parsed.Id, 4))).Current);
        await Assert.ThrowsAsync<RecordNotFoundException>(() => Ask(4242));
        Assert.Equal(dump, await scene.DumpAsync());

        // A case closes only with nothing running.
        await JobOperations.FailAsync(db, runningJob.Id, "w:1", "stopped", Now, Ct);
        await LifecycleOperations.CloseAsync(db, scene.Audit, scene.Alice, scene.CaseId, Now, Ct);
        dump = await scene.DumpAsync();
        Assert.Contains("is closed", (await Assert.ThrowsAsync<CaseFrozenException>(() => Ask(parsed.Id))).Message, StringComparison.Ordinal);
        Assert.Equal(dump, await scene.DumpAsync());
    }

    [Fact]
    public async Task TheCommitRecordsWhatWroteTheGenerationAndAnOlderVersionIsFlaggedUntilTheFileIsParsedAgain()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var old = await scene.ParsedAsync(db, "a", "access.log", source: "nginx", version: 2);
        var current = await scene.ParsedAsync(db, "b", "b.log", source: "nginx", version: NginxVersion);
        var unrecorded = await scene.ParsedAsync(db, "c", "c.log", source: "nginx");

        Assert.Equal(("nginx", (int?)2), (old.ParsedSource, old.ParsedSourceVersion));
        Assert.Equal(("nginx", (int?)2), await db.Jobs.AsNoTracking().Where(j => j.FileId == old.Id).Select(j => new ValueTuple<string?, int?>(j.Source, j.SourceVersion)).SingleAsync(Ct));
        Assert.True(scene.Rules.ParserOutdated(old));
        Assert.False(scene.Rules.ParserOutdated(current));
        // A parse from before the two were recorded says nothing of its version, and is not called older.
        Assert.Equal((null, null), (unrecorded.ParsedSource, unrecorded.ParsedSourceVersion));
        Assert.False(scene.Rules.ParserOutdated(unrecorded));
        Assert.Equal(1, (await CaseOverview.ReadAsync(db, scene.CaseId, scene.Rules, Ct)).Flags[CaseOverview.ParserOutdatedFlag]);
        Assert.Contains(CaseOverview.ParserOutdatedFlag, CaseOverview.FlagNames);

        var asked = await FileSettingsOperations.ReparseAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, old.Id, 1, scene.Clock, Ct);
        // Still the older rows until the new parse commits.
        Assert.Equal(1, (await CaseOverview.ReadAsync(db, scene.CaseId, scene.Rules, Ct)).Flags[CaseOverview.ParserOutdatedFlag]);
        var claimed = (await JobOperations.ClaimAsync(db, "w:1", Now, Ct))!;
        Assert.Equal(asked.Job!.Id, claimed.Job.Id);
        await JobOperations.CompleteAsync(db, scene.Audit, claimed.Job.Id, "w:1", new JobCounts(1, 1, 10, 0, old.Size), Whole with { Source = "nginx", SourceVersion = NginxVersion }, Now, Ct);
        db.ChangeTracker.Clear();

        var stored = await db.Files.AsNoTracking().SingleAsync(f => f.Id == old.Id, Ct);
        Assert.Equal(("nginx", (int?)NginxVersion, 2, 1, (int?)1), (stored.ParsedSource, stored.ParsedSourceVersion, stored.ParseGeneration, stored.SettingsVersion, stored.ParsedSettingsVersion));
        Assert.False(scene.Rules.ParserOutdated(stored));
        Assert.Equal(0, (await CaseOverview.ReadAsync(db, scene.CaseId, scene.Rules, Ct)).Flags[CaseOverview.ParserOutdatedFlag]);
        // Each generation keeps what wrote it.
        Assert.Equal([(1, (int?)2), (2, (int?)NginxVersion)], (await db.Jobs.AsNoTracking().Where(j => j.FileId == old.Id).OrderBy(j => j.Id).ToListAsync(Ct)).Select(j => (j.Generation, j.SourceVersion)).ToArray());
        var commit = await db.Audit.AsNoTracking().OrderBy(a => a.Seq).LastAsync(Ct);
        Assert.Equal((AuditActions.FileReparse, AuditActions.SystemActor), (commit.Action, commit.Actor));
        Assert.Contains("\"from_source\":\"nginx\",\"from_source_version\":2", commit.DetailsJson, StringComparison.Ordinal);
        Assert.Contains($"\"source\":\"nginx\",\"source_version\":{NginxVersion}", commit.DetailsJson, StringComparison.Ordinal);
        Assert.True((await AuditVerifier.VerifyAsync(scene.Path, Ct)).Ok);
    }

    [Fact]
    public async Task ABulkHostAssignmentSaysWhatItCostsFirstAndIsOneRowWhenItIsMade()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var files = new List<EvidenceFile>();
        for (var i = 0; i < 10; i++)
        {
            files.Add(await scene.ParsedAsync(db, "w" + i, "access.log." + i, source: "nginx", archivePath: $"bundle.zip!web-02/nginx/access.log.{i}"));
        }

        var elsewhere = await scene.ParsedAsync(db, "x", "access.log", source: "nginx", archivePath: "bundle.zip!web-01/nginx/access.log");
        var selection = new FileSelection { Pattern = "bundle.zip!web-02/**" };
        var dump = await scene.DumpAsync();

        var preview = await FileSettingsOperations.AssignHostAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, selection, "web-02", false, null, scene.Clock, Ct);
        Assert.Equal((false, 10, 10, 0), (preview.Applied, preview.Matched, preview.Changed, preview.Jobs));
        Assert.Equal(new ReparseCost(10, files.Sum(f => f.Size)), preview.Cost);
        Assert.Equal(dump, await scene.DumpAsync());

        // Confirmed against another selection than the one that was shown: refused.
        await Assert.ThrowsAsync<StaleWriteException>(() => FileSettingsOperations.AssignHostAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, selection, "web-02", true, new string('0', 64), scene.Clock, Ct));
        Assert.Equal(dump, await scene.DumpAsync());

        var before = await db.Audit.CountAsync(Ct);
        var made = await FileSettingsOperations.AssignHostAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, selection, "web-02", true, preview.Digest, scene.Clock, Ct);
        Assert.Equal((true, 10, 10, 10), (made.Applied, made.Matched, made.Changed, made.Jobs));
        var host = await db.Hosts.AsNoTracking().SingleAsync(h => h.Name == "web-02", Ct);
        Assert.Equal(10, await db.Files.CountAsync(f => f.HostId == host.Id, Ct));
        Assert.Null((await db.Files.AsNoTracking().SingleAsync(f => f.Id == elsewhere.Id, Ct)).HostId);
        var rows = await db.Audit.AsNoTracking().OrderBy(a => a.Seq).Skip(before).ToListAsync(Ct);
        Assert.Equal([AuditActions.HostCreate, AuditActions.FileBulkHost], rows.Select(r => r.Action).ToArray());
        Assert.Equal((AuditTargets.Case, (long?)scene.CaseId), (rows[1].TargetType, rows[1].TargetId));
        foreach (var file in files)
        {
            Assert.Contains($"{{\"id\":{file.Id},\"sha256\":\"{file.Sha256}\"}}", rows[1].DetailsJson, StringComparison.Ordinal);
        }

        Assert.Contains($"\"count\":10,\"digest\":\"{preview.Digest}\"", rows[1].DetailsJson, StringComparison.Ordinal);
        Assert.Contains($"\"reparse_bytes\":{files.Sum(f => f.Size)},\"reparse_files\":10", rows[1].DetailsJson, StringComparison.Ordinal);

        // The same call again: every file is where it should be, nothing is written.
        var again = await FileSettingsOperations.AssignHostAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, selection, "web-02", false, null, scene.Clock, Ct);
        Assert.Equal((0, 10), (again.Changed, again.Skipped["unchanged"]));
        Assert.NotEqual(preview.Digest, again.Digest);
    }

    [Fact]
    public async Task ABulkCallTouchesAtMostAThousandFilesAndALargerSelectionIsWalked()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        for (var i = 0; i < FileSettingsOperations.BulkLimit + 5; i++)
        {
            db.Files.Add(Scene.NewFile(scene.CaseId, "m" + i, $"big.zip!web-07/app/{i}.log"));
        }

        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        var selection = new FileSelection { Pattern = "big.zip!web-07/**" };

        var tooMany = await Assert.ThrowsAsync<SelectionTooLargeException>(() => FileSettingsOperations.AssignHostAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, selection, "web-07", false, null, scene.Clock, Ct));
        Assert.Equal(FileSettingsOperations.BulkLimit + 5, tooMany.Matched);
        await Assert.ThrowsAsync<ArgumentException>(() => FileSettingsOperations.AssignHostAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, selection with { Limit = 1001, Paged = true }, "web-07", false, null, scene.Clock, Ct));

        var first = await FileSettingsOperations.AssignHostAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, selection with { Paged = true }, "web-07", false, null, scene.Clock, Ct);
        Assert.Equal(FileSettingsOperations.BulkLimit, first.Matched);
        Assert.NotNull(first.NextAfterId);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var made = await FileSettingsOperations.AssignHostAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, selection with { Paged = true }, "web-07", true, first.Digest, scene.Clock, Ct);
        await Timing.RecordAsync(TestContext.Current.TestOutputHelper!, $"bulk host assignment of {made.Changed} files with {made.Jobs} jobs, one transaction: {clock.ElapsedMilliseconds} ms");
        Assert.Equal((FileSettingsOperations.BulkLimit, FileSettingsOperations.BulkLimit), (made.Changed, made.Jobs));
        var rest = await FileSettingsOperations.AssignHostAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, selection with { Paged = true, AfterId = made.NextAfterId!.Value }, "web-07", false, null, scene.Clock, Ct);
        Assert.Equal((5, (long?)null), (rest.Matched, rest.NextAfterId));
        var row = await db.Audit.AsNoTracking().OrderBy(a => a.Seq).LastAsync(Ct);
        Assert.InRange(row.DetailsJson.Length, 80_000, 110_000);
    }

    [Fact]
    public async Task ABulkOverrideTakesFilesByExtensionAndDetectorResultAndCountsWhatItLeaves()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var a = await scene.ParsedAsync(db, "a", "access.log.3.gz", source: "generic");
        var b = await scene.ParsedAsync(db, "b", "access.log", source: "generic");
        var named = await scene.ParsedAsync(db, "c", "other.log", source: "nginx");
        var text = await scene.ParsedAsync(db, "d", "notes.txt", source: "generic");
        var quarantined = await scene.AddAsync(db, "e", "broken.log", f =>
        {
            f.DetectedSource = "generic";
            f.State = FileState.Quarantined;
        });
        var options = new Dictionary<string, string> { ["nginx.log_format"] = "combined" };
        var selection = new FileSelection { Extension = ".LOG", DetectedSource = "generic" };

        var preview = await FileSettingsOperations.BulkOverrideAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, selection, "nginx", options, false, null, scene.Clock, Ct);
        Assert.Equal((3, 2, 1), (preview.Matched, preview.Changed, preview.Skipped["quarantined"]));
        var made = await FileSettingsOperations.BulkOverrideAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, selection, "nginx", options, true, preview.Digest, scene.Clock, Ct);
        Assert.Equal((true, 2, 2), (made.Applied, made.Changed, made.Jobs));
        Assert.Equal(["nginx", "nginx", null, null, null], (await db.Files.AsNoTracking().OrderBy(f => f.Id).Select(f => f.OverrideSource).ToListAsync(Ct)).ToArray());
        var row = await db.Audit.AsNoTracking().OrderBy(a => a.Seq).LastAsync(Ct);
        Assert.Equal(AuditActions.FileBulkOverride, row.Action);
        Assert.Contains("\"skipped\":{\"quarantined\":1}", row.DetailsJson, StringComparison.Ordinal);
        Assert.Contains("\"extension\":\".LOG\"", row.DetailsJson, StringComparison.Ordinal);
        Assert.Equal([a.Id, b.Id], new[] { a.Id, b.Id }.Where(id => row.DetailsJson.Contains($"{{\"id\":{id},", StringComparison.Ordinal)).ToArray());
        Assert.DoesNotContain($"{{\"id\":{named.Id},", row.DetailsJson, StringComparison.Ordinal);
        Assert.DoesNotContain($"{{\"id\":{text.Id},", row.DetailsJson, StringComparison.Ordinal);
        Assert.DoesNotContain($"{{\"id\":{quarantined.Id},", row.DetailsJson, StringComparison.Ordinal);

        await Assert.ThrowsAsync<ArgumentException>(() => FileSettingsOperations.BulkOverrideAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, new FileSelection(), "nginx", null, false, null, scene.Clock, Ct));
    }

    [Theory]
    [InlineData("access.log", "log")]
    [InlineData("access.log.3", "log")]
    [InlineData("access.log.3.gz", "log")]
    [InlineData("access.log-20261001.zst", "log")]
    [InlineData("bundle.zip!web-01/nginx/error.LOG.2.xz", "log")]
    [InlineData("export.csv.bz2", "csv")]
    [InlineData("messages", "")]
    [InlineData("messages.1", "")]
    public void TheExtensionOfASelectionIsTheOneBehindCompressionAndRotation(string name, string expected)
    {
        Assert.Equal(expected, FileSettingsOperations.ExtensionOf(name));
    }

    [Fact]
    public async Task AHostChangeThatWouldReparseAnswersWithItsCostAndWaitsForTheConfirmation()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var host = await HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "web-01", null, null, scene.Clock, Ct);
        var nginx = await scene.ParsedAsync(db, "a", "access.log", source: "nginx", hostId: host.Id);
        var syslog = await scene.ParsedAsync(db, "b", "messages", source: "syslog", hostId: host.Id);
        var zoned = await scene.ParsedAsync(db, "c", "auth.log", source: "syslog", hostId: host.Id, edit: f => f.Timezone = Tokyo);
        var ownFormat = await scene.ParsedAsync(db, "d", "custom.log", source: "nginx", hostId: host.Id, edit: f => f.OverrideOptions = """{"nginx.log_format":"common"}""");
        var dump = await scene.DumpAsync();

        // A zone: the files without one of their own whose source reads it.
        var zone = await HostOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, host.Id, 1, new HostEdit(default, Change.To(Berlin), default), false, scene.Clock, Ct);
        Assert.Equal((false, false, new ReparseCost(1, syslog.Size)), (zone.Applied, zone.Changed, zone.Cost));
        Assert.Equal(dump, await scene.DumpAsync());

        // Default options: the files of that source that set no value of their own.
        var format = new Dictionary<string, string> { ["nginx.log_format"] = "combined" };
        var options = await HostOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, host.Id, 1, new HostEdit(default, default, Change.To<IReadOnlyDictionary<string, string>?>(format)), false, scene.Clock, Ct);
        Assert.Equal((false, new ReparseCost(1, nginx.Size)), (options.Applied, options.Cost));

        // A rename: every file of the host.
        var rename = await HostOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, host.Id, 1, new HostEdit(Change.To("WEB-1"), default, default), false, scene.Clock, Ct);
        Assert.Equal((false, 4), (rename.Applied, rename.Cost.Files));
        Assert.Equal(dump, await scene.DumpAsync());

        var made = await HostOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, host.Id, 1, new HostEdit(default, Change.To(Berlin), Change.To<IReadOnlyDictionary<string, string>?>(format)), true, scene.Clock, Ct);
        Assert.Equal((true, true, 2, 2), (made.Applied, made.Changed, made.Cost.Files, made.Jobs));
        var stored = await db.Hosts.AsNoTracking().SingleAsync(h => h.Id == host.Id, Ct);
        Assert.Equal((Berlin, false, 2), (stored.Timezone, stored.TimezoneAssumed, stored.Version));
        Assert.Equal("2,2,1,1", string.Join(",", await db.Files.AsNoTracking().OrderBy(f => f.Id).Select(f => f.SettingsVersion).ToListAsync(Ct)));
        Assert.Equal([nginx.Id, syslog.Id], (await db.Jobs.AsNoTracking().Where(j => j.State == JobState.Queued).OrderBy(j => j.FileId).Select(j => j.FileId).ToListAsync(Ct)).ToArray());
        var row = await db.Audit.AsNoTracking().OrderBy(a => a.Seq).LastAsync(Ct);
        Assert.Equal((AuditActions.HostUpdate, AuditTargets.Case, (long?)scene.CaseId), (row.Action, row.TargetType, row.TargetId));
        Assert.Contains("\"timezone\":{\"from\":\"UTC\",\"to\":\"" + Berlin + "\",\"was_assumed\":true}", row.DetailsJson, StringComparison.Ordinal);
        Assert.Contains($"\"reparse_bytes\":{nginx.Size + syslog.Size},\"reparse_files\":2", row.DetailsJson, StringComparison.Ordinal);
        Assert.Contains("\"jobs_queued\":2", row.DetailsJson, StringComparison.Ordinal);
        _ = (zoned, ownFormat);

        // What a parse reads: the host's option, and the file's own wherever the file has one.
        Assert.Equal("combined", SourceOptionSet.Effective(null, stored.SourceOptions)["nginx.log_format"]);
        Assert.Equal("common", SourceOptionSet.Effective("""{"nginx.log_format":"common"}""", stored.SourceOptions)["nginx.log_format"]);
    }

    [Fact]
    public async Task SettingAMisreadOffsetAgainParsesEveryFileItReachedWhateverItsSource()
    {
        await using var scene = await Scene.CreateAsync(utcSource: true);
        await using var db = scene.Open();
        var host = await HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "web-01", null, null, scene.Clock, Ct);
        // As a host stored before offsets were kept in full has it: the text was then read as two days.
        await db.Hosts.Where(h => h.Id == host.Id).ExecuteUpdateAsync(u => u.SetProperty(h => h.Timezone, "+2").SetProperty(h => h.TimezoneAssumed, false), Ct);
        db.ChangeTracker.Clear();
        var nginx = await scene.ParsedAsync(db, "a", "access.log", source: "nginx", hostId: host.Id);
        var syslog = await scene.ParsedAsync(db, "b", "messages", source: "syslog", hostId: host.Id);
        var iis = await scene.ParsedAsync(db, "c", "u_ex260301.log", source: "iis", hostId: host.Id);
        var zoned = await scene.ParsedAsync(db, "d", "auth.log", source: "nginx", hostId: host.Id, edit: f => f.Timezone = Tokyo);
        Assert.Equal(1, nginx.RejectCount);
        var dump = await scene.DumpAsync();

        // The same short text again is the repair: it is stored in full, which is a move of the zone.
        var preview = await HostOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, host.Id, 1, new HostEdit(default, Change.To("+2"), default), false, scene.Clock, Ct);
        Assert.Equal((false, false, new ReparseCost(2, nginx.Size + syslog.Size)), (preview.Applied, preview.Changed, preview.Cost));
        Assert.Equal(dump, await scene.DumpAsync());

        var made = await HostOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, host.Id, 1, new HostEdit(default, Change.To("+2"), default), true, scene.Clock, Ct);
        Assert.Equal((true, true, 2, 2), (made.Applied, made.Changed, made.Cost.Files, made.Jobs));
        var stored = await db.Hosts.AsNoTracking().SingleAsync(h => h.Id == host.Id, Ct);
        Assert.Equal(("+02:00", false, 2), (stored.Timezone, stored.TimezoneAssumed, stored.Version));
        // The nginx file reads no zone for its rows, yet its rejected lines were dated two days off: it is parsed again.
        // The file whose times are UTC by definition and the one with a zone of its own are not.
        Assert.Equal([nginx.Id, syslog.Id], (await db.Jobs.AsNoTracking().Where(j => j.State == JobState.Queued).OrderBy(j => j.FileId).Select(j => j.FileId).ToListAsync(Ct)).ToArray());
        var row = await db.Audit.AsNoTracking().OrderBy(a => a.Seq).LastAsync(Ct);
        Assert.Contains("\"timezone\":{\"from\":\"+2\",\"to\":\"+02:00\",\"was_assumed\":false}", row.DetailsJson, StringComparison.Ordinal);
        _ = (iis, zoned);

        // In full over the full form: nothing to do.
        var again = await HostOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, host.Id, 2, new HostEdit(default, Change.To("+02:00"), default), true, scene.Clock, Ct);
        Assert.Equal((true, false), (again.Applied, again.Changed));
    }

    [Fact]
    public async Task AZoneSentBackAsItIsStoredIsNotCheckedAgainAndANewOneIs()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var host = await HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "web-01", "+2", null, scene.Clock, Ct);
        Assert.Equal("+02:00", host.Timezone);
        // A text that is no offset stays as it is; one that reads as an offset comes back in full, three digits too.
        foreach (var (kept, after) in new[] { ("+15:00", "+15:00"), ("+530", "+05:30") })
        {
            await db.Hosts.Where(h => h.Id == host.Id).ExecuteUpdateAsync(u => u.SetProperty(h => h.Timezone, kept), Ct);
            db.ChangeTracker.Clear();
            var version = (await db.Hosts.AsNoTracking().SingleAsync(h => h.Id == host.Id, Ct)).Version;

            // A client that sends the whole record back with another name.
            var renamed = await HostOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, host.Id, version, new HostEdit(Change.To("web-" + kept.Length + version), Change.To(kept), default), true, scene.Clock, Ct);
            Assert.True(renamed.Changed);
            Assert.Equal(after, (await db.Hosts.AsNoTracking().SingleAsync(h => h.Id == host.Id, Ct)).Timezone);
        }

        var now = (await db.Hosts.AsNoTracking().SingleAsync(h => h.Id == host.Id, Ct)).Version;
        var threeDigits = await Assert.ThrowsAsync<ArgumentException>(() => HostOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, host.Id, now, new HostEdit(default, Change.To("+630"), default), true, scene.Clock, Ct));
        Assert.Contains("write +06:30 or +0630", threeDigits.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentException>(() => HostOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, host.Id, now, new HostEdit(default, Change.To("+16:00"), default), true, scene.Clock, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "web-09", "+02:00:30", null, scene.Clock, Ct));
        Assert.Equal("+05:30", (await db.Hosts.AsNoTracking().SingleAsync(h => h.Id == host.Id, Ct)).Timezone);

        // A Windows zone name is no zone on any system, and the answer names the id to write. One stored earlier
        // and sent back as it is passes like any stored text.
        var windows = await Assert.ThrowsAsync<ArgumentException>(() => HostOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, host.Id, now, new HostEdit(default, Change.To("W. Europe Standard Time"), default), true, scene.Clock, Ct));
        Assert.Equal("timezone: 'W. Europe Standard Time' is a Windows zone name; use Europe/Berlin", windows.Message);
        await db.Hosts.Where(h => h.Id == host.Id).ExecuteUpdateAsync(u => u.SetProperty(h => h.Timezone, "W. Europe Standard Time"), Ct);
        db.ChangeTracker.Clear();
        var resent = await HostOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, host.Id, now, new HostEdit(Change.To("web-windows"), Change.To("W. Europe Standard Time"), default), true, scene.Clock, Ct);
        Assert.True(resent.Changed);
        Assert.Equal("W. Europe Standard Time", (await db.Hosts.AsNoTracking().SingleAsync(h => h.Id == host.Id, Ct)).Timezone);
    }

    [Fact]
    public async Task AHostWhoseOffsetWasMisreadIsNotMergedUntilItsZoneIsSetAgain()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var misread = await HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "web-01", null, null, scene.Clock, Ct);
        var sound = await HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "web-02", Berlin, null, scene.Clock, Ct);
        await db.Hosts.Where(h => h.Id == misread.Id).ExecuteUpdateAsync(u => u.SetProperty(h => h.Timezone, "+2").SetProperty(h => h.TimezoneAssumed, false), Ct);
        db.ChangeTracker.Clear();
        var file = await scene.ParsedAsync(db, "a", "access.log", source: "nginx", hostId: misread.Id);
        var dump = await scene.DumpAsync();

        // Away from it: its files would lose the mark with their rows still wrong.
        var away = await Assert.ThrowsAsync<SettingsRefusedException>(() => HostOperations.MergeAsync(db, scene.Audit, scene.Alice, scene.CaseId, misread.Id, 1, sound.Id, scene.Clock, Ct));
        Assert.Contains("'web-01'", away.Message, StringComparison.Ordinal);
        Assert.Contains("set its zone again first", away.Message, StringComparison.Ordinal);
        // Into it: the files of the other host would gain the mark.
        var into = await Assert.ThrowsAsync<SettingsRefusedException>(() => HostOperations.MergeAsync(db, scene.Audit, scene.Alice, scene.CaseId, sound.Id, 1, misread.Id, scene.Clock, Ct));
        Assert.Contains("'web-01'", into.Message, StringComparison.Ordinal);
        Assert.Equal(dump, await scene.DumpAsync());

        // The zone set again: the file is parsed again, and the merge goes through.
        var set = await HostOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, misread.Id, 1, new HostEdit(default, Change.To("+02:00"), default), true, scene.Clock, Ct);
        Assert.Equal(1, set.Jobs);
        var (survivor, moved) = await HostOperations.MergeAsync(db, scene.Audit, scene.Alice, scene.CaseId, misread.Id, 2, sound.Id, scene.Clock, Ct);
        Assert.Equal((sound.Id, 1), (survivor.Id, moved));
        _ = file;
    }

    [Fact]
    public async Task AZoneGivenToAFileUnderAHostWhoseOffsetWasMisreadParsesTheFileWhateverItsSource()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        // A file with no zone of its own under a host whose offset was misread: its rows were parsed under the
        // host's text, so a zone given to the file itself parses it again, though its source reads no zone.
        var host = await HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "web-01", null, null, scene.Clock, Ct);
        await db.Hosts.Where(h => h.Id == host.Id).ExecuteUpdateAsync(u => u.SetProperty(h => h.Timezone, "+2").SetProperty(h => h.TimezoneAssumed, false), Ct);
        db.ChangeTracker.Clear();
        var under = await scene.ParsedAsync(db, "e", "under.log", source: "nginx", hostId: host.Id);
        var beside = await scene.ParsedAsync(db, "f", "beside.log", source: "nginx", hostId: host.Id);
        var own = await FileSettingsOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, under.Id, under.SettingsVersion, new FileEdit(default, false, Change.To<string?>("+02:00"), default), scene.Clock, Ct);
        Assert.Equal(("+02:00", true), (own.File.Timezone, own.Job is not null));
        Assert.Empty(await db.Jobs.AsNoTracking().Where(j => j.FileId == beside.Id && j.State == JobState.Queued).ToListAsync(Ct));
    }

    [Fact]
    public async Task AFilesOwnOffsetIsStoredInFullAndAMisreadOneSetAgainParsesTheFile()
    {
        await using var scene = await Scene.CreateAsync(utcSource: true);
        await using var db = scene.Open();
        var misread = await scene.ParsedAsync(db, "a", "access.log", source: "nginx", edit: f => f.Timezone = "+0200");
        var sound = await scene.ParsedAsync(db, "b", "other.log", source: "nginx", edit: f => f.Timezone = "+03:00");
        var utc = await scene.ParsedAsync(db, "c", "u_ex260301.log", source: "iis", edit: f => f.Timezone = "+2");

        var repaired = await FileSettingsOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, misread.Id, misread.SettingsVersion, new FileEdit(default, false, Change.To<string?>("+2"), default), scene.Clock, Ct);
        Assert.Equal(("+02:00", true), (repaired.File.Timezone, repaired.Job is not null));

        // The same source under an offset that was never misread: its rows do not read the zone, so no parse.
        var moved = await FileSettingsOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, sound.Id, sound.SettingsVersion, new FileEdit(default, false, Change.To<string?>("-5"), default), scene.Clock, Ct);
        Assert.Equal(("-05:00", false), (moved.File.Timezone, moved.Job is not null));

        // Times that are UTC by definition never took the offset.
        var untouched = await FileSettingsOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, utc.Id, utc.SettingsVersion, new FileEdit(default, false, Change.To<string?>("+02:00"), default), scene.Clock, Ct);
        Assert.Equal(("+02:00", false), (untouched.File.Timezone, untouched.Job is not null));

        var refused = await Assert.ThrowsAsync<ArgumentException>(() => FileSettingsOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, sound.Id, sound.SettingsVersion + 1, new FileEdit(default, false, Change.To<string?>("+530"), default), scene.Clock, Ct));
        Assert.Contains("write +05:30 or +0530", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHostChangeThatReparsesNothingIsMadeWithoutAConfirmation()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var host = await HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "web-01", Berlin, null, scene.Clock, Ct);
        Assert.False(host.TimezoneAssumed);
        await scene.ParsedAsync(db, "a", "access.log", source: "nginx", hostId: host.Id);

        var change = await HostOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, host.Id, 1, new HostEdit(default, Change.To(Tokyo), default), false, scene.Clock, Ct);
        Assert.Equal((true, true, ReparseCost.None), (change.Applied, change.Changed, change.Cost));
        var same = await HostOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, host.Id, 2, new HostEdit(Change.To("web-01"), Change.To(Tokyo), default), false, scene.Clock, Ct);
        Assert.Equal((true, false), (same.Applied, same.Changed));
        await Assert.ThrowsAsync<SettingsRefusedException>(() => HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "WEB-01", null, null, scene.Clock, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "web 01", null, null, scene.Clock, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "web-05", null, new Dictionary<string, string> { ["dovecot.format"] = "x" }, scene.Clock, Ct));
    }

    [Fact]
    public async Task AMergedHostKeepsItsRowAndItsNameLeadsToTheSurvivor()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var old = await HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "web-01.internal", null, null, scene.Clock, Ct);
        var keep = await HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "web-01", null, null, scene.Clock, Ct);
        var older = await HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "web01", null, null, scene.Clock, Ct);
        var file = await scene.ParsedAsync(db, "a", "access.log", source: "nginx", hostId: old.Id);
        await HostOperations.MergeAsync(db, scene.Audit, scene.Alice, scene.CaseId, older.Id, 1, old.Id, scene.Clock, Ct);

        var (into, moved) = await HostOperations.MergeAsync(db, scene.Audit, scene.Alice, scene.CaseId, old.Id, 1, keep.Id, scene.Clock, Ct);

        Assert.Equal((keep.Id, 1), (into.Id, moved));
        var stored = await db.Files.AsNoTracking().SingleAsync(f => f.Id == file.Id, Ct);
        // No parse is queued and the file's version does not move: its rows keep the host they were written with.
        Assert.Equal((keep.Id, 1, 1), (stored.HostId!.Value, stored.SettingsVersion, await db.Jobs.CountAsync(Ct)));
        Assert.Equal([keep.Id, keep.Id], (await db.Hosts.AsNoTracking().Where(h => h.MergedIntoId != null).OrderBy(h => h.Id).Select(h => h.MergedIntoId!.Value).ToListAsync(Ct)).ToArray());
        var row = await db.Audit.AsNoTracking().OrderBy(a => a.Seq).LastAsync(Ct);
        Assert.Equal(AuditActions.HostMerge, row.Action);
        Assert.Contains("\"files_moved\":1,\"host_id\":" + old.Id + ",\"host_name\":\"web-01.internal\",\"into_host_id\":" + keep.Id + ",\"into_host_name\":\"web-01\"", row.DetailsJson, StringComparison.Ordinal);

        // A later arrival under either old name lands on the survivor, and neither name can be taken again.
        Assert.Equal(keep.Id, (await HostOperations.GetOrCreateAsync(db, scene.CaseId, "WEB-01.internal", Now, Ct)).Id);
        Assert.Equal(keep.Id, (await HostOperations.GetOrCreateAsync(db, scene.CaseId, "web01", Now, Ct)).Id);
        await Assert.ThrowsAsync<SettingsRefusedException>(() => HostOperations.CreateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, "web01", null, null, scene.Clock, Ct));
        await Assert.ThrowsAsync<SettingsRefusedException>(() => HostOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, keep.Id, 1, new HostEdit(Change.To("web01"), default, default), true, scene.Clock, Ct));
        await Assert.ThrowsAsync<SettingsRefusedException>(() => HostOperations.UpdateAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, old.Id, 2, new HostEdit(default, Change.To(Berlin), default), true, scene.Clock, Ct));
        await Assert.ThrowsAsync<SettingsRefusedException>(() => HostOperations.MergeAsync(db, scene.Audit, scene.Alice, scene.CaseId, keep.Id, 1, old.Id, scene.Clock, Ct));
        await Assert.ThrowsAsync<SettingsRefusedException>(() => HostOperations.MergeAsync(db, scene.Audit, scene.Alice, scene.CaseId, keep.Id, 1, keep.Id, scene.Clock, Ct));
    }

    [Fact]
    public async Task AFailedOrCancelledJobIsRunAgainAsANewJobAndOnlyTheNewestOne()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var file = await scene.AddAsync(db, "a", "access.log", queue: true);
        var first = (await JobOperations.ClaimAsync(db, "w:1", Now, Ct))!.Job;
        await Assert.ThrowsAsync<JobStateException>(() => JobOperations.RetryAsync(db, scene.Audit, scene.Alice, scene.CaseId, first.Id, scene.Clock, Ct));
        await Assert.ThrowsAsync<JobStateException>(() => JobOperations.CancelAsync(db, scene.Audit, scene.Alice, scene.CaseId, first.Id, scene.Clock, Ct));
        await JobOperations.FailAsync(db, first.Id, "w:1", "the store refused the batch", Now, Ct);
        Assert.Equal(FileState.Failed, (await db.Files.AsNoTracking().SingleAsync(f => f.Id == file.Id, Ct)).State);

        var second = await JobOperations.RetryAsync(db, scene.Audit, scene.Alice, scene.CaseId, first.Id, scene.Clock, Ct);
        Assert.Equal((JobKind.Parse, JobState.Queued), (second.Kind, second.State));
        Assert.Equal(FileState.Received, (await db.Files.AsNoTracking().SingleAsync(f => f.Id == file.Id, Ct)).State);
        var row = await db.Audit.AsNoTracking().OrderBy(a => a.Seq).LastAsync(Ct);
        Assert.Equal((AuditActions.JobRetry, AuditTargets.File, (long?)file.Id), (row.Action, row.TargetType, row.TargetId));
        Assert.Contains($"\"after_job_id\":{first.Id},\"after_message\":\"the store refused the batch\",\"after_state\":\"failed\"", row.DetailsJson, StringComparison.Ordinal);

        // The first job is no longer the newest; the second is cancelled and run again.
        await Assert.ThrowsAsync<JobStateException>(() => JobOperations.RetryAsync(db, scene.Audit, scene.Alice, scene.CaseId, first.Id, scene.Clock, Ct));
        await JobOperations.CancelAsync(db, scene.Audit, scene.Alice, scene.CaseId, second.Id, scene.Clock, Ct);
        var third = await JobOperations.RetryAsync(db, scene.Audit, scene.Alice, scene.CaseId, second.Id, scene.Clock, Ct);
        Assert.Equal(JobState.Queued, third.State);
        await Assert.ThrowsAsync<RecordNotFoundException>(() => JobOperations.CancelAsync(db, scene.Audit, scene.Alice, scene.CaseId, 4242, scene.Clock, Ct));
        await Assert.ThrowsAsync<CaseNotFoundException>(() => JobOperations.RetryAsync(db, scene.Audit, scene.Alice, scene.CaseId + 1, third.Id, scene.Clock, Ct));
    }

    [Fact]
    public async Task APurgeIsAskedForAndConfirmedAsTwoSeparateSteps()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var ada = new AuditActor("ada", await Scene.AddAdminAsync(db, "ada"));
        var bo = new AuditActor("bo", await Scene.AddAdminAsync(db, "bo"));
        await LifecycleOperations.SoftDeleteAsync(db, scene.Audit, scene.Alice, scene.CaseId, "incident 1", TimeSpan.FromDays(7), Now, Ct);

        // Two-person approval on.
        var nothing = await Assert.ThrowsAsync<LifecycleRefusedException>(() => LifecycleOperations.RequestPurgeAsync(db, scene.Audit, bo, scene.CaseId, true, PurgeIntent.Confirm, scene.Clock, Ct));
        Assert.Contains("nothing to confirm", nothing.Message, StringComparison.Ordinal);
        var asked = await LifecycleOperations.RequestPurgeAsync(db, scene.Audit, ada, scene.CaseId, true, PurgeIntent.Request, scene.Clock, Ct);
        Assert.Equal(CaseTaskState.Requested, asked.State);
        // A second administrator who asks does not confirm by doing so.
        var second = await Assert.ThrowsAsync<LifecycleRefusedException>(() => LifecycleOperations.RequestPurgeAsync(db, scene.Audit, bo, scene.CaseId, true, PurgeIntent.Request, scene.Clock, Ct));
        Assert.Contains("already asked for by ada", second.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<LifecycleRefusedException>(() => LifecycleOperations.RequestPurgeAsync(db, scene.Audit, ada, scene.CaseId, true, PurgeIntent.Confirm, scene.Clock, Ct));
        Assert.Equal(CaseTaskState.Requested, (await db.CaseTasks.AsNoTracking().SingleAsync(Ct)).State);
        var released = await LifecycleOperations.RequestPurgeAsync(db, scene.Audit, bo, scene.CaseId, true, PurgeIntent.Confirm, scene.Clock, Ct);
        Assert.Equal((CaseTaskState.Running, "ada", "bo"), (released.State, released.RequestedBy, released.ConfirmedBy));
        Assert.Equal(["requested", "confirmed"], (await db.Audit.AsNoTracking().Where(a => a.Action == AuditActions.CasePurgeRequest).OrderBy(a => a.Seq).Select(a => a.DetailsJson).ToListAsync(Ct)).Select(d => d.Contains("\"step\":\"requested\"", StringComparison.Ordinal) ? "requested" : "confirmed").ToArray());
    }

    [Fact]
    public async Task WithTwoPersonApprovalOffThereIsNothingToConfirm()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var ada = new AuditActor("ada", await Scene.AddAdminAsync(db, "ada"));
        await LifecycleOperations.SoftDeleteAsync(db, scene.Audit, scene.Alice, scene.CaseId, "incident 1", TimeSpan.FromDays(7), Now, Ct);

        var off = await Assert.ThrowsAsync<LifecycleRefusedException>(() => LifecycleOperations.RequestPurgeAsync(db, scene.Audit, ada, scene.CaseId, false, PurgeIntent.Confirm, scene.Clock, Ct));
        Assert.Contains("two-person approval is off", off.Message, StringComparison.Ordinal);
        Assert.Equal(CaseTaskState.Running, (await LifecycleOperations.RequestPurgeAsync(db, scene.Audit, ada, scene.CaseId, false, PurgeIntent.Request, scene.Clock, Ct)).State);
    }

    [Fact]
    public async Task DetectingAgainIsQueuedForTheFilesThatCouldReachAParserAndKeepsTheOldResultOnTheTrail()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        const string OldRegistry = "1:generic,syslog";
        var fallback = await scene.ParsedAsync(db, "a", "access.log", source: "generic", edit: f => f.DetectionRegistry = OldRegistry);
        var unparsed = await scene.AddAsync(db, "b", "system.journal", f =>
        {
            f.DetectedKind = FileKind.Unparsed;
            f.State = FileState.Artifact;
            f.DetectionRegistry = OldRegistry;
        });
        var current = await scene.ParsedAsync(db, "c", "app.log", source: "generic", edit: f => f.DetectionRegistry = scene.Rules.RegistryKey);
        var overridden = await scene.ParsedAsync(db, "d", "x.log", source: "generic", edit: f =>
        {
            f.DetectionRegistry = OldRegistry;
            f.OverrideSource = "syslog";
        });
        var parsed = await scene.ParsedAsync(db, "e", "messages", source: "syslog", edit: f => f.DetectionRegistry = OldRegistry);
        var selection = new FileSelection { StaleDetection = true };

        var preview = await FileSettingsOperations.RedetectAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, selection, false, null, scene.Clock, Ct);
        Assert.Equal((2, 2), (preview.Matched, preview.Changed));
        Assert.Empty(preview.Skipped);
        // Named one by one, the files that are no candidates are counted with the reason.
        var named = await FileSettingsOperations.RedetectAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, new FileSelection { FileIds = [fallback.Id, overridden.Id, parsed.Id] }, false, null, scene.Clock, Ct);
        Assert.Equal((3, 1, 1, 1), (named.Matched, named.Changed, named.Skipped["has_override"], named.Skipped["has_a_parser"]));
        Assert.Equal(new ReparseCost(2, fallback.Size + unparsed.Size), preview.Cost);
        var made = await FileSettingsOperations.RedetectAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, selection, true, preview.Digest, scene.Clock, Ct);
        Assert.Equal(2, made.Jobs);
        var jobs = await db.Jobs.AsNoTracking().Where(j => j.State == JobState.Queued).OrderBy(j => j.FileId).ToListAsync(Ct);
        Assert.Equal([fallback.Id, unparsed.Id], jobs.Select(j => j.FileId).ToArray());
        Assert.All(jobs, j => Assert.True(JobOperations.IsRedetect(j)));
        Assert.Equal(AuditActions.FileBulkRedetect, (await db.Audit.AsNoTracking().OrderBy(a => a.Seq).LastAsync(Ct)).Action);
        _ = (current, overridden, parsed);

        // The runner's two writes: the new record with the old one beside it, and the end of a job that parsed nothing.
        var claimed = (await JobOperations.ClaimAsync(db, "w:1", Now, Ct))!;
        var committed = await JobOperations.CommittedGenerationAsync(db, fallback.Id, Ct);
        var detection = new DetectionResult { Kind = FileKind.Log, SourceId = "nginx", Confidence = 0.93f, Layout = "combined", RegisteredSources = ["generic", "nginx", "syslog"] };
        var after = await JobOperations.RecordRedetectAsync(db, scene.Audit, claimed.Job.Id, "w:1", detection, Ct);
        Assert.Equal((FileKind.Log, "nginx", "combined", scene.Rules.RegistryKey), (after.DetectedKind!.Value, after.DetectedSource, after.DetectedLayout, after.DetectionRegistry));
        var row = await db.Audit.AsNoTracking().OrderBy(a => a.Seq).LastAsync(Ct);
        Assert.Equal((AuditActions.FileRedetect, AuditActions.SystemActor), (row.Action, row.Actor));
        Assert.Contains("\"from\":{\"confidence_per_mille\":null,\"kind\":\"log\",\"layout\":null,\"registry\":\"1:generic,syslog\",\"source\":\"generic\"}", row.DetailsJson, StringComparison.Ordinal);
        Assert.Contains("\"to\":{\"confidence_per_mille\":930,\"kind\":\"log\",\"layout\":\"combined\",\"registry\":\"" + scene.Rules.RegistryKey + "\",\"source\":\"nginx\"}", row.DetailsJson, StringComparison.Ordinal);

        await JobOperations.CompleteWithoutParseAsync(db, claimed.Job.Id, "w:1", "detected again: nothing to parse", scene.Clock, Ct);
        Assert.Equal(committed, await JobOperations.CommittedGenerationAsync(db, fallback.Id, Ct));
        Assert.DoesNotContain(0, (await JobOperations.CommittedGenerationsAsync(db, Ct)).Values);
    }

    [Fact]
    public async Task AUserChangesTheirOwnPasswordAndEveryOtherSessionEnds()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        var here = SessionOperations.Create(scene.Alice.UserId!.Value, "203.0.113.10", Now, TimeSpan.FromHours(24));
        db.Sessions.AddRange(here.Row, SessionOperations.Create(scene.Alice.UserId.Value, "203.0.113.11", Now, TimeSpan.FromHours(24)).Row, SessionOperations.Create(scene.Alice.UserId.Value, "203.0.113.12", Now, TimeSpan.FromHours(24)).Row);
        await db.SaveChangesAsync(Ct);
        var verified = (await db.Users.AsNoTracking().SingleAsync(u => u.Id == scene.Alice.UserId, Ct)).PasswordHash;

        var ended = await UserOperations.ChangeOwnPasswordAsync(db, scene.Audit, scene.Alice, scene.Alice.UserId.Value, verified, "$argon2id$new-hash", here.Row.Id, Now, Ct);

        Assert.Equal(2, ended);
        Assert.Equal([here.Row.Id], (await db.Sessions.AsNoTracking().Select(s => s.Id).ToListAsync(Ct)).ToArray());
        Assert.Equal("$argon2id$new-hash", (await db.Users.AsNoTracking().SingleAsync(u => u.Id == scene.Alice.UserId, Ct)).PasswordHash);
        var row = await db.Audit.AsNoTracking().OrderBy(a => a.Seq).LastAsync(Ct);
        Assert.Equal((AuditActions.UserPasswordChange, AuditTargets.User, scene.Alice.UserId), (row.Action, row.TargetType, row.TargetId));
        Assert.Equal($$"""{"session":"{{here.Row.Id[..12]}}","sessions_ended":2,"user_name":"alice"}""", row.DetailsJson);

        // The hash that was verified is no longer the stored one: a reset came in between, and it is not undone.
        await Assert.ThrowsAsync<StaleWriteException>(() => UserOperations.ChangeOwnPasswordAsync(db, scene.Audit, scene.Alice, scene.Alice.UserId.Value, verified, "$argon2id$third", here.Row.Id, Now, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => UserOperations.ChangeOwnPasswordAsync(db, new ThrowingWriter(scene.Audit), scene.Alice, scene.Alice.UserId.Value, "$argon2id$new-hash", "$argon2id$fourth", here.Row.Id, Now, Ct));
        Assert.Equal("$argon2id$new-hash", (await db.Users.AsNoTracking().SingleAsync(u => u.Id == scene.Alice.UserId, Ct)).PasswordHash);
    }

    [Fact]
    public async Task MigrateGivesOlderRecordsTheKeyOfTheDetectorThatMadeThem()
    {
        await using var scene = await Scene.CreateAsync();
        await using (var db = scene.Open())
        {
            await scene.AddAsync(db, "a", "a.log", f => f.Detection = """{"detector_version":1,"registered_sources":["syslog","generic","nginx"],"kind":"log"}""");
            await scene.AddAsync(db, "b", "b.log", f => f.Detection = """{"kind":"log"}""");
            await scene.AddAsync(db, "c", "c.log");
        }

        await scene.Store.MigrateAsync(Ct);
        await using var after = scene.Open();
        Assert.Equal(["1:generic,nginx,syslog", string.Empty, null], (await after.Files.AsNoTracking().OrderBy(f => f.Id).Select(f => f.DetectionRegistry).ToListAsync(Ct)).ToArray());
        Assert.Equal("3:generic,nginx,syslog", scene.Rules.RegistryKey);
    }

    [Fact]
    public async Task AFileAnOlderDetectorKeptAsAnUnknownBinaryIsStaleAndIsDetectedAgainWhenAsked()
    {
        // The older rule kept a text file with one NUL as "not a log". Such a file could reach a parser under this
        // build's rule, so its record is stale like one of a file that went to the fallback source.
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        const string OldRegistry = "1:generic,nginx,syslog";
        var unknown = await scene.AddAsync(db, "a", "app.log", f =>
        {
            f.DetectedKind = FileKind.Artifact;
            f.DetectedFormat = FormatDetector.UnknownBinary;
            f.State = FileState.Artifact;
            f.DetectionRegistry = OldRegistry;
        });
        var pdf = await scene.AddAsync(db, "b", "report.pdf", f =>
        {
            f.DetectedKind = FileKind.Artifact;
            f.DetectedFormat = "pdf";
            f.State = FileState.Artifact;
            f.DetectionRegistry = OldRegistry;
        });
        var unknownNow = await scene.AddAsync(db, "c", "blob.dat", f =>
        {
            f.DetectedKind = FileKind.Artifact;
            f.DetectedFormat = FormatDetector.UnknownBinary;
            f.State = FileState.Artifact;
            f.DetectionRegistry = scene.Rules.RegistryKey;
        });

        Assert.True(CaseOverview.IsStale(FileKind.Artifact, null, null, FormatDetector.UnknownBinary, null, OldRegistry, scene.Rules));
        // A file with a signature or a name of its own is what it is under any rule; one this build looked at is current;
        // one a person named a source for is theirs.
        Assert.False(CaseOverview.IsStale(FileKind.Artifact, null, null, "pdf", null, OldRegistry, scene.Rules));
        Assert.False(CaseOverview.IsStale(FileKind.Artifact, null, null, FormatDetector.UnknownBinary, null, scene.Rules.RegistryKey, scene.Rules));
        Assert.False(CaseOverview.IsStale(FileKind.Artifact, null, null, FormatDetector.UnknownBinary, "generic", OldRegistry, scene.Rules));

        var overview = await CaseOverview.ReadAsync(db, scene.CaseId, scene.Rules, Ct);
        Assert.Equal(1, overview.Flags["detection_stale"]);

        var preview = await FileSettingsOperations.RedetectAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, new FileSelection { StaleDetection = true }, false, null, scene.Clock, Ct);
        Assert.Equal((1, 1), (preview.Matched, preview.Changed));
        var made = await FileSettingsOperations.RedetectAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, new FileSelection { StaleDetection = true }, true, preview.Digest, scene.Clock, Ct);
        Assert.Equal(1, made.Jobs);
        Assert.Equal(unknown.Id, (await db.Jobs.AsNoTracking().SingleAsync(j => j.State == JobState.Queued, Ct)).FileId);

        // The runner's write: this build's detector reads the file as text with control bytes in it.
        var claimed = (await JobOperations.ClaimAsync(db, "w:1", Now, Ct))!;
        var detection = new DetectionResult { Kind = FileKind.Log, SourceId = "generic", Band = ConfidenceBand.Fallback, Flags = [FormatDetector.FlagBinaryBytes], RegisteredSources = ["generic", "nginx", "syslog"] };
        var after = await JobOperations.RecordRedetectAsync(db, scene.Audit, claimed.Job.Id, "w:1", detection, Ct);
        Assert.Equal((FileKind.Log, "generic", null, true, FileState.Received), (after.DetectedKind!.Value, after.DetectedSource, after.DetectedFormat, after.DetectedControlBytes, after.State));
        _ = (pdf, unknownNow);
    }

    [Fact]
    public async Task AFileAnOlderDetectorGaveToASourceThatDidNotKnowItsLayoutIsStaleAndIsDetectedAgainWhenAsked()
    {
        // The older rule queued such a file for the source, which rejected every line of it.
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        const string OldRegistry = "2:generic,nginx,syslog";
        var unknown = await scene.ParsedAsync(db, "a", "access.log", source: "nginx", edit: f =>
        {
            f.DetectedConfidence = 0.6f;
            f.DetectionRegistry = OldRegistry;
        });
        var combined = await scene.ParsedAsync(db, "b", "other.log", source: "nginx", edit: f =>
        {
            f.DetectedLayout = "combined";
            f.DetectionRegistry = OldRegistry;
        });
        // A source without layouts never names one.
        var syslog = await scene.ParsedAsync(db, "c", "messages", source: "syslog", edit: f => f.DetectionRegistry = OldRegistry);
        var named = await scene.ParsedAsync(db, "d", "named.log", source: "nginx", edit: f =>
        {
            f.OverrideSource = "nginx";
            f.DetectionRegistry = OldRegistry;
        });
        var current = await scene.ParsedAsync(db, "e", "now.log", source: "nginx", edit: f => f.DetectionRegistry = scene.Rules.RegistryKey);

        Assert.Equal(["nginx"], scene.Rules.LayoutSources);
        Assert.Equal([true, false, false, false, false], new[] { unknown, combined, syslog, named, current }.Select(f => CaseOverview.IsStale(f, scene.Rules)).ToArray());
        Assert.Equal(1, (await CaseOverview.ReadAsync(db, scene.CaseId, scene.Rules, Ct)).Flags["detection_stale"]);

        var preview = await FileSettingsOperations.RedetectAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, new FileSelection { StaleDetection = true }, false, null, scene.Clock, Ct);
        Assert.Equal((1, 1), (preview.Matched, preview.Changed));
        var made = await FileSettingsOperations.RedetectAsync(db, scene.Audit, scene.Alice, scene.Rules, scene.CaseId, new FileSelection { StaleDetection = true }, true, preview.Digest, scene.Clock, Ct);
        Assert.Equal(1, made.Jobs);

        // The runner's write: this build's detector sends the file to the generic source and keeps the score.
        var claimed = (await JobOperations.ClaimAsync(db, "w:1", Now, Ct))!;
        Assert.Equal(unknown.Id, claimed.Job.FileId);
        var detection = new DetectionResult { Kind = FileKind.Log, SourceId = "generic", Confidence = 0.6f, Band = ConfidenceBand.Fallback, Flags = [FormatDetector.FlagLayoutUnknown], RegisteredSources = ["generic", "nginx", "syslog"] };
        var after = await JobOperations.RecordRedetectAsync(db, scene.Audit, claimed.Job.Id, "w:1", detection, Ct);
        Assert.Equal((FileKind.Log, "generic", 0.6f, scene.Rules.RegistryKey), (after.DetectedKind!.Value, after.DetectedSource, after.DetectedConfidence, after.DetectionRegistry));
        Assert.False(CaseOverview.IsStale(after, scene.Rules));
    }

    [Fact]
    public async Task MigrateGivesOlderRecordsTheirFormatAndTheControlBytesFlagFromTheirRecord()
    {
        await using var scene = await Scene.CreateAsync();
        await using (var db = scene.Open())
        {
            await scene.AddAsync(db, "a", "blob.dat", f =>
            {
                f.DetectedKind = FileKind.Artifact;
                f.Detection = """{"kind":"artifact","format":"unknown-binary","flags":[]}""";
            });
            await scene.AddAsync(db, "b", "report.pdf", f =>
            {
                f.DetectedKind = FileKind.Artifact;
                f.Detection = """{"kind":"artifact","format":"pdf","flags":[]}""";
            });
            await scene.AddAsync(db, "c", "messages", f =>
            {
                f.DetectedKind = FileKind.Log;
                f.Detection = """{"kind":"log","source_id":"syslog","flags":["binary_bytes"]}""";
            });
            await scene.AddAsync(db, "d", "access.log", f =>
            {
                f.DetectedKind = FileKind.Log;
                f.Detection = """{"kind":"log","source_id":"nginx","flags":["extension_mismatch"]}""";
            });
            await scene.AddAsync(db, "e", "old.bin", f =>
            {
                f.DetectedKind = FileKind.Artifact;
                f.Detection = """{"kind":"artifact"}""";
            });
        }

        await scene.Store.MigrateAsync(Ct);
        await scene.Store.MigrateAsync(Ct); // and again: nothing is read or written twice
        await using var after = scene.Open();
        var rows = await after.Files.AsNoTracking().OrderBy(f => f.Id).Select(f => new { f.DetectedFormat, f.DetectedControlBytes }).ToListAsync(Ct);
        Assert.Equal(["unknown-binary", "pdf", null, null, string.Empty], rows.Select(r => r.DetectedFormat).ToArray());
        Assert.Equal([false, false, true, false, false], rows.Select(r => r.DetectedControlBytes).ToArray());
    }

    [Fact]
    public async Task TheOverviewCountsTheLogsThatHoldControlBytes()
    {
        await using var scene = await Scene.CreateAsync();
        await using var db = scene.Open();
        await scene.ParsedAsync(db, "a", "app.log", source: "generic", edit: f => f.DetectedControlBytes = true);
        await scene.ParsedAsync(db, "b", "clean.log", source: "generic");
        await scene.AddAsync(db, "c", "blob.dat", f =>
        {
            f.DetectedKind = FileKind.Artifact;
            f.DetectedFormat = FormatDetector.UnknownBinary;
            f.State = FileState.Artifact;
        });

        var overview = await CaseOverview.ReadAsync(db, scene.CaseId, scene.Rules, Ct);
        Assert.Equal(1, overview.Flags["control_bytes"]);
        Assert.Contains("control_bytes", CaseOverview.FlagNames);
    }

    /// <summary>Writes the row, then fails: what a crash between the append and the commit looks like to the caller.</summary>
    private sealed class ThrowingWriter(IAuditWriter inner) : IAuditWriter
    {
        public async Task<AuditRow> AppendAsync(MetadataDb db, AuditEntry entry, CancellationToken cancellationToken = default)
        {
            await inner.AppendAsync(db, entry, cancellationToken);
            throw new InvalidOperationException("audit write failed");
        }
    }

    /// <summary>A source that is only asked what it is.</summary>
    private sealed class NamedSource(string id, bool naive, int version = 1, bool utc = false) : ILogSource
    {
        public SourceInfo Info { get; } = new(id, [], id, version, NaiveTimestamps: naive, UtcTimestamps: utc);

        public Framing Framing => Framing.Line;

        public FieldSchema Schema { get; } = new(1, [EventColumn.Ts, EventColumn.Raw]);

        public float Sniff(ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail, SniffContext ctx) => 0f;

        public void Parse(ReadOnlySequence<byte> framedChunk, ParseContext ctx, IBatchWriter batch) => throw new NotSupportedException();
    }

    /// <summary>A source that reports a layout with its score, as the nginx source does.</summary>
    private sealed class LayoutSource(string id, int version) : ILogSource, ISniffDetail
    {
        public SourceInfo Info { get; } = new(id, [], id, version);

        public Framing Framing => Framing.Line;

        public FieldSchema Schema { get; } = new(1, [EventColumn.Ts, EventColumn.Raw]);

        public float Sniff(ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail, SniffContext ctx) => 0f;

        public SniffDetail SniffDetailed(ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail, SniffContext ctx, IReadOnlyDictionary<string, string>? options) => default;

        public void Parse(ReadOnlySequence<byte> framedChunk, ParseContext ctx, IBatchWriter batch) => throw new NotSupportedException();
    }

    /// <summary>One active case owned by alice, three registered sources, and the helpers that put files into a state.</summary>
    private sealed class Scene : IAsyncDisposable
    {
        private readonly TempDb _temp;

        private Scene(TempDb temp, long caseId, AuditActor alice, bool utcSource)
        {
            _temp = temp;
            CaseId = caseId;
            Alice = alice;
            var catalog = new SourceCatalog();
            catalog.Add(
            [
                new SourceRegistration("nginx", ImmutableArray<string>.Empty, () => new LayoutSource("nginx", NginxVersion)),
                new SourceRegistration("syslog", ImmutableArray<string>.Empty, () => new NamedSource("syslog", naive: true)),
                new SourceRegistration("generic", ["raw"], () => new NamedSource("generic", naive: true)),
            ]);
            if (utcSource)
            {
                catalog.Add([new SourceRegistration("iis", ImmutableArray<string>.Empty, () => new NamedSource("iis", naive: false, utc: true))]);
            }

            Rules = new SourceRules(catalog, (source, options) => source == "nginx" && options.TryGetValue("nginx.log_format", out var format) && format == "bad" ? "nginx.log_format: no variable in the format" : null);
        }

        public long CaseId { get; }

        public AuditActor Alice { get; }

        public SourceRules Rules { get; }

        public MetadataStore Store => _temp.Store;

        public IAuditWriter Audit => _temp.Store.Audit;

        public TimeProvider Clock => _temp.Store.Clock;

        public string Path => _temp.Path;

        /// <param name="utcSource">Registers a fourth source whose times are UTC by definition.</param>
        public static async Task<Scene> CreateAsync(bool utcSource = false)
        {
            var temp = await TempDb.CreateAsync();
            await using var db = temp.Open();
            var owner = await TempDb.AddUserAsync(db);
            var @case = await TempDb.AddCaseAsync(db, owner);
            return new Scene(temp, @case.Id, new AuditActor("alice", owner), utcSource);
        }

        public static async Task<long> AddAdminAsync(MetadataDb db, string name)
        {
            var user = new User { Name = name, PasswordHash = "argon2id$placeholder", CreatedAt = DateTime.UtcNow, Role = UserRole.Admin };
            db.Users.Add(user);
            await db.SaveChangesAsync(Ct);
            return user.Id;
        }

        public static EvidenceFile NewFile(long caseId, string content, string path)
        {
            var bang = path.LastIndexOf('!');
            var slash = path.LastIndexOfAny(['/', '!']);
            var file = TempDb.NewFile(caseId, content, slash >= 0 ? path[(slash + 1)..] : path);
            return bang < 0 ? file : Copy(file, path);
        }

        public MetadataDb Open() => _temp.Open();

        public async Task<EvidenceFile> AddAsync(MetadataDb db, string content, string name, Action<EvidenceFile>? edit = null, bool queue = false, string? archivePath = null)
        {
            var file = archivePath is null ? TempDb.NewFile(CaseId, content, name) : Copy(TempDb.NewFile(CaseId, content, name), archivePath);
            edit?.Invoke(file);
            return (await FileOperations.AddAsync(db, Audit, Alice, file, queue, arrivalHost: null, Ct)).File;
        }

        /// <summary>A file whose first parse is committed.</summary>
        /// <param name="version">The version of <paramref name="source"/> the commit records; null for a commit that names no source.</param>
        public async Task<EvidenceFile> ParsedAsync(MetadataDb db, string content, string name, string source, string? detection = null, string? archivePath = null, long? hostId = null, Action<EvidenceFile>? edit = null, int? version = null)
        {
            var file = await AddAsync(db, content, name, f =>
            {
                f.DetectedKind = FileKind.Log;
                f.DetectedSource = source;
                f.Detection = detection;
                f.HostId = hostId;
                edit?.Invoke(f);
            }, queue: true, archivePath);
            var claimed = (await JobOperations.ClaimAsync(db, "w:seed", Now, Ct))!;
            Assert.Equal(file.Id, claimed.File.Id);
            await JobOperations.CompleteAsync(db, Audit, claimed.Job.Id, "w:seed", new JobCounts(1, 1, 10, 1, file.Size), version is null ? Whole : Whole with { Source = source, SourceVersion = version }, Now, Ct);
            db.ChangeTracker.Clear();
            return await db.Files.AsNoTracking().SingleAsync(f => f.Id == file.Id, Ct);
        }

        /// <summary>Every row of the file but the sessions, to assert that a refused call wrote nothing.</summary>
        public Task<string> DumpAsync() => Urlog.Tests.Shared.MetadataDump.TakeAsync(Path);

        public ValueTask DisposeAsync() => _temp.DisposeAsync();

        private static EvidenceFile Copy(EvidenceFile file, string archivePath) => new()
        {
            CaseId = file.CaseId,
            Sha256 = file.Sha256,
            Size = file.Size,
            OriginalName = file.OriginalName,
            StoredPath = file.StoredPath,
            Source = file.Source,
            Uploader = file.Uploader,
            ReceivedAt = file.ReceivedAt,
            Encoding = file.Encoding,
            ArchivePath = archivePath,
        };
    }
}
