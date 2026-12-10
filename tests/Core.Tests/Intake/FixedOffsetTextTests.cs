using Urlog.Core.Intake;

namespace Urlog.Core.Tests.Intake;

/// <summary>
/// A fixed offset as a person writes it for a zone: a sign, then <c>h</c>, <c>hh</c>, <c>hhmm</c>, <c>h:mm</c> or
/// <c>hh:mm</c>, at most 14 hours. Each form is accepted and read as the offset it says. A text that is no such
/// offset is refused as a new zone. A text stored earlier is still read: the short forms as the offset they say,
/// and what is no offset at all as it always was, so no row moves unseen.
/// </summary>
public sealed class FixedOffsetTextTests
{
    private static readonly DateTime At = new(2026, 7, 15, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("+2", 120)]
    [InlineData("-5", -300)]
    [InlineData("+0", 0)]
    [InlineData("+02", 120)]
    [InlineData("-11", -660)]
    [InlineData("+0200", 120)]
    [InlineData("-0500", -300)]
    [InlineData("+0530", 330)]
    [InlineData("+2:00", 120)]
    [InlineData("-9:30", -570)]
    [InlineData("+02:00", 120)]
    [InlineData("-05:30", -330)]
    [InlineData("-00:00", 0)]
    [InlineData("+14:00", 840)]
    [InlineData("-14:00", -840)]   // real offsets end at -12:00; the limit is one number either way
    [InlineData(" +02:00 ", 120)]
    public void EveryFormOfAnOffsetIsAcceptedAndReadAsTheOffsetItSays(string zone, int minutes)
    {
        Assert.True(IntakeHints.IsKnownZone(zone), $"'{zone}' is refused");
        var offset = IntakeHints.OffsetAt(zone, At);
        Assert.True(offset == TimeSpan.FromMinutes(minutes), $"'{zone}' is read as {offset} ({offset.TotalHours} hours)");
    }

    [Theory]
    [InlineData("+530")]       // three digits: +05:30 or +53:0? Written in full it is not in doubt.
    [InlineData("+1.02:00")]
    [InlineData("+02:00:30")]
    [InlineData("+15:00")]
    [InlineData("+14:01")]
    [InlineData("+1401")]
    [InlineData("+2:60")]
    [InlineData("+0260")]
    [InlineData("+25:00")]
    [InlineData("+99")]
    [InlineData("+")]
    [InlineData("+2h")]
    [InlineData("+ 2")]
    [InlineData("+02:0")]
    [InlineData("+2:0")]
    [InlineData("+00200")]
    [InlineData("++2")]
    public void ATextThatIsNoOffsetIsRefusedAsANewZone(string zone)
    {
        Assert.False(IntakeHints.IsKnownZone(zone), $"'{zone}' is accepted as a zone");
    }

    // A text that was stored before is read at the next parse of its files whatever it is.
    [Theory]
    [InlineData("+2", 120)]
    [InlineData("+0200", 120)]
    [InlineData("-0500", -300)]
    [InlineData("+530", 330)]
    [InlineData("+2 ", 120)]      // stored with space around it: the same offset, and misread before all the same
    [InlineData(" -0500", -300)]
    public void AStoredShortFormIsReadAsTheOffsetItSays(string zone, int minutes)
    {
        var offset = IntakeHints.OffsetAt(zone, At);
        Assert.True(offset == TimeSpan.FromMinutes(minutes), $"stored '{zone}' is read as {offset} ({offset.TotalHours} hours)");
        Assert.True(IntakeHints.WasMisread(zone), $"stored '{zone}' is not known as misread");
    }

    [Theory]
    [InlineData("+15:00", 15 * 3600)]
    [InlineData("+02:00:30", 7230)]
    [InlineData("+1.02:00", 26 * 3600)]
    [InlineData("+14:30", 52200)]
    public void AStoredTextThatIsNoOffsetKeepsTheReadingItHad(string zone, int seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), IntakeHints.OffsetAt(zone, At));
        Assert.False(IntakeHints.SpansTransition(zone, At.AddMonths(-6), At));
    }

    [Theory]
    [InlineData("+2", "+02:00")]
    [InlineData("-5", "-05:00")]
    [InlineData("+0200", "+02:00")]
    [InlineData("-9:30", "-09:30")]
    [InlineData("+05:30", "+05:30")]
    [InlineData("-0", "+00:00")]
    [InlineData("UTC", "UTC")]
    [InlineData("Europe/Berlin", "Europe/Berlin")]
    [InlineData("+530", "+05:30")]   // no form of a new offset, and refused by the check; one stored earlier is written in full
    [InlineData(" +2 ", "+02:00")]
    [InlineData(" Europe/Berlin ", "Europe/Berlin")]
    [InlineData("+15:00", "+15:00")]
    [InlineData(null, null)]
    public void ANewOffsetIsStoredInItsFullForm(string? zone, string? stored)
    {
        Assert.Equal(stored, IntakeHints.StoredForm(zone));
    }

    // An earlier version read the digits behind the sign as a time span, in which a bare number is a count of days.
    [Theory]
    [InlineData("+2", true)]
    [InlineData("+02", true)]
    [InlineData("-5", true)]
    [InlineData("+0200", true)]
    [InlineData("+530", true)]
    [InlineData("+14", true)]
    [InlineData("+0", false)]
    [InlineData("+2:00", false)]
    [InlineData("+02:00", false)]
    [InlineData("+15:00", false)]
    [InlineData("+02:00:30", false)]
    [InlineData("UTC", false)]
    [InlineData("Europe/Berlin", false)]
    [InlineData(null, false)]
    public void AStoredOffsetThatWasReadAsDaysIsKnownByItsText(string? zone, bool misread)
    {
        Assert.Equal(misread, IntakeHints.WasMisread(zone));
    }

    [Theory]
    [InlineData("+530", "write +05:30 or +0530")]
    [InlineData("-930", "write -09:30 or -0930")]
    [InlineData("+960", null)]
    [InlineData("+15:00", null)]
    [InlineData("Mars/Olympus", null)]
    public void ThreeDigitsAreRefusedWithTheFormsToWrite(string zone, string? advice)
    {
        Assert.False(IntakeHints.IsKnownZone(zone));
        Assert.Equal(advice, IntakeHints.OffsetAdvice(zone));
    }
}
