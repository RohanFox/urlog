using ClickHouse.Driver.Tcp;
using Urlog.Core;

namespace Urlog.Integration.Tests;

/// <summary>
/// A zone a person gives is stored, parsed with, and sent to the event store to cut a search into days. So a new
/// zone id must be one the pinned zone data and the pinned server both know. The ids of the data that the server
/// lacks are a list in the code (<see cref="ZoneData.MissingInStore"/>); this asks the server and fails when the
/// difference is anything else, so a new data file or a new server image cannot drift apart unseen.
/// </summary>
public sealed class StoreZonesTests(ClickHouseFixture ch) : IClassFixture<ClickHouseFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheIdsOfTheZoneDataTheServerLacksAreExactlyTheListInTheCode()
    {
        await using var client = new ClickHouseTcpClient(ch.NativeConnectionString(ClickHouseFixture.AdminUser, ClickHouseFixture.AdminPassword));
        var store = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var row in client.QueryAsync("SELECT time_zone FROM system.time_zones", cancellationToken: Ct))
        {
            store.Add((string)row[0]!);
        }

        Assert.True(store.Count > 300, $"the server lists {store.Count} zones");
        var lacking = ZoneData.Ids.Where(id => !store.Contains(id)).Order(StringComparer.Ordinal).ToArray();
        TestContext.Current.TestOutputHelper?.WriteLine($"zone data {ZoneData.Version}: {ZoneData.Ids.Count} ids; the server lists {store.Count}; ids the server lacks: {lacking.Length}");
        Assert.Equal(ZoneData.MissingInStore.Order(StringComparer.Ordinal).ToArray(), lacking);
    }
}
