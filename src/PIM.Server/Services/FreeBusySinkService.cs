using PIM.Core.Config;
using PIM.Core.Data;
using PIM.Core.Models;
using PIM.Core.Providers;
using PIM.Server.Registration;

namespace PIM.Server.Services;

public sealed class FreeBusySinkService
{
    private static readonly TimeSpan BridgeGap = TimeSpan.FromMinutes(5);

    private readonly ProviderRegistry _registry;
    private readonly ICalendarRepository _calendarRepo;
    private readonly StorageConfig _storageConfig;
    private readonly UiConfig _uiConfig;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<FreeBusySinkService> _logger;

    public FreeBusySinkService(
        ProviderRegistry registry,
        ICalendarRepository calendarRepo,
        PimConfig config,
        TimeProvider timeProvider,
        ILogger<FreeBusySinkService> logger)
    {
        _registry = registry;
        _calendarRepo = calendarRepo;
        _storageConfig = config.Storage;
        _uiConfig = config.Ui;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        var sinks = _registry.Sinks;
        if (sinks.Count == 0)
            return;

        var localTz = ResolveTimezone(_uiConfig.TimezonePrimary);
        var now = _timeProvider.GetUtcNow();

        // Past blocks stay as they are. The sink only maintains blocks from the start of today.
        var nowLocal = TimeZoneInfo.ConvertTime(now, localTz);
        var windowStart = new DateTimeOffset(nowLocal.Date, nowLocal.Offset).ToUniversalTime();
        var windowEnd = now.AddMonths(_storageConfig.BufferMonthsForward);

        var allEvents = await _calendarRepo.GetEventsInRangeAsync(windowStart, windowEnd, accountId: null, ct);

        var sinkKeys = sinks.Select(s => (s.AccountId, s.CalendarId)).ToHashSet();
        var sourceEvents = allEvents
            .Where(e => e.Status != EventStatus.Cancelled)
            .Where(e => e.Transparency != Transparency.Free)
            .Where(e => !e.IsFreeBusyBlock)
            .Where(e => !sinkKeys.Contains((e.AccountId, e.CalendarId)))
            .ToList();

        foreach (var sink in sinks)
        {
            try
            {
                var source = sink.IgnoreAllDay ? sourceEvents.Where(e => !e.IsAllDay) : sourceEvents;
                var desired = Coalesce(source, localTz);
                await ReconcileSinkAsync(sink, desired, windowStart, windowEnd, ct);
            }
            catch (ReauthorizationRequiredException)
            {
                _logger.LogWarning("Skipping free/busy sink {AccountId}/{CalendarId}: re-authorization required",
                    sink.AccountId, sink.CalendarId);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // An HTTP timeout surfaces as TaskCanceledException. It is a failure of this
                // sink only, so it must not stop the refresh of the other sinks.
                _logger.LogError(ex, "Failed to refresh free/busy sink {AccountId}/{CalendarId}",
                    sink.AccountId, sink.CalendarId);
            }
        }
    }

    private async Task ReconcileSinkAsync(
        SinkInfo sink, List<BusyBlock> desired, DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken ct)
    {
        var existing = await sink.Provider.ListBlocksAsync(sink.CalendarId, windowStart, windowEnd, ct);
        var plan = PlanReconcile(desired, sink.Title, existing);

        if (plan.ToDelete.Count == 0 && plan.ToCreate.Count == 0)
        {
            _logger.LogDebug("Free/busy sink {AccountId}/{CalendarId} unchanged ({Blocks} blocks)",
                sink.AccountId, sink.CalendarId, desired.Count);
            return;
        }

        foreach (var eventId in plan.ToDelete)
            await sink.Provider.DeleteBlockAsync(sink.CalendarId, eventId, ct);

        foreach (var block in plan.ToCreate)
            await sink.Provider.CreateBlockAsync(sink.CalendarId, block, sink.Title, ct);

        _logger.LogInformation(
            "Refreshed free/busy sink {AccountId}/{CalendarId}: {Created} created, {Deleted} deleted, {Kept} unchanged",
            sink.AccountId, sink.CalendarId, plan.ToCreate.Count, plan.ToDelete.Count,
            desired.Count - plan.ToCreate.Count);
    }

    internal sealed record ReconcilePlan(List<string> ToDelete, List<BusyBlock> ToCreate);

    /// Keeps each marked event that still matches a desired block, sits where its marker says
    /// and holds the configured title. Deletes the rest: stale blocks, duplicates, edited blocks
    /// and unreadable markers.
    internal static ReconcilePlan PlanReconcile(IReadOnlyList<BusyBlock> desired, string title, IReadOnlyList<SinkBlock> existing)
    {
        var missing = desired.ToHashSet();
        var toDelete = new List<string>();

        foreach (var block in existing)
        {
            var keep = block.Marked is not null
                && block.Start == block.Marked.Start
                && block.End == block.Marked.End
                && block.Title == title
                && missing.Remove(block.Marked);

            if (!keep)
                toDelete.Add(block.EventId);
        }

        var toCreate = desired.Where(missing.Contains).ToList();
        return new ReconcilePlan(toDelete, toCreate);
    }

    internal static List<BusyBlock> Coalesce(IEnumerable<CalendarEvent> events, TimeZoneInfo localTz)
    {
        var intervals = events
            .Select(e => ToInterval(e, localTz))
            .Where(i => i.End > i.Start)
            .OrderBy(i => i.Start)
            .ToList();

        var merged = new List<BusyBlock>();
        foreach (var (s, e) in intervals)
        {
            if (merged.Count == 0 || merged[^1].End + BridgeGap < s)
            {
                merged.Add(new BusyBlock(s, e));
            }
            else if (e > merged[^1].End)
            {
                merged[^1] = merged[^1] with { End = e };
            }
        }
        return merged;
    }

    private static (DateTimeOffset Start, DateTimeOffset End) ToInterval(CalendarEvent evt, TimeZoneInfo localTz)
    {
        if (!evt.IsAllDay)
            return (ToWholeUtcSecond(evt.Start), ToWholeUtcSecond(evt.End));

        // All-day events: render in the user's primary timezone.
        var startLocal = TimeZoneInfo.ConvertTime(evt.Start, localTz);
        var endLocal = TimeZoneInfo.ConvertTime(evt.End, localTz);
        var startMidnight = new DateTimeOffset(startLocal.Year, startLocal.Month, startLocal.Day, 0, 0, 0, startLocal.Offset);
        var endMidnight = new DateTimeOffset(endLocal.Year, endLocal.Month, endLocal.Day, 0, 0, 0, endLocal.Offset);
        if (endMidnight <= startMidnight)
            endMidnight = startMidnight.AddDays(1);
        return (ToWholeUtcSecond(startMidnight), ToWholeUtcSecond(endMidnight));
    }

    // Providers store whole seconds. A block that holds sub-second precision would never
    // match its own copy on the server and would be rewritten on every refresh.
    private static DateTimeOffset ToWholeUtcSecond(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Ticks - utc.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
    }

    private TimeZoneInfo ResolveTimezone(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            _logger.LogWarning("Unknown timezone '{Tz}', falling back to UTC", id);
            return TimeZoneInfo.Utc;
        }
    }
}
