using PIM.Core.Models;
using PIM.Core.Providers;

namespace PIM.Core.Tests.Models;

public class FreeBusyMarkerTests
{
    [Fact]
    public void ToMarker_ThenParse_ReturnsSameBlockInUtc()
    {
        var block = new BusyBlock(
            new DateTimeOffset(2026, 11, 9, 10, 0, 0, TimeSpan.FromHours(1)),
            new DateTimeOffset(2026, 11, 9, 11, 30, 0, TimeSpan.FromHours(1)));

        var marker = FreeBusyMarker.ToMarker(block);
        var parsed = FreeBusyMarker.Parse(marker);

        Assert.Equal("20261109T090000Z/20261109T103000Z", marker);
        Assert.Equal(block, parsed);
        Assert.Equal(TimeSpan.Zero, parsed!.Start.Offset);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("20261109T090000Z")]
    [InlineData("20261109T090000Z/not-a-time")]
    public void Parse_UnreadableMarker_ReturnsNull(string? marker)
    {
        Assert.Null(FreeBusyMarker.Parse(marker));
    }
}
