using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PIM.Core;
using PIM.Core.Data;
using PIM.Core.Providers;

namespace PIM.Sync.Graph.Tests;

public class GraphAuthProviderTests
{
    [Fact]
    public async Task GetAccessTokenAsync_NoStoredToken_ThrowsReauthorizationRequired()
    {
        var authRepo = Substitute.For<IAuthRepository>();
        authRepo.GetOAuthTokenAsync("o365-personal", Arg.Any<CancellationToken>())
            .Returns((PIM.Core.Models.OAuthToken?)null);

        var provider = new GraphAuthProvider(
            "o365-personal",
            DefaultCredentials.Office365.ClientId,
            DefaultCredentials.Office365.TenantId,
            authRepo,
            NullLogger.Instance);

        await Assert.ThrowsAsync<ReauthorizationRequiredException>(
            () => provider.GetAccessTokenAsync(CancellationToken.None));
    }
}
