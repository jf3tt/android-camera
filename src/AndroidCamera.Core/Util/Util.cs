using System.Text;

namespace AndroidCamera.Core;

/// <summary>Keeps the last characters written to it, to quote a child process's diagnostics in an error message.</summary>
public sealed class TailBuffer(int max)
{
    private readonly object _gate = new();
    private string _buf = "";

    public void Append(string text)
    {
        lock (_gate)
        {
            var s = _buf + text;
            _buf = s.Length > max ? s[^max..] : s;
        }
    }

    public void AppendLine(string line) => Append(line + "\n");

    /// <summary>The last non-empty line written.</summary>
    public string LastLine()
    {
        lock (_gate) return LastLineOf(_buf);
    }

    public static string LastLineOf(string s)
    {
        var lines = s.Trim().Split('\n');
        return lines[^1].Trim();
    }
}

/// <summary>Counts the bytes read, so statistics can show the bitrate of the compressed input.</summary>
public sealed class CountingStream(Stream inner, Action<long> onRead) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        var n = inner.Read(buffer, offset, count);
        onRead(n);
        return n;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var n = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        onRead(n);
        return n;
    }
}

public static class Waiting
{
    /// <summary>Waits for <paramref name="delay"/>; false means the token ended first.</summary>
    public static async Task<bool> SleepAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Polls <paramref name="condition"/> every interval until it holds (true) or the token ends (false).</summary>
    public static async Task<bool> WaitForAsync(TimeSpan interval, Func<bool> condition, CancellationToken ct)
    {
        while (!condition())
            if (!await SleepAsync(interval, ct).ConfigureAwait(false)) return false;
        return true;
    }

    /// <summary>A condition that holds once <paramref name="inUse"/> has been false for <paramref name="duration"/>.</summary>
    public static Func<bool> UnusedFor(Func<bool> inUse, TimeSpan duration)
    {
        long? since = null;
        return () =>
        {
            if (inUse()) { since = null; return false; }
            if (since is null) { since = System.Diagnostics.Stopwatch.GetTimestamp(); return false; }
            return System.Diagnostics.Stopwatch.GetElapsedTime(since.Value) >= duration;
        };
    }
}
