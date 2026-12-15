namespace AndroidCamera.Core;

public sealed record StreamStats(double Fps, double Kbps, int Uptime);

/// <summary>Turns monotonic counters into per-second rates, refreshed once a second.</summary>
public sealed class RateMeter
{
    private DateTimeOffset _at;
    private bool _hasAt;
    private long _frames, _bytes;
    private StreamStats? _last;

    /// <param name="sinceUnixNanos">When the current connection delivered its first frame, 0 if none.</param>
    public StreamStats? Sample(DateTimeOffset now, long sinceUnixNanos, long frames, long bytes)
    {
        if (sinceUnixNanos == 0)
        {
            _last = null;
            (_at, _hasAt, _frames, _bytes) = (now, true, frames, bytes);
            return null;
        }
        if (!_hasAt || now - _at >= TimeSpan.FromSeconds(1))
        {
            if (_hasAt)
            {
                var secs = (now - _at).TotalSeconds;
                _last = new StreamStats(
                    Math.Round((frames - _frames) / secs * 10, MidpointRounding.AwayFromZero) / 10,
                    Math.Round((bytes - _bytes) * 8 / secs / 1000, MidpointRounding.AwayFromZero), 0);
            }
            (_at, _hasAt, _frames, _bytes) = (now, true, frames, bytes);
        }
        if (_last is null) return null;
        var since = DateTimeOffset.UnixEpoch.AddTicks(sinceUnixNanos / 100);
        return _last with { Uptime = (int)Math.Max(0, (now - since).TotalSeconds) };
    }
}
