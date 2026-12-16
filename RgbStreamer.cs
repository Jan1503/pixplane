using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace PixPlane;

/// <summary>What a host needs from a panel's sender, whatever the panel wants on the wire.</summary>
public interface IPanelSender : IDisposable
{
    /// <summary>Wait for the previous frame's acknowledgement; take the newest picture after it.</summary>
    void WaitReady();

    void SendFrameBgra(ReadOnlySpan<byte> bgra, int strideBytes);
    void UpdateColor(PanelColorSettings c);
    void UpdateSeam(IEnumerable<SeamColumn> seam);
}

/// <summary>
///     Sends plain RGB frames of any size to a verpixeld receiver (a Pi with a HUB75 wall). It announces itself
///     like a panel, with <see cref="PanelAnnouncement.RgbBits"/> as colour depth. Datagram "VPXR", big endian:
///     frame u16, fragment u16, fragments in this frame u16, width u16, height u16, flags (1 = key), 0, then up
///     to 1440 bytes of RGB that belong at fragment * 1440. Only changed fragments are sent, all of them at least
///     once a second. The receiver answers <c>VPXD 0x04 frame</c> when the picture is on the wall and
///     <c>VPXD 0x03</c> when it needs a key frame. Game controllers at the receiver come back the same way:
///     <c>VPXD 0x05 sequence u16, controller u8, buttons u16</c>, see <see cref="PadButtons"/>.
/// </summary>
public sealed class RgbStreamer : IPanelSender, IPanelSendStats
{
    internal const int HeaderBytes = 16;
    internal const int Chunk = 1440;
    private const int Burst = 32;               // datagrams before a short pause, about 350 Mbit/s
    private const int AckTimeoutMs = 60;
    private const int MissesOffline = 10;
    private const double KeyframeSec = 1.0;
    private const double OfflineRetrySec = 0.5;

    private readonly Socket _sock;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly byte[] _cur, _prev;
    private readonly bool[] _changed;
    private readonly byte[] _dg = new byte[HeaderBytes + Chunk];
    private readonly byte[] _rx = new byte[64];
    private byte[][] _lut = [];
    private bool _havePrev, _keyWanted, _awaiting;
    private ushort _frame;
    private int _misses;
    private double _lastKey = double.MinValue, _lastSend = double.MinValue;
    private int _disposed;
    private readonly Dictionary<byte, ushort> _padSequence = [];

    public RgbStreamer(string host, int port, int width, int height, PanelColorSettings? color = null)
    {
        if (width is < 1 or > 4096 || height is < 1 or > 4096 || width * height * 3 > ushort.MaxValue * Chunk)
            throw new ArgumentOutOfRangeException(nameof(width), $"{width}x{height} is not a wall size");
        Width = width;
        Height = height;
        _cur = new byte[width * height * 3];
        _prev = new byte[_cur.Length];
        _changed = new bool[(_cur.Length + Chunk - 1) / Chunk];
        _frame = (ushort)Random.Shared.Next(ushort.MaxValue);
        UpdateColor(color ?? new PanelColorSettings());
        _sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { SendBufferSize = 1 << 20 };
        _sock.Connect(new IPEndPoint(IPAddress.Parse(host), port > 0 ? port : 7777));
    }

    public int Width { get; }
    public int Height { get; }

    /// <summary>Frames the receiver showed, frames without an answer in time, and key frames it asked for.</summary>
    public long Acks => _meter.Acks;
    public long AckTimeouts => _meter.Timeouts;
    public long KeyRequests => _meter.KeyRequests;

    private readonly SendMeter _meter = new();
    private double _sentEndMs;

    /// <summary>Delivered rate, ack round trip and losses; it sends in bursts, so there is no pacing.</summary>
    public PanelSendStats GetStats() => _meter.Snapshot(null, null, null, Online);
    public bool Online => _misses < MissesOffline;

    /// <summary>
    ///     The buttons of a controller at the receiver changed or were repeated: controller number and the
    ///     whole button mask. Called on the thread that sends the frames, so it must return at once.
    /// </summary>
    public Action<int, PadButtons>? PadState { get; set; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _sock.Dispose();
    }

    /// <summary>
    ///     Contrast, brightness and white balance in 8 bit. The brightness curve stays with the receiver, whose
    ///     LED library applies it at full depth, and so does the colour order of its panels.
    /// </summary>
    public void UpdateColor(PanelColorSettings c)
    {
        var flat = new PanelColorSettings { Curve = "none", Contrast = c.Contrast, Brightness = c.Brightness };
        _lut = [.. new[] { c.GainR, c.GainG, c.GainB }.Select(g =>
            Array.ConvertAll(PanelStreamer.BuildLut(flat, g, 255), v => (byte)v))];
        _keyWanted = true;
    }

    /// <summary>The seam columns belong to the ICND panels.</summary>
    public void UpdateSeam(IEnumerable<SeamColumn> seam)
    {
    }

    public void WaitReady()
    {
        if (!_awaiting) return;
        _awaiting = false;
        var waitStart = _meter.NowMs;
        var until = _clock.ElapsedMilliseconds + (Online ? AckTimeoutMs : 0);
        while (true)
        {
            if (ReadAnswers())
            {
                _misses = 0;
                _meter.Ack(_meter.NowMs - _sentEndMs);
                _meter.Wait(_meter.NowMs - waitStart);
                return;
            }

            var left = until - _clock.ElapsedMilliseconds;
            if (left <= 0) break;
            try { _sock.Poll((int)left * 1000, SelectMode.SelectRead); }
            catch (SocketException) { break; }
        }

        _meter.Wait(_meter.NowMs - waitStart);
        _meter.Timeout();
        _misses++;
        _keyWanted = true;
    }

    // True when the frame we wait for is on the wall.
    private bool ReadAnswers()
    {
        var shown = false;
        while (true)
        {
            int n;
            try
            {
                if (_sock.Available == 0) return shown;
                n = _sock.Receive(_rx);
            }
            catch (SocketException) { return shown; }   // "port unreachable": nobody listens there right now

            if (n < 7 || _rx[0] != 'V' || _rx[1] != 'P' || _rx[2] != 'X' || _rx[3] != 'D') continue;
            if (_rx[4] == 0x03)
            {
                _keyWanted = true;
                _meter.KeyRequest();
            }
            else if (_rx[4] == 0x04 && BinaryPrimitives.ReadUInt16BigEndian(_rx.AsSpan(5)) == _frame) shown = true;
            else if (_rx[4] == 0x05 && n >= 10) Pad(_rx[7], BinaryPrimitives.ReadUInt16BigEndian(_rx.AsSpan(5)),
                         (PadButtons)BinaryPrimitives.ReadUInt16BigEndian(_rx.AsSpan(8)));
        }
    }

    // A packet that overtook a newer one is dropped; the receiver repeats the state anyway.
    private void Pad(byte pad, ushort sequence, PadButtons buttons)
    {
        if (_padSequence.TryGetValue(pad, out var last) && (short)(sequence - last) <= 0 && (short)(sequence - last) > -8) return;
        _padSequence[pad] = sequence;
        PadState?.Invoke(pad, buttons);
    }

    public void SendFrameBgra(ReadOnlySpan<byte> bgra, int strideBytes)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (strideBytes < Width * 4) throw new ArgumentException("stride too small", nameof(strideBytes));
        if (bgra.Length < strideBytes * (Height - 1) + Width * 4)
            throw new ArgumentException("frame buffer too small", nameof(bgra));
        WaitReady();
        if (ReadAnswers()) _misses = 0;   // an answer that came late still means it is there

        var now = _clock.Elapsed.TotalSeconds;
        if (!Online && now - _lastSend < OfflineRetrySec) return;   // a trickle until it answers again

        var packStart = _meter.NowMs;
        PackRgb(bgra, strideBytes, Width, Height, _lut, _cur);
        var key = !_havePrev || _keyWanted || now - _lastKey >= KeyframeSec;
        var count = 0;
        for (var i = 0; i < _changed.Length; i++)
        {
            var off = i * Chunk;
            var len = Math.Min(Chunk, _cur.Length - off);
            _changed[i] = key || !_cur.AsSpan(off, len).SequenceEqual(_prev.AsSpan(off, len));
            if (_changed[i]) count++;
        }

        var sendStart = _meter.NowMs;
        _meter.Pack(sendStart - packStart);
        if (count == 0)
        {
            _meter.Unchanged();
            return;
        }

        _frame++;
        "VPXR"u8.CopyTo(_dg);
        BinaryPrimitives.WriteUInt16BigEndian(_dg.AsSpan(4), _frame);
        BinaryPrimitives.WriteUInt16BigEndian(_dg.AsSpan(8), (ushort)count);
        BinaryPrimitives.WriteUInt16BigEndian(_dg.AsSpan(10), (ushort)Width);
        BinaryPrimitives.WriteUInt16BigEndian(_dg.AsSpan(12), (ushort)Height);
        _dg[14] = (byte)(key ? 1 : 0);
        var sent = 0;
        long bytes = 0;
        for (var i = 0; i < _changed.Length; i++)
        {
            if (!_changed[i]) continue;
            if (sent > 0 && sent % Burst == 0) Pause();
            sent++;
            var off = i * Chunk;
            var len = Math.Min(Chunk, _cur.Length - off);
            BinaryPrimitives.WriteUInt16BigEndian(_dg.AsSpan(6), (ushort)i);
            _cur.AsSpan(off, len).CopyTo(_dg.AsSpan(HeaderBytes));
            bytes += HeaderBytes + len;
            try { _sock.Send(_dg, HeaderBytes + len, SocketFlags.None); }
            catch (SocketException) { }   // the missing acknowledgement takes care of it
        }

        _sentEndMs = _meter.NowMs;
        _meter.Send(_sentEndMs - sendStart);
        _meter.Frame(bytes, key);
        Buffer.BlockCopy(_cur, 0, _prev, 0, _cur.Length);
        _havePrev = true;
        _keyWanted = false;
        _awaiting = true;
        _lastSend = now;
        if (key) _lastKey = now;
    }

    // Windows sleeps up to 15 ms when asked for one.
    private static void Pause()
    {
        if (!OperatingSystem.IsWindows())
        {
            Thread.Sleep(1);
            return;
        }

        var until = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 1000;
        while (Stopwatch.GetTimestamp() < until) Thread.SpinWait(50);
    }

    internal static void PackRgb(ReadOnlySpan<byte> bgra, int stride, int width, int height, byte[][] lut, Span<byte> rgb)
    {
        byte[] r = lut[0], g = lut[1], b = lut[2];
        var o = 0;
        for (var y = 0; y < height; y++)
        {
            var row = bgra.Slice(y * stride, width * 4);
            for (var x = 0; x < row.Length; x += 4)
            {
                rgb[o++] = r[row[x + 2]];
                rgb[o++] = g[row[x + 1]];
                rgb[o++] = b[row[x]];
            }
        }
    }
}
