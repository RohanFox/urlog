using System.Buffers.Binary;
using System.Security.Cryptography;
using Urlog.Core.Intake;

namespace Urlog.Core.Tests;

/// <summary>
/// The zone data is one file, held by its size, its hash and its release: a change of any of them is a change
/// somebody made to the file, never a side effect of a package. The rules read from it are held by one hash over
/// every zone, so a change in how the file is read shows too. A new zone is checked against it.
/// </summary>
public sealed class ZoneDataTests
{
    private const long FileBytes = 130_999;
    private const string FileSha256 = "394055f2d2f598d45ce46c0603ae3d51abd8223bee1b5a2f1495d2107bb931ba";
    private const string AllRulesSha256 = "2d8ec436acd2534a7357f4946c56af3a43c9733e15011f9b4d6d501a3455d675";

    [Fact]
    public void TheFileIsTheOneThatWasReviewed()
    {
        var carried = ZoneData.ReadFile();
        Assert.Equal(FileBytes, carried.LongLength);
        Assert.Equal(FileSha256, Convert.ToHexStringLower(SHA256.HashData(carried)));
        Assert.Equal("2025c", ZoneData.Version);
        Assert.Equal(ZoneData.Version, ZoneData.Source.TzdbVersion);

        // The file in the tree is the file in the assembly.
        var inTree = File.ReadAllBytes(Path.Combine(RepoRoot, "src", "Core", "Zones", "tzdb.nzd"));
        Assert.Equal(FileSha256, Convert.ToHexStringLower(SHA256.HashData(inTree)));
        Assert.Equal(597, ZoneData.Ids.Count);
    }

    [Fact]
    public void TheRulesOfEveryZoneAreTheOnesThatWereReviewed()
    {
        Assert.Equal(AllRulesSha256, ZoneData.AllRulesHash());
    }

    [Fact]
    public void TheRulesOfAZoneAreItsOffsetAt1970EveryChangeAndItsStandardOffsetAt2100()
    {
        // No change in 130 years: the offset at the start and the standard offset at the end.
        Assert.Equal([0, 0, 0, 0, 0, 0, 0, 0], ZoneData.Rules("UTC"));
        var tokyo = ZoneData.Rules("Asia/Tokyo");
        Assert.Equal(8, tokyo.Length);
        Assert.Equal((32400, 32400), (BinaryPrimitives.ReadInt32BigEndian(tokyo), BinaryPrimitives.ReadInt32BigEndian(tokyo.AsSpan(4))));

        // Europe/Berlin: +01:00 in 1970, summer time for the first time since then on 1980-04-06 at 01:00 UTC.
        var berlin = ZoneData.Rules("Europe/Berlin");
        Assert.Equal(0, (berlin.Length - 8) % 12);
        Assert.Equal(3600, BinaryPrimitives.ReadInt32BigEndian(berlin));
        Assert.Equal(new DateTimeOffset(1980, 4, 6, 1, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), BinaryPrimitives.ReadInt64BigEndian(berlin.AsSpan(4)));
        Assert.Equal(7200, BinaryPrimitives.ReadInt32BigEndian(berlin.AsSpan(12)));
        Assert.Equal(3600, BinaryPrimitives.ReadInt32BigEndian(berlin.AsSpan(berlin.Length - 4)));

        // A southern zone is in summer time when 2100 begins; what closes its rules is its standard offset.
        var sydney = ZoneData.Rules("Australia/Sydney");
        Assert.Equal(36000, BinaryPrimitives.ReadInt32BigEndian(sydney.AsSpan(sydney.Length - 4)));
        Assert.Equal(39600, BinaryPrimitives.ReadInt32BigEndian(sydney.AsSpan(sydney.Length - 8)));

        // An older name of a zone has the rules of the zone.
        Assert.Equal(ZoneData.RulesHash("Europe/Kyiv"), ZoneData.RulesHash("Europe/Kiev"));
        Assert.NotEqual(ZoneData.RulesHash("Europe/Berlin"), ZoneData.RulesHash("Europe/Kyiv"));
        Assert.Equal(16, ZoneData.RulesHash("Europe/Berlin").Length);
        Assert.Throws<ArgumentException>(() => ZoneData.Rules("Mars/Olympus"));
    }

    [Theory]
    [InlineData("Europe/Berlin")]
    [InlineData("Europe/Kiev")]       // an older name
    [InlineData("Asia/Kolkata")]
    [InlineData("Etc/UTC")]
    public void AnIdOfTheFileIsAZoneAPersonMayGive(string id)
    {
        Assert.Null(ZoneIds.RefusalOfNew(id));
        Assert.True(IntakeHints.IsKnownZone(id));
        Assert.Null(IntakeHints.Refusal(id));
    }

    [Theory]
    [InlineData("W. Europe Standard Time", "Europe/Berlin")]
    [InlineData("Tokyo Standard Time", "Asia/Tokyo")]
    [InlineData("Eastern Standard Time", "America/New_York")]
    public void AWindowsZoneNameIsRefusedOnEverySystemWithTheIdToUse(string name, string id)
    {
        Assert.False(IntakeHints.IsKnownZone(name));
        Assert.Equal($"'{name}' is a Windows zone name; use {id}", ZoneIds.RefusalOfNew(name));
        Assert.Equal($"'{name}' is a Windows zone name; use {id}", IntakeHints.Refusal(name));
        Assert.Equal($"a Windows zone name; use {id}", IntakeHints.Refusal(name, named: false));
    }

    [Theory]
    [InlineData("Mars/Olympus")]
    [InlineData("europe/berlin")]     // ids are compared as written
    [InlineData("posix/Europe/Berlin")]
    [InlineData("Berlin")]
    public void ATextThatIsNoIdOfTheFileIsRefusedWithNothingToAdd(string text)
    {
        Assert.False(IntakeHints.IsKnownZone(text));
        Assert.NotNull(ZoneIds.RefusalOfNew(text));
        Assert.Null(IntakeHints.Refusal(text));
    }

    [Fact]
    public void EveryIdTheEventStoreLacksIsAnIdOfTheFile()
    {
        Assert.All(ZoneData.MissingInStore, id => Assert.True(ZoneData.Knows(id), id));
    }

    [Fact]
    public void NoCodeReadsZoneDataFromThePackagesOwnCopy()
    {
        // The package carries a copy of some release too, which moves with the package's version.
        var token = "TzdbDateTimeZoneSource" + ".Default";
        var offenders = new List<string>();
        foreach (var top in new[] { "src", "tests", "bench", "tools" })
        {
            var directory = Path.Combine(RepoRoot, top);
            if (!Directory.Exists(directory))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(RepoRoot, file).Replace('\\', '/');
                if (relative.Contains("/bin/", StringComparison.Ordinal) || relative.Contains("/obj/", StringComparison.Ordinal))
                {
                    continue;
                }

                if (File.ReadAllText(file).Contains(token, StringComparison.Ordinal))
                {
                    offenders.Add(relative);
                }
            }
        }

        Assert.True(offenders.Count == 0, "zone data read from the package's own copy:\n" + string.Join("\n", offenders));
    }

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "urlog.sln")))
            {
                dir = dir.Parent;
            }

            return dir?.FullName ?? throw new InvalidOperationException("urlog.sln not found above the test binary");
        }
    }
}
