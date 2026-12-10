using System.Net;
using System.Text.Json;

namespace Urlog.Api.Tests;

/// <summary>
/// A parsed file whose zone is an offset an earlier version read as days carries a mark until the zone is set
/// again: its rows were dated under that reading. The mark follows the stored text, so it is on the files the
/// text reaches whose times took the zone, and it goes when the zone is written anew, which parses the file again.
/// </summary>
public sealed class MisreadZoneFlagTests
{
    private const string Password = "correct horse battery";

    [Fact]
    public async Task AParsedFileUnderAMisreadOffsetIsMarkedUntilTheZoneIsSetAgain()
    {
        await using var factory = new ApiFactory();
        await factory.AddUserAsync("alice", Password);
        using var alice = factory.Client();
        await alice.LoginAsync("alice", Password);
        var created = await ApiClient.ReadAsync<JsonElement>(await alice.PostAsync("/api/v1/cases", new { name = "incident" }));
        var caseId = created.GetProperty("id").GetInt64();

        // Parsed in this order; the last one is left waiting.
        await factory.AddFileAsync(caseId, "access.log", "a", f => f.Timezone = "+2");
        await factory.AddFileAsync(caseId, "messages", "b", f => (f.DetectedSource, f.Timezone) = ("syslog", "+0200"));
        await factory.AddFileAsync(caseId, "auth.log", "c", f => (f.DetectedSource, f.Timezone) = ("syslog", "+02:00"));
        await factory.AddFileAsync(caseId, "kept.log", "d", f => (f.DetectedSource, f.Timezone) = ("syslog", "+15:00"));
        await factory.AddFileAsync(caseId, "u_ex260301.log", "e", f => (f.DetectedSource, f.Timezone) = ("iis", "+2"));
        for (var i = 0; i < 5; i++)
        {
            await factory.RunNextJobAsync();
        }

        await factory.AddFileAsync(caseId, "waiting.log", "f", f => (f.DetectedSource, f.Timezone) = ("syslog", "+2"));

        var before = await FilesAsync(alice, caseId);
        Assert.True(before["access.log"].Misread, "an nginx file: its rejected lines took the offset");
        Assert.True(before["messages"].Misread);
        Assert.False(before["auth.log"].Misread, "an offset in full was never misread");
        Assert.False(before["kept.log"].Misread, "a text that is no offset was read then as it is now");
        Assert.False(before["u_ex260301.log"].Misread, "times that are UTC by definition never took the offset");
        Assert.False(before["waiting.log"].Misread, "nothing was parsed under the earlier reading");

        // The zone is stored as given by an earlier version and shown as it is stored.
        Assert.Equal("+2", before["access.log"].Zone);

        // Set again in a short form: stored in full, parsed again, and the mark is gone.
        var access = before["access.log"];
        var set = await alice.SendAsync(HttpMethod.Patch, $"/api/v1/cases/{caseId}/files/{access.Id}", new { timezone = "+2" }, ifMatch: access.Version);
        Assert.Equal(HttpStatusCode.Accepted, set.StatusCode); // a parse was queued
        var after = await FilesAsync(alice, caseId);
        Assert.Equal(("+02:00", false, true), (after["access.log"].Zone, after["access.log"].Misread, after["access.log"].Reparse));
        Assert.True(after["messages"].Misread);

        var refused = await alice.SendAsync(HttpMethod.Patch, $"/api/v1/cases/{caseId}/files/{before["messages"].Id}", new { timezone = "+530" }, ifMatch: before["messages"].Version);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("write +05:30 or +0530", await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    private static async Task<Dictionary<string, (long Id, string Version, string? Zone, bool Misread, bool Reparse)>> FilesAsync(ApiClient client, long caseId)
    {
        var files = (await ApiClient.ReadAsync<JsonElement>(await client.GetAsync($"/api/v1/cases/{caseId}/files"))).GetProperty("files");
        return files.EnumerateArray().ToDictionary(
            f => f.GetProperty("original_name").GetString()!,
            f => (f.GetProperty("id").GetInt64(),
                f.GetProperty("version").GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture),
                f.GetProperty("timezone").GetString(),
                f.GetProperty("flags").EnumerateArray().Any(x => x.GetString() == "zone_misread"),
                f.GetProperty("reparse").ValueKind == JsonValueKind.Object));
    }
}
