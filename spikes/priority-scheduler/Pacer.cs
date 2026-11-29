using System.Diagnostics;

namespace FloodgatePrioritySpike;

/// <summary>
/// Spaces packets so the average rate equals the current rate. Each packet gets a departure slot; if the
/// slot is too far away the packet is dropped (tail drop), which makes TCP slow down. The rate can change at any time.
/// </summary>
internal sealed class Pacer
{
    private readonly object _lock = new();
    private readonly long _maxQueueTicks;
    private double _ticksPerByte;
    private long _nextFree;

    public Pacer(long bytesPerSecond, double maxQueueSeconds)
    {
        _ticksPerByte = (double)Stopwatch.Frequency / bytesPerSecond;
        _maxQueueTicks = (long)(maxQueueSeconds * Stopwatch.Frequency);
        _nextFree = Stopwatch.GetTimestamp();
    }

    public void SetRate(long bytesPerSecond)
    {
        if (bytesPerSecond < 1024) { bytesPerSecond = 1024; }
        lock (_lock)
        {
            _ticksPerByte = (double)Stopwatch.Frequency / bytesPerSecond;
        }
    }

    public bool TryReserve(int bytes, out long releaseAtTicks)
    {
        long now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            long start = Math.Max(now, _nextFree);
            if (start - now > _maxQueueTicks)
            {
                releaseAtTicks = 0;
                return false;
            }
            _nextFree = start + (long)(bytes * _ticksPerByte);
            releaseAtTicks = start;
            return true;
        }
    }
}
