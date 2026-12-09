using System.Text.Json;

namespace Urlog.Api.Tests;

/// <summary>
/// The mark for an assumed zone says that the times of a file rest on a guess. A file read by a source whose times
/// are UTC by definition does not, so it carries no such mark, whatever its host has.
/// </summary>
public sealed class AssumedZoneFlagTests
{
    private const string Password = "correct horse battery";

    [Fact]
    public async Task AFileWhoseSourceWritesUtcCarriesNoMarkForAnAssumedZone()
    {
        await using var factory = new ApiFactory();
        await factory.AddUserAsync("alice", Password);
        using var alice = factory.Client();
        await alice.LoginAsync("alice", Password);
        var created = await ApiClient.ReadAsync<JsonElement>(await alice.PostAsync("/api/v1/cases", new { name = "incident" }));
        var caseId = created.GetProperty("id").GetInt64();

        await factory.AddFileAsync(caseId, "u_ex260301.log", "a", f =>
        {
            f.DetectedSource = "iis";
        });
        await factory.AddFileAsync(caseId, "access.log", "b", f =>
        {
            f.DetectedSource = "nginx";
        });
        await factory.AddFileAsync(caseId, "messages", "c", f =>
        {
            f.DetectedSource = "syslog";
        });
        // An override decides what the next parse reads the file with, so it decides the marks too.
        await factory.AddFileAsync(caseId, "renamed.txt", "d", f =>
        {
            f.DetectedSource = "generic";
            f.OverrideSource = "iis";
        });

        var files = (await ApiClient.ReadAsync<JsonElement>(await alice.GetAsync($"/api/v1/cases/{caseId}/files"))).GetProperty("files");
        var flags = files.EnumerateArray().ToDictionary(
            f => f.GetProperty("original_name").GetString()!,
            f => f.GetProperty("flags").EnumerateArray().Select(x => x.GetString()!).Where(x => x is "timezone_assumed").ToArray());

        Assert.Empty(flags["u_ex260301.log"]);
        Assert.Empty(flags["renamed.txt"]);
        Assert.Equal(["timezone_assumed"], flags["access.log"]);
        Assert.Equal(["timezone_assumed"], flags["messages"]);
    }
}
