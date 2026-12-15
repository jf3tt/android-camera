namespace AndroidCamera.Infrastructure.Updates;

/// <summary>
/// A named event Setup sets before it replaces the files (installer/AndroidCamera.iss, PrepareToInstall), so the running app
/// stops the stream and exits cleanly instead of being killed. Setup still stops whatever is left after a few seconds.
/// The name is per Windows session (Local\), and only processes of the same user (or administrators) can set it.
/// </summary>
public sealed class UpdateQuitSignal : IDisposable
{
    public const string Name = @"Local\AndroidUsbCameraQuitForSetup";

    private readonly EventWaitHandle _event;
    private readonly RegisteredWaitHandle _wait;

    public UpdateQuitSignal(Action quit)
    {
        _event = new EventWaitHandle(false, EventResetMode.ManualReset, Name);
        _event.Reset(); // a leftover signal from an earlier Setup must not close this run
        _wait = ThreadPool.RegisterWaitForSingleObject(_event, (_, _) => quit(), null, Timeout.Infinite, executeOnlyOnce: true);
    }

    public void Dispose()
    {
        _wait.Unregister(null);
        _event.Dispose();
    }
}
