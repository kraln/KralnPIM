namespace PIM.Server.Services;

/// <summary>
/// One-shot signal that the initial provider authentication pass has finished.
/// The sync scheduler waits on this before its first cycle so it never touches a
/// provider that hasn't authenticated yet (e.g. a CalDAV free/busy sink, which is
/// authenticated out-of-band from the per-account calendar providers).
/// </summary>
public sealed class AuthenticationGate
{
    private readonly TaskCompletionSource _ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task WaitAsync() => _ready.Task;

    public void MarkComplete() => _ready.TrySetResult();
}
