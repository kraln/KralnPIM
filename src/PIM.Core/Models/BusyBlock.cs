namespace PIM.Core.Models;

/// A busy interval written to a free/busy sink. Boundaries are whole UTC seconds
/// so that a block survives a round trip through every provider unchanged.
public sealed record BusyBlock(DateTimeOffset Start, DateTimeOffset End);
