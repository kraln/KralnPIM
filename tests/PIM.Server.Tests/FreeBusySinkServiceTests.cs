using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using PIM.Core.Config;
using PIM.Core.Data;
using PIM.Core.Models;
using PIM.Core.Providers;
using PIM.Server.Registration;
using PIM.Server.Services;

namespace PIM.Server.Tests;

public class FreeBusySinkServiceTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 5, 11, 9, 0, 0, TimeSpan.Zero);

    private static CalendarEvent Event(
        string id, DateTimeOffset start, DateTimeOffset end,
        bool allDay = false, EventStatus status = EventStatus.Confirmed,
        string accountId = "acc-1", string calendarId = "cal-source",
        Transparency transparency = Transparency.Busy,
        bool isFreeBusyBlock = false) =>
        new(id, accountId, calendarId, "Source", null, start, end, allDay, null, [], null, status, transparency,
            isFreeBusyBlock);

    private static BusyBlock Block(DateTimeOffset start, DateTimeOffset end) => new(start, end);

    private static SinkBlock Marked(string id, BusyBlock block, string title = "Busy") => new(id, block.Start, block.End, title, block);

    [Fact]
    public void Coalesce_OverlappingEventsMergeIntoOneBlock()
    {
        var events = new[]
        {
            Event("a", BaseTime, BaseTime.AddHours(1)),
            Event("b", BaseTime.AddMinutes(30), BaseTime.AddHours(2)),
        };

        var blocks = FreeBusySinkService.Coalesce(events, TimeZoneInfo.Utc);

        Assert.Single(blocks);
        Assert.Equal(BaseTime, blocks[0].Start);
        Assert.Equal(BaseTime.AddHours(2), blocks[0].End);
    }

    [Fact]
    public void Coalesce_AdjacentEventsWithinFiveMinutes_Bridge()
    {
        var events = new[]
        {
            Event("a", BaseTime, BaseTime.AddHours(1)),
            Event("b", BaseTime.AddHours(1).AddMinutes(4), BaseTime.AddHours(2)),
        };

        var blocks = FreeBusySinkService.Coalesce(events, TimeZoneInfo.Utc);

        Assert.Single(blocks);
        Assert.Equal(BaseTime, blocks[0].Start);
        Assert.Equal(BaseTime.AddHours(2), blocks[0].End);
    }

    [Fact]
    public void Coalesce_GapsLargerThanFiveMinutes_StayDistinct()
    {
        var events = new[]
        {
            Event("a", BaseTime, BaseTime.AddHours(1)),
            Event("b", BaseTime.AddHours(1).AddMinutes(6), BaseTime.AddHours(2)),
        };

        var blocks = FreeBusySinkService.Coalesce(events, TimeZoneInfo.Utc);

        Assert.Equal(2, blocks.Count);
    }

    [Fact]
    public void Coalesce_AllDayEvent_ExpandsToFullDayInLocalTz()
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var allDay = Event(
            "a",
            new DateTimeOffset(2026, 5, 11, 0, 0, 0, tz.GetUtcOffset(new DateTime(2026, 5, 11))),
            new DateTimeOffset(2026, 5, 12, 0, 0, 0, tz.GetUtcOffset(new DateTime(2026, 5, 12))),
            allDay: true);

        var blocks = FreeBusySinkService.Coalesce([allDay], tz);

        Assert.Single(blocks);
        Assert.Equal(24, (blocks[0].End - blocks[0].Start).TotalHours);
    }

    [Fact]
    public void Coalesce_OutOfOrderInput_StillProducesSortedMergedBlocks()
    {
        var events = new[]
        {
            Event("c", BaseTime.AddHours(4), BaseTime.AddHours(5)),
            Event("a", BaseTime, BaseTime.AddHours(1)),
            Event("b", BaseTime.AddMinutes(30), BaseTime.AddHours(2)),
        };

        var blocks = FreeBusySinkService.Coalesce(events, TimeZoneInfo.Utc);

        Assert.Equal(2, blocks.Count);
        Assert.Equal(BaseTime, blocks[0].Start);
        Assert.Equal(BaseTime.AddHours(2), blocks[0].End);
        Assert.Equal(BaseTime.AddHours(4), blocks[1].Start);
    }

    [Fact]
    public void Coalesce_SubSecondBoundaries_RoundToWholeUtcSeconds()
    {
        var start = new DateTimeOffset(2026, 5, 11, 11, 0, 0, TimeSpan.FromHours(2)).AddMilliseconds(400);

        var blocks = FreeBusySinkService.Coalesce([Event("a", start, start.AddHours(1))], TimeZoneInfo.Utc);

        Assert.Equal(BaseTime, blocks[0].Start);
        Assert.Equal(TimeSpan.Zero, blocks[0].Start.Offset);
    }

    [Fact]
    public void PlanReconcile_SinkMatchesDesired_PlansNothing()
    {
        var block = Block(BaseTime, BaseTime.AddHours(1));

        var plan = FreeBusySinkService.PlanReconcile([block], "Busy", [Marked("e1", block)]);

        Assert.Empty(plan.ToDelete);
        Assert.Empty(plan.ToCreate);
    }

    [Fact]
    public void PlanReconcile_NewSourceEvent_CreatesOnlyThatBlock()
    {
        var kept = Block(BaseTime, BaseTime.AddHours(1));
        var added = Block(BaseTime.AddHours(3), BaseTime.AddHours(4));

        var plan = FreeBusySinkService.PlanReconcile([kept, added], "Busy", [Marked("e1", kept)]);

        Assert.Empty(plan.ToDelete);
        Assert.Equal([added], plan.ToCreate);
    }

    [Fact]
    public void PlanReconcile_SourceEventGone_DeletesOnlyItsBlock()
    {
        var kept = Block(BaseTime, BaseTime.AddHours(1));
        var stale = Block(BaseTime.AddHours(3), BaseTime.AddHours(4));

        var plan = FreeBusySinkService.PlanReconcile([kept], "Busy", [Marked("e1", kept), Marked("e2", stale)]);

        Assert.Equal(["e2"], plan.ToDelete);
        Assert.Empty(plan.ToCreate);
    }

    [Fact]
    public void PlanReconcile_DuplicateMarkedBlocks_KeepsOneDeletesRest()
    {
        var block = Block(BaseTime, BaseTime.AddHours(1));

        var plan = FreeBusySinkService.PlanReconcile([block], "Busy", [Marked("e1", block), Marked("e2", block)]);

        Assert.Equal(["e2"], plan.ToDelete);
        Assert.Empty(plan.ToCreate);
    }

    [Fact]
    public void PlanReconcile_BlockMovedByHand_DeletesAndRecreates()
    {
        var block = Block(BaseTime, BaseTime.AddHours(1));
        var moved = new SinkBlock("e1", BaseTime.AddHours(2), BaseTime.AddHours(3), "Busy", block);

        var plan = FreeBusySinkService.PlanReconcile([block], "Busy", [moved]);

        Assert.Equal(["e1"], plan.ToDelete);
        Assert.Equal([block], plan.ToCreate);
    }

    [Fact]
    public void PlanReconcile_TitleChanged_RewritesBlock()
    {
        var block = Block(BaseTime, BaseTime.AddHours(1));

        var plan = FreeBusySinkService.PlanReconcile([block], "Jeff busy", [Marked("e1", block, title: "Busy")]);

        Assert.Equal(["e1"], plan.ToDelete);
        Assert.Equal([block], plan.ToCreate);
    }

    [Fact]
    public void PlanReconcile_UnreadableMarker_DeletesEvent()
    {
        var block = Block(BaseTime, BaseTime.AddHours(1));
        var unreadable = new SinkBlock("e1", block.Start, block.End, "Busy", Marked: null);

        var plan = FreeBusySinkService.PlanReconcile([block], "Busy", [unreadable]);

        Assert.Equal(["e1"], plan.ToDelete);
        Assert.Equal([block], plan.ToCreate);
    }

    [Fact]
    public async Task RefreshAsync_NoSinks_DoesNothing()
    {
        var (svc, registry, calendarRepo, _) = BuildService();
        registry.Sinks.Returns(new List<SinkInfo>());

        await svc.RefreshAsync(CancellationToken.None);

        await calendarRepo.DidNotReceive().GetEventsInRangeAsync(
            Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefreshAsync_SinkUpToDate_ListsOnceAndWritesNothing()
    {
        var (svc, _, calendarRepo, sink) = BuildService();
        GivenSourceEvents(calendarRepo, Event("a", BaseTime, BaseTime.AddHours(1)));
        GivenSinkBlocks(sink, Marked("e1", Block(BaseTime, BaseTime.AddHours(1))));

        await svc.RefreshAsync(CancellationToken.None);

        await sink.Received(1).ListBlocksAsync("cal-sink", Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await sink.DidNotReceive().CreateBlockAsync(Arg.Any<string>(), Arg.Any<BusyBlock>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await sink.DidNotReceive().DeleteBlockAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefreshAsync_SourceChanged_DeletesStaleAndCreatesMissingWithTitle()
    {
        var (svc, registry, calendarRepo, sink) = BuildService();
        registry.Sinks.Returns(new List<SinkInfo> { new("acc-1", "cal-sink", sink, Title: "Jeff busy") });
        GivenSourceEvents(calendarRepo, Event("a", BaseTime, BaseTime.AddHours(1)), Event("b", BaseTime.AddHours(3), BaseTime.AddHours(4)));
        GivenSinkBlocks(sink,
            Marked("keep", Block(BaseTime, BaseTime.AddHours(1)), "Jeff busy"),
            Marked("stale", Block(BaseTime.AddHours(6), BaseTime.AddHours(7)), "Jeff busy"));

        await svc.RefreshAsync(CancellationToken.None);

        await sink.Received(1).DeleteBlockAsync("cal-sink", "stale", Arg.Any<CancellationToken>());
        await sink.DidNotReceive().DeleteBlockAsync("cal-sink", "keep", Arg.Any<CancellationToken>());
        await sink.Received(1).CreateBlockAsync("cal-sink", Block(BaseTime.AddHours(3), BaseTime.AddHours(4)), "Jeff busy", Arg.Any<CancellationToken>());
        await sink.Received(1).CreateBlockAsync(Arg.Any<string>(), Arg.Any<BusyBlock>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefreshAsync_DefaultTitle_IsBusy()
    {
        var (svc, _, calendarRepo, sink) = BuildService();
        GivenSourceEvents(calendarRepo, Event("a", BaseTime, BaseTime.AddHours(1)));

        await svc.RefreshAsync(CancellationToken.None);

        await sink.Received(1).CreateBlockAsync("cal-sink", Arg.Any<BusyBlock>(), "Busy", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefreshAsync_Window_StartsAtLocalMidnightToday()
    {
        var (svc, _, calendarRepo, sink) = BuildService();

        await svc.RefreshAsync(CancellationToken.None);

        var midnight = new DateTimeOffset(Now.Date, TimeSpan.Zero);
        await calendarRepo.Received(1).GetEventsInRangeAsync(midnight, Arg.Any<DateTimeOffset>(), null, Arg.Any<CancellationToken>());
        await sink.Received(1).ListBlocksAsync("cal-sink", midnight, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefreshAsync_SourceEventsOnSinkCalendar_AreExcluded()
    {
        var (svc, _, calendarRepo, sink) = BuildService();
        GivenSourceEvents(calendarRepo,
            Event("a", BaseTime, BaseTime.AddHours(1)),
            Event("family", BaseTime.AddHours(3), BaseTime.AddHours(4), calendarId: "cal-sink"));

        await svc.RefreshAsync(CancellationToken.None);

        await sink.Received(1).CreateBlockAsync("cal-sink", Block(BaseTime, BaseTime.AddHours(1)), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await sink.Received(1).CreateBlockAsync(Arg.Any<string>(), Arg.Any<BusyBlock>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefreshAsync_CancelledSourceEvents_AreExcluded()
    {
        var (svc, _, calendarRepo, sink) = BuildService();
        GivenSourceEvents(calendarRepo,
            Event("a", BaseTime, BaseTime.AddHours(1)),
            Event("b", BaseTime.AddHours(2), BaseTime.AddHours(3), status: EventStatus.Cancelled));

        await svc.RefreshAsync(CancellationToken.None);

        await sink.Received(1).CreateBlockAsync(Arg.Any<string>(), Arg.Any<BusyBlock>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefreshAsync_FreeBusyBlockEvents_AreExcluded()
    {
        var (svc, _, calendarRepo, sink) = BuildService();
        GivenSourceEvents(calendarRepo,
            Event("a", BaseTime, BaseTime.AddHours(1)),
            Event("block", BaseTime.AddHours(2), BaseTime.AddHours(3), isFreeBusyBlock: true));

        await svc.RefreshAsync(CancellationToken.None);

        await sink.Received(1).CreateBlockAsync("cal-sink", Block(BaseTime, BaseTime.AddHours(1)), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await sink.Received(1).CreateBlockAsync(Arg.Any<string>(), Arg.Any<BusyBlock>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefreshAsync_FreeSourceEvents_AreExcluded()
    {
        var (svc, _, calendarRepo, sink) = BuildService();
        GivenSourceEvents(calendarRepo,
            Event("a", BaseTime, BaseTime.AddHours(1)),
            Event("birthday", BaseTime.AddHours(2), BaseTime.AddHours(3), transparency: Transparency.Free));

        await svc.RefreshAsync(CancellationToken.None);

        await sink.Received(1).CreateBlockAsync(Arg.Any<string>(), Arg.Any<BusyBlock>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefreshAsync_IgnoreAllDaySink_ExcludesAllDayEvents()
    {
        var (svc, registry, calendarRepo, sink) = BuildService();
        registry.Sinks.Returns(new List<SinkInfo> { new("acc-1", "cal-sink", sink, IgnoreAllDay: true) });
        var allDayStart = new DateTimeOffset(2026, 5, 11, 0, 0, 0, TimeSpan.Zero);
        GivenSourceEvents(calendarRepo,
            Event("timed", BaseTime, BaseTime.AddHours(1)),
            Event("allday", allDayStart, allDayStart.AddDays(1), allDay: true));

        await svc.RefreshAsync(CancellationToken.None);

        await sink.Received(1).CreateBlockAsync("cal-sink", Block(BaseTime, BaseTime.AddHours(1)), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await sink.Received(1).CreateBlockAsync(Arg.Any<string>(), Arg.Any<BusyBlock>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefreshAsync_SinkRequiresReauth_OtherSinksStillRefreshed()
    {
        var (svc, registry, calendarRepo, sinkB) = BuildService();
        var sinkA = Substitute.For<IFreeBusySink>();
        registry.Sinks.Returns(new List<SinkInfo> { new("acc-1", "cal-a", sinkA), new("acc-2", "cal-b", sinkB) });
        GivenSourceEvents(calendarRepo, Event("a", BaseTime, BaseTime.AddHours(1)));
        sinkA.ListBlocksAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Throws(new ReauthorizationRequiredException("acc-1"));

        await svc.RefreshAsync(CancellationToken.None);

        await sinkB.Received(1).CreateBlockAsync("cal-b", Arg.Any<BusyBlock>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefreshAsync_SinkTimesOut_OtherSinksStillRefreshed()
    {
        var (svc, registry, calendarRepo, sinkB) = BuildService();
        var sinkA = Substitute.For<IFreeBusySink>();
        registry.Sinks.Returns(new List<SinkInfo> { new("acc-1", "cal-a", sinkA), new("acc-2", "cal-b", sinkB) });
        GivenSourceEvents(calendarRepo, Event("a", BaseTime, BaseTime.AddHours(1)));
        sinkA.CreateBlockAsync(Arg.Any<string>(), Arg.Any<BusyBlock>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Throws(new TaskCanceledException("HttpClient timeout"));

        await svc.RefreshAsync(CancellationToken.None);

        await sinkB.Received(1).CreateBlockAsync("cal-b", Arg.Any<BusyBlock>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefreshAsync_HostCancelled_Propagates()
    {
        var (svc, _, calendarRepo, sink) = BuildService();
        GivenSourceEvents(calendarRepo, Event("a", BaseTime, BaseTime.AddHours(1)));
        using var cts = new CancellationTokenSource();
        sink.ListBlocksAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns<List<SinkBlock>>(_ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svc.RefreshAsync(cts.Token));
    }

    private static readonly DateTimeOffset Now = new(2026, 5, 11, 7, 30, 0, TimeSpan.Zero);

    private static void GivenSourceEvents(ICalendarRepository repo, params CalendarEvent[] events) =>
        repo.GetEventsInRangeAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), null, Arg.Any<CancellationToken>())
            .Returns(events.ToList());

    private static void GivenSinkBlocks(IFreeBusySink sink, params SinkBlock[] blocks) =>
        sink.ListBlocksAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(blocks.ToList());

    private static (FreeBusySinkService Svc, ProviderRegistry Registry, ICalendarRepository CalRepo, IFreeBusySink Sink) BuildService()
    {
        var registry = Substitute.For<ProviderRegistry>(NullLogger<ProviderRegistry>.Instance);
        var calendarRepo = Substitute.For<ICalendarRepository>();
        var sink = Substitute.For<IFreeBusySink>();
        GivenSinkBlocks(sink);
        GivenSourceEvents(calendarRepo);

        registry.Sinks.Returns(new List<SinkInfo> { new("acc-1", "cal-sink", sink) });

        var svc = new FreeBusySinkService(registry, calendarRepo, BuildPimConfig(),
            new FixedTimeProvider(Now), NullLogger<FreeBusySinkService>.Instance);

        return (svc, registry, calendarRepo, sink);
    }

    private static PimConfig BuildPimConfig() => new(
        [],
        new UiConfig("UTC", null),
        new SystemConfig(null, "open-meteo"),
        new StorageConfig("test.db", "/tmp/attach", 6, 6),
        new ServerConfig("127.0.0.1", 9400, 9401));

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
