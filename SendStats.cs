using System.Diagnostics;

namespace PixPlane;

/// <summary>
///     What a sender has settled on with its panel: the pacing it uses now, what it actually delivered
///     over the last second, how long the panel takes to acknowledge a frame, and what got lost.
///     Rates are averages over the last full window (about one second); they read 0 when nothing was
///     sent for a while. Counters run since the sender was opened.
/// </summary>
public sealed record PanelSendStats
{
    /// <summary>Pacing the sender uses now in Mbit/s; null when it does not pace (bursts instead).</summary>
    public double? PacingMbps { get; init; }

    /// <summary>Ceiling the adaptive pacing learned from losses in Mbit/s; null while no loss lowered it.</summary>
    public double? CeilingMbps { get; init; }

    /// <summary>Upper limit of the adaptive pacing in Mbit/s; null when it does not pace.</summary>
    public double? MaxMbps { get; init; }

    /// <summary>True when the sender sleeps between datagrams; false when it spins (Windows, or forced).</summary>
    public bool SleepPacing { get; init; }

    /// <summary>True while the panel acknowledges frames, so the sender waits for each ack.</summary>
    public bool FlowControl { get; init; }

    /// <summary>Frames sent per second (unchanged frames are not sent and do not count).</summary>
    public double Fps { get; init; }

    /// <summary>Pictures per second that were packed but not sent because nothing changed.</summary>
    public double UnchangedFps { get; init; }

    /// <summary>Key frames (all fragments) per second.</summary>
    public double KeyFps { get; init; }

    /// <summary>UDP payload actually sent, in Mbit/s.</summary>
    public double SentMbps { get; init; }

    /// <summary>Average time from the last datagram of a frame to the panel's ack, in ms; null without acks.</summary>
    public double? AckRttMs { get; init; }

    /// <summary>Longest ack round trip in the window, in ms; null without acks.</summary>
    public double? AckRttMaxMs { get; init; }

    /// <summary>Frames the panel acknowledged.</summary>
    public long Acks { get; init; }

    /// <summary>Frames without an ack in time (likely lost; the next one goes out as a key).</summary>
    public long AckTimeouts { get; init; }

    /// <summary>Key frames the panel asked for because it lost a delta.</summary>
    public long KeyRequests { get; init; }

    /// <summary>Frames not sent because nothing changed.</summary>
    public long Unchanged { get; init; }

    /// <summary>Frames sent.</summary>
    public long Frames { get; init; }

    /// <summary>Ack timeouts per second over the window.</summary>
    public double LossesPerSec { get; init; }

    /// <summary>Average time to turn a picture into the panel buffer and find what changed, in ms.</summary>
    public double? PackMs { get; init; }

    /// <summary>Average time the paced datagrams of a frame took to go out, in ms.</summary>
    public double? SendMs { get; init; }

    /// <summary>Average time spent waiting for the panel's ack before the next frame, in ms.</summary>
    public double? AckWaitMs { get; init; }
}

/// <summary>Senders that report <see cref="PanelSendStats"/>.</summary>
public interface IPanelSendStats
{
    /// <summary>A snapshot; safe to read from any thread.</summary>
    PanelSendStats GetStats();
}

/// <summary>
///     Counts frames, bytes, acks and losses on the sending thread and publishes a per-second window that
///     other threads read without a lock.
/// </summary>
internal sealed class SendMeter
{
    private const double WindowSec = 1.0;
    private const double StaleSec = 2.5;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _start;
    private long _frames, _keys, _bytes, _rttCount, _losses, _same;
    private double _rttSum, _rttMax;
    private long _acks, _timeouts, _keyRequests, _unchanged, _framesTotal;
    private double _packSum, _sendSum, _waitSum;
    private long _packN, _sendN, _waitN;
    private Window _published = new(0, 0, 0, 0, null, null, 0, null, null, null, -1e9);

    private sealed record Window(double Fps, double SameFps, double KeyFps, double Mbps, double? Rtt, double? RttMax, double LossesPerSec,
        double? Pack, double? Send, double? Wait, double At);

    /// <summary>Time spent packing one picture (sent or not).</summary>
    public void Pack(double ms)
    {
        Roll();
        _packSum += ms;
        _packN++;
    }

    /// <summary>Time the datagrams of one frame took to go out.</summary>
    public void Send(double ms)
    {
        _sendSum += ms;
        _sendN++;
    }

    /// <summary>Time spent waiting for one ack (or its timeout).</summary>
    public void Wait(double ms)
    {
        _waitSum += ms;
        _waitN++;
    }

    private static double? Avg(double sum, long n) => n > 0 ? sum / n : null;

    public double NowMs => _clock.Elapsed.TotalMilliseconds;

    public void Frame(long bytes, bool key)
    {
        Roll();
        _frames++;
        Interlocked.Increment(ref _framesTotal);
        _bytes += bytes;
        if (key) _keys++;
    }

    public void Ack(double rttMs)
    {
        Roll();
        Interlocked.Increment(ref _acks);
        if (rttMs < 0) return;
        _rttCount++;
        _rttSum += rttMs;
        if (rttMs > _rttMax) _rttMax = rttMs;
    }

    public void Timeout()
    {
        Roll();
        _losses++;
        Interlocked.Increment(ref _timeouts);
    }

    public void KeyRequest() => Interlocked.Increment(ref _keyRequests);

    public void Unchanged()
    {
        Roll();
        _same++;
        Interlocked.Increment(ref _unchanged);
    }

    public long Acks => Interlocked.Read(ref _acks);
    public long Timeouts => Interlocked.Read(ref _timeouts);
    public long KeyRequests => Interlocked.Read(ref _keyRequests);

    private void Roll()
    {
        var now = _clock.Elapsed.TotalSeconds;
        var span = now - _start;
        if (span < WindowSec) return;
        // a gap of several windows (nothing sent) averages over the whole gap, which is honest
        Volatile.Write(ref _published, new Window(
            _frames / span, _same / span, _keys / span, _bytes * 8.0 / span / 1_000_000.0,
            _rttCount > 0 ? _rttSum / _rttCount : null,
            _rttCount > 0 ? _rttMax : null,
            _losses / span, Avg(_packSum, _packN), Avg(_sendSum, _sendN), Avg(_waitSum, _waitN), now));
        _start = now;
        _frames = _keys = _bytes = _rttCount = _losses = _same = 0;
        _rttSum = _rttMax = 0;
        _packSum = _sendSum = _waitSum = 0;
        _packN = _sendN = _waitN = 0;
    }

    public PanelSendStats Snapshot(double? pacingMbps, double? ceilingMbps, double? maxMbps, bool flowControl, bool sleepPacing = false)
    {
        var w = Volatile.Read(ref _published);
        var fresh = _clock.Elapsed.TotalSeconds - w.At < StaleSec;
        return new PanelSendStats
        {
            PacingMbps = pacingMbps,
            CeilingMbps = ceilingMbps,
            MaxMbps = maxMbps,
            FlowControl = flowControl,
            SleepPacing = sleepPacing,
            Fps = fresh ? w.Fps : 0,
            UnchangedFps = fresh ? w.SameFps : 0,
            KeyFps = fresh ? w.KeyFps : 0,
            SentMbps = fresh ? w.Mbps : 0,
            AckRttMs = fresh ? w.Rtt : null,
            AckRttMaxMs = fresh ? w.RttMax : null,
            LossesPerSec = fresh ? w.LossesPerSec : 0,
            PackMs = fresh ? w.Pack : null,
            SendMs = fresh ? w.Send : null,
            AckWaitMs = fresh ? w.Wait : null,
            Acks = Acks,
            AckTimeouts = Timeouts,
            KeyRequests = KeyRequests,
            Unchanged = Interlocked.Read(ref _unchanged),
            Frames = Interlocked.Read(ref _framesTotal)
        };
    }
}
