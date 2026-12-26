using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PIM.Core.Data;
using PIM.Core.Models;
using PIM.Sync.CalDav;

namespace PIM.Sync.CalDav.Tests;

public class CalDavFreeBusySinkTests
{
    private const string CalendarUrl = "https://dav.example.com/user/busyfree/";

    private static readonly BusyBlock Block = new(
        new DateTimeOffset(2026, 11, 9, 9, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2026, 11, 9, 10, 0, 0, TimeSpan.Zero));

    private const string OrdinaryEvent = """
        BEGIN:VCALENDAR
        VERSION:2.0
        PRODID:-//test//EN
        BEGIN:VEVENT
        UID:dentist
        SUMMARY:Dentist
        DTSTART:20261109T120000Z
        DTEND:20261109T130000Z
        END:VEVENT
        END:VCALENDAR
        """;

    [Fact]
    public async Task ListBlocksAsync_ReturnsOnlyMarkedEventsKeyedByHref()
    {
        var provider = await CreateProviderAsync(ReportResponse(
            ("/user/busyfree/kralnpim-fb-1.ics", CalDavEventMapper.ToFreeBusyICalendar("kralnpim-fb-1", Block, "Busy")),
            ("/user/busyfree/dentist.ics", OrdinaryEvent)));

        var blocks = await provider.ListBlocksAsync("busyfree", Block.Start, Block.End, CancellationToken.None);

        var block = Assert.Single(blocks);
        Assert.Equal("/user/busyfree/kralnpim-fb-1.ics", block.EventId);
        Assert.Equal(Block, block.Marked);
    }

    [Fact]
    public async Task SyncEventsAsync_FullSync_IncludesMarkedBlocksWithFlag()
    {
        var provider = await CreateProviderAsync(ReportResponse(
            ("/user/busyfree/kralnpim-fb-1.ics", CalDavEventMapper.ToFreeBusyICalendar("kralnpim-fb-1", Block, "Busy")),
            ("/user/busyfree/dentist.ics", OrdinaryEvent)));

        var result = await provider.SyncEventsAsync(Block.Start, Block.End.AddDays(1), CancellationToken.None);

        Assert.Equal(2, result.Upserted.Count);
        Assert.True(result.Upserted.Single(e => e.EventId == "kralnpim-fb-1").IsFreeBusyBlock);
        Assert.False(result.Upserted.Single(e => e.EventId == "dentist").IsFreeBusyBlock);
    }

    [Fact]
    public async Task DeleteBlockAsync_DeletesTheListedHref()
    {
        var requests = new List<HttpRequestMessage>();
        var provider = await CreateProviderAsync("<multistatus xmlns=\"DAV:\"/>", requests);

        await provider.DeleteBlockAsync("busyfree", "/user/busyfree/kralnpim-fb-1.ics", CancellationToken.None);

        var delete = Assert.Single(requests, r => r.Method == HttpMethod.Delete);
        Assert.Equal("https://dav.example.com/user/busyfree/kralnpim-fb-1.ics", delete.RequestUri!.ToString());
    }

    [Fact]
    public async Task CreateBlockAsync_PutsMarkedEventUnderKralnpimHref()
    {
        var requests = new List<HttpRequestMessage>();
        var bodies = new List<string>();
        var provider = await CreateProviderAsync("<multistatus xmlns=\"DAV:\"/>", requests, bodies);

        await provider.CreateBlockAsync("busyfree", Block, "Jeff busy", CancellationToken.None);

        var putIndex = requests.FindIndex(r => r.Method == HttpMethod.Put);
        Assert.StartsWith("https://dav.example.com/user/busyfree/kralnpim-fb-", requests[putIndex].RequestUri!.ToString());
        Assert.Contains("X-KRALNPIM-FREEBUSY:20261109T090000Z/20261109T100000Z", bodies[putIndex]);
    }

    [Fact]
    public async Task ListBlocksAsync_OtherCalendarId_Throws()
    {
        var provider = await CreateProviderAsync("<multistatus xmlns=\"DAV:\"/>");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.ListBlocksAsync("personal", Block.Start, Block.End, CancellationToken.None));
    }

    private static string ReportResponse(params (string Href, string Ics)[] items)
    {
        var sb = new StringBuilder("<?xml version=\"1.0\"?><d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\">");
        foreach (var (href, ics) in items)
            sb.Append($"<d:response><d:href>{href}</d:href><d:propstat><d:prop><d:getetag>\"e\"</d:getetag>" +
                      $"<c:calendar-data>{System.Security.SecurityElement.Escape(ics)}</c:calendar-data></d:prop></d:propstat></d:response>");
        return sb.Append("</d:multistatus>").ToString();
    }

    private static async Task<CalDavCalendarProvider> CreateProviderAsync(
        string reportXml, List<HttpRequestMessage>? requests = null, List<string>? bodies = null)
    {
        var handler = new RecordingHandler(async request =>
        {
            requests?.Add(request);
            bodies?.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync());
            var body = request.Method.Method switch
            {
                "PROPFIND" => "<?xml version=\"1.0\"?><d:multistatus xmlns:d=\"DAV:\" xmlns:cs=\"http://calendarserver.org/ns/\">" +
                              "<d:response><d:href>/user/busyfree/</d:href><d:propstat><d:prop><cs:getctag>c1</cs:getctag></d:prop></d:propstat></d:response></d:multistatus>",
                "REPORT" => reportXml,
                _ => "",
            };
            return new HttpResponseMessage(HttpStatusCode.MultiStatus) { Content = new StringContent(body) };
        });

        var authRepo = Substitute.For<IAuthRepository>();
        authRepo.GetImapPasswordAsync("acc", Arg.Any<CancellationToken>()).Returns("pw");
        var provider = new CalDavCalendarProvider("acc", "busyfree", CalendarUrl, "user", authRepo,
            Substitute.For<ISyncStateRepository>(), new HttpClient(handler), NullLogger<CalDavCalendarProvider>.Instance);
        await provider.AuthenticateAsync(CancellationToken.None);
        return provider;
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }
}
