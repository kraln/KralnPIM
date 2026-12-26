using System.Globalization;
using PIM.Core.Models;

namespace PIM.Core.Providers;

/// The marker value that each provider stores on a free/busy block.
/// It records the block boundaries, so a block moved by hand is detectable.
public static class FreeBusyMarker
{
    private const string Format = "yyyyMMdd'T'HHmmss'Z'";

    public static string ToMarker(BusyBlock block) =>
        $"{block.Start.UtcDateTime.ToString(Format, CultureInfo.InvariantCulture)}/" +
        $"{block.End.UtcDateTime.ToString(Format, CultureInfo.InvariantCulture)}";

    public static BusyBlock? Parse(string? marker)
    {
        var parts = marker?.Split('/');
        if (parts is not { Length: 2 })
            return null;

        const DateTimeStyles styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        if (!DateTimeOffset.TryParseExact(parts[0], Format, CultureInfo.InvariantCulture, styles, out var start) ||
            !DateTimeOffset.TryParseExact(parts[1], Format, CultureInfo.InvariantCulture, styles, out var end))
            return null;

        return new BusyBlock(start, end);
    }
}
