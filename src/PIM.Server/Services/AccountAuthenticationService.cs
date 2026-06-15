using PIM.Server.Registration;

namespace PIM.Server.Services;

/// <summary>
/// Runs initial provider authentication off the startup path so a slow or hung provider
/// (e.g. dead network on OAuth refresh, unreachable IMAP host) cannot prevent Kestrel
/// from binding its listening sockets. Accounts surface as offline via AccountStatusTracker
/// until their first successful auth.
/// </summary>
public sealed class AccountAuthenticationService : BackgroundService
{
    private readonly ProviderRegistry _registry;
    private readonly AccountStatusTracker _statusTracker;
    private readonly AuthenticationGate _authGate;
    private readonly ILogger<AccountAuthenticationService> _logger;

    public AccountAuthenticationService(
        ProviderRegistry registry,
        AccountStatusTracker statusTracker,
        AuthenticationGate authGate,
        ILogger<AccountAuthenticationService> logger)
    {
        _registry = registry;
        _statusTracker = statusTracker;
        _authGate = authGate;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Starting background account authentication");
        try
        {
            await _registry.AuthenticateAllAsync(_statusTracker, stoppingToken);
        }
        finally
        {
            // Release the sync scheduler even if some providers failed to authenticate;
            // offline accounts surface via AccountStatusTracker and retry on later cycles.
            _authGate.MarkComplete();
        }
        _logger.LogInformation("Background account authentication complete");
    }
}
