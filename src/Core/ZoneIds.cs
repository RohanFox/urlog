using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace Urlog.Core;

/// <summary>
/// Zone ids as a person gives them: IANA ids (<c>Europe/Berlin</c>) on every system. Which ids there are, what
/// older name stands for which zone and which Windows zone an id corresponds to is read from the pinned zone
/// data (<see cref="ZoneData"/>). The rules a stored zone is read with are the system's: on Linux the id is found
/// in the system's zone database directly, on Windows the system knows its own names
/// (<c>W. Europe Standard Time</c>) and the runtime needs ICU to map an IANA id to one, which a build with
/// invariant globalization leaves out, so the Windows zone the pinned data names for the id is returned under the
/// id that was asked for. An older name a Linux zone database may have dropped (Ubuntu 24.04 ships them in a
/// package of their own) resolves to the zone under the name it has today, on both systems. An id neither the
/// system nor the pinned data knows is unknown on both systems.
/// </summary>
public static class ZoneIds
{
    private static readonly ConcurrentDictionary<string, TimeZoneInfo?> Known = new(StringComparer.Ordinal);

    /// <summary>The zone of <paramref name="id"/>; false for an empty id and for one neither the system nor the table knows.</summary>
    public static bool TryFind(string? id, [NotNullWhen(true)] out TimeZoneInfo? zone)
    {
        zone = null;
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        zone = Known.GetOrAdd(id.Trim(), Resolve);
        return zone is not null;
    }

    /// <exception cref="TimeZoneNotFoundException">Neither the system nor the table knows the id.</exception>
    public static TimeZoneInfo Find(string? id) =>
        TryFind(id, out var zone) ? zone : throw new TimeZoneNotFoundException($"unknown timezone '{id}': use an IANA id like Europe/Bucharest, UTC, or an offset like +02:00");

    private static TimeZoneInfo? Resolve(string id)
    {
        if (TrySystem(id) is { } direct)
        {
            return direct;
        }

        // An older name of a zone (Asia/Calcutta, Europe/Kiev), which a system's zone database may no longer carry:
        // the zone under the name it has today.
        var name = ZoneData.CurrentName(id);
        if (!string.Equals(name, id, StringComparison.Ordinal) && TrySystem(name) is { } renamed)
        {
            return renamed;
        }

        // An IANA id on a system that has its own ids: the Windows zone the table names for it.
        var windows = ZoneData.WindowsNameFor(id) ?? ZoneData.WindowsNameFor(name);
        if (windows is null)
        {
            return null;
        }

        return TrySystem(windows) is { } system ? Named(system, name) : null;
    }

    /// <summary>
    /// Why a zone id is no zone a person may give; null when it is one. A new zone id is an id of the pinned zone
    /// data (<see cref="ZoneData"/>), by its present or an older name, that the event store knows too and that
    /// this system has rules for. A Windows zone name is refused with the id to write in its place. A zone that
    /// is stored already is never asked here: it is read as it was (<see cref="TryFind"/>).
    /// </summary>
    /// <param name="named">False leaves the text out of the reason, for an answer that must not repeat what it was sent.</param>
    public static string? RefusalOfNew(string id, bool named = true)
    {
        ArgumentNullException.ThrowIfNull(id);
        var text = id.Trim();
        // Named: "'X' is a Windows zone name; ...". Unnamed: "a Windows zone name; ...", to stand behind a field's name.
        var what = named ? $"'{text}' is " : string.Empty;
        if (!ZoneData.Knows(text))
        {
            return ZoneData.IdForWindowsName(text) is { } iana
                ? $"{what}a Windows zone name; use {iana}"
                : $"{what}no zone of zone data {ZoneData.Version}; use an IANA id, UTC, or an offset like +02:00";
        }

        if (ZoneData.MissingInStore.Contains(text) || ZoneData.MissingInStore.Contains(ZoneData.CurrentName(text)))
        {
            return $"{what}a zone the event store does not know; use another id of the same zone";
        }

        // Until a parse reads its rules from the pinned data, a file is read with the system's rules.
        return TryFind(text, out _) ? null : $"{what}a zone this system has no rules for";
    }

    private static TimeZoneInfo? TrySystem(string id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return null;
        }
    }

    /// <summary>
    /// The system zone with its rules, carrying the IANA id it was found by: what is done with the zone later (the
    /// zone name a query sends to the event store) then names an IANA zone, not the Windows zone it was found
    /// through. A zone whose rules the runtime does not take back is returned as the system has it.
    /// </summary>
    private static TimeZoneInfo Named(TimeZoneInfo system, string id)
    {
        try
        {
            var rules = system.GetAdjustmentRules();
            return rules.Length == 0
                ? TimeZoneInfo.CreateCustomTimeZone(id, system.BaseUtcOffset, id, system.StandardName)
                : TimeZoneInfo.CreateCustomTimeZone(id, system.BaseUtcOffset, id, system.StandardName, system.DaylightName, rules);
        }
        catch (Exception e) when (e is InvalidTimeZoneException or ArgumentException)
        {
            return system;
        }
    }
}
