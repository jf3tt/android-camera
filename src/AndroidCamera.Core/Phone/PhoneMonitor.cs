using AndroidCamera.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Core;

/// <summary>Tracks the Android phone's identity, battery and cameras.</summary>
public sealed class PhoneMonitor : IAsyncDisposable
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(20);

    private readonly IAndroidTools _tools;
    private readonly Func<bool> _active;
    private readonly ILogger _log;
    private readonly TimeSpan _interval;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private Task? _loop;
    private PhoneInfo? _info;
    private CameraList? _cameras;
    private int _listing;

    /// <summary>Called each time the phone becomes hot.</summary>
    public event Action<PhoneInfo>? BecameHot;

    /// <param name="active">Whether an Android source is selected.</param>
    public PhoneMonitor(IAndroidTools tools, Func<bool> active, ILogger<PhoneMonitor> log, TimeSpan? interval = null)
    {
        _tools = tools;
        _active = active;
        _log = log;
        _interval = interval ?? PollInterval;
    }

    public PhoneInfo? Info => Volatile.Read(ref _info);
    public CameraList? Cameras => Volatile.Read(ref _cameras);

    /// <summary>Polls the phone every <see cref="PollInterval"/>, or sooner after <see cref="Refresh"/>.</summary>
    public void Start() => _loop ??= Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        var wasHot = false;
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            var info = await PollAsync(ct).ConfigureAwait(false);
            Volatile.Write(ref _info, info);
            var hot = info is { IsHot: true };
            if (hot && !wasHot) BecameHot?.Invoke(info!);
            wasHot = hot;
            try { await _wake.WaitAsync(_interval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task<PhoneInfo?> PollAsync(CancellationToken ct)
    {
        if (!_active()) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var output = await _tools.RunAdbAsync(cts.Token, "shell", PhoneParsing.InfoScript).ConfigureAwait(false);
            return PhoneParsing.TryParsePhoneInfo(output, out var info) ? info : null;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogDebug("Phone poll failed: {Reason}", e.Message);
            return null;
        }
    }

    /// <summary>Asks for an immediate poll.</summary>
    public void Refresh()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    /// <summary>Reads the phone's cameras in the background; one listing at a time.</summary>
    public void ListCameras()
    {
        if (Interlocked.CompareExchange(ref _listing, 1, 0) != 0) return;
        var previous = Cameras;
        Volatile.Write(ref _cameras, new CameraList(previous?.Cameras ?? [], Loading: true));
        _ = Task.Run(async () =>
        {
            try
            {
                var listing = await _tools.ListAsync("--list-camera-sizes", _cts.Token).ConfigureAwait(false);
                var cams = PhoneParsing.ParseCameraList(listing.Text);
                var error = "";
                if (listing.Error is not null && cams.Count == 0) error = listing.Error;
                else if (cams.Count == 0) error = Messages.NoCameras;
                if (error != "") _log.LogWarning("Cameras: {Error}", error);
                Volatile.Write(ref _cameras, new CameraList(cams, error));
            }
            catch (OperationCanceledException)
            {
                Volatile.Write(ref _cameras, new CameraList([], ""));
            }
            catch (Exception e)
            {
                _log.LogWarning(e, "Cameras: listing failed");
                Volatile.Write(ref _cameras, new CameraList([], e.Message));
            }
            finally
            {
                Volatile.Write(ref _listing, 0);
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        _cts.Dispose();
    }
}
