namespace PIM.Core.Models;

/// A marked event read back from a free/busy sink.
/// <paramref name="Marked"/> is the block the marker records, or null when the marker
/// is unreadable. <paramref name="Start"/>, <paramref name="End"/> and <paramref name="Title"/>
/// are what the event holds now, which differ when someone edited the event or the configured title changed.
public sealed record SinkBlock(string EventId, DateTimeOffset Start, DateTimeOffset End, string Title, BusyBlock? Marked);
