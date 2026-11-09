using PIM.Core.Models;

namespace PIM.Core.Providers;

/// A calendar provider that can hold free/busy blocks. Every block carries a marker,
/// so the sink can find its own events and never touches an event it did not create.
public interface IFreeBusySink : ICalendarProvider
{
    /// Returns the marked events on <paramref name="calendarId"/> that overlap the range.
    Task<List<SinkBlock>> ListBlocksAsync(string calendarId, DateTimeOffset rangeStart, DateTimeOffset rangeEnd, CancellationToken ct);

    /// Creates a marked, opaque event with no reminder.
    Task CreateBlockAsync(string calendarId, BusyBlock block, string title, CancellationToken ct);

    /// Deletes a marked event. An event that is already gone is not an error.
    Task DeleteBlockAsync(string calendarId, string eventId, CancellationToken ct);
}
