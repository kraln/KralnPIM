using PIM.Core.Data;
using PIM.Core.Models;
using PIM.Core.Providers;
using PIM.Server.Models;
using PIM.Server.Registration;
using PIM.Server.Services;
using PIM.Server.WebSocket;

namespace PIM.Server.Api;

internal static class CalendarEndpoints
{
    internal static void MapCalendarEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/calendar/events");

        group.MapGet("/", async (
            ICalendarRepository repo,
            DateTimeOffset? start,
            DateTimeOffset? end,
            string? accountId,
            CancellationToken ct) =>
        {
            var rangeStart = start ?? DateTimeOffset.UtcNow.Date;
            var rangeEnd = end ?? rangeStart.AddDays(7);
            var events = await repo.GetEventsInRangeAsync(rangeStart, rangeEnd, accountId, ct);
            return Results.Ok(events);
        });

        group.MapPost("/", async (
            CalendarEvent evt,
            ICalendarRepository repo,
            ProviderRegistry registry,
            AccountStatusTracker tracker,
            WebSocketBroadcaster broadcaster,
            CancellationToken ct) =>
        {
            if (!tracker.IsOnline(evt.AccountId))
                return Results.Json(new ErrorResponse($"Account '{evt.AccountId}' is offline."),
                    ServerJsonContext.Default.ErrorResponse, statusCode: 503);

            var provider = FindCalendarProvider(registry, evt.AccountId, evt.CalendarId);
            if (provider is null)
                return Results.Json(new ErrorResponse($"No calendar provider for calendar '{evt.CalendarId}'."),
                    ServerJsonContext.Default.ErrorResponse, statusCode: 404);

            var assignedId = await provider.CreateEventAsync(evt, ct);
            var stored = evt with { EventId = assignedId };
            await repo.UpsertEventsAsync([stored], ct);
            await broadcaster.BroadcastAsync(new CalendarSyncEvent(stored.AccountId, 1), ct);
            return Results.Created($"/api/calendar/events/{stored.EventId}", stored);
        });

        group.MapPut("/{eventId}", async (
            string eventId,
            CalendarEvent evt,
            ICalendarRepository repo,
            ProviderRegistry registry,
            AccountStatusTracker tracker,
            WebSocketBroadcaster broadcaster,
            CancellationToken ct) =>
        {
            if (!tracker.IsOnline(evt.AccountId))
                return Results.Json(new ErrorResponse($"Account '{evt.AccountId}' is offline."),
                    ServerJsonContext.Default.ErrorResponse, statusCode: 503);

            var provider = FindCalendarProvider(registry, evt.AccountId, evt.CalendarId);
            if (provider is null)
                return Results.Json(new ErrorResponse($"No calendar provider for calendar '{evt.CalendarId}'."),
                    ServerJsonContext.Default.ErrorResponse, statusCode: 404);

            await provider.UpdateEventAsync(evt, ct);
            await repo.UpsertEventsAsync([evt], ct);
            await broadcaster.BroadcastAsync(new CalendarSyncEvent(evt.AccountId, 1), ct);
            return Results.Ok(evt);
        });

        group.MapDelete("/{eventId}", async (
            string eventId,
            ICalendarRepository repo,
            ProviderRegistry registry,
            AccountStatusTracker tracker,
            WebSocketBroadcaster broadcaster,
            CancellationToken ct) =>
        {
            // Look up the event to find its account
            var now = DateTimeOffset.UtcNow;
            var events = await repo.GetEventsInRangeAsync(now.AddYears(-2), now.AddYears(2), ct: ct);
            var evt = events.FirstOrDefault(e => e.EventId == eventId);

            if (evt is null)
                return Results.Json(new ErrorResponse("Event not found."),
                    ServerJsonContext.Default.ErrorResponse, statusCode: 404);

            if (!tracker.IsOnline(evt.AccountId))
                return Results.Json(new ErrorResponse($"Account '{evt.AccountId}' is offline."),
                    ServerJsonContext.Default.ErrorResponse, statusCode: 503);

            var provider = FindCalendarProvider(registry, evt.AccountId, evt.CalendarId);
            if (provider is not null)
                await provider.DeleteEventAsync(eventId, ct);

            await repo.DeleteEventAsync(eventId, ct);
            await broadcaster.BroadcastAsync(new CalendarSyncEvent(evt.AccountId, 1), ct);
            return Results.NoContent();
        });
    }

    private static ICalendarProvider? FindCalendarProvider(
        ProviderRegistry registry, string accountId, string calendarId)
    {
        var providers = registry.GetCalendarProviders(accountId);
        return providers.FirstOrDefault(p => p.CalendarId == calendarId)
            ?? providers.FirstOrDefault(p => string.IsNullOrEmpty(p.CalendarId));
    }
}
