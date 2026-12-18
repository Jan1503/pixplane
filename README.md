# PixPlane

<p align="center">
  <a href="https://github.com/Jan1503/verpixeld-panel"><img src="https://raw.githubusercontent.com/Jan1503/verpixeld-panel/main/photos/live-dashboard.jpg" alt="A 256×128 LED panel showing a live dashboard, streamed with PixPlane" width="100%"></a>
</p>

<p align="center">
  <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/.NET-10.0-purple" alt=".NET 10"></a>
  <img src="https://img.shields.io/badge/platform-Windows%20%7C%20Linux-blue" alt="Windows and Linux">
  <img src="https://img.shields.io/badge/dependencies-none-brightgreen" alt="No dependencies">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-green" alt="MIT license"></a>
</p>

**Sends pictures to LED panels over the network.** Give PixPlane a BGRA frame, and it packs the pixels, sends them over UDP and adapts to what the panel can take. It is a small C# library with no UI, no graphics library and no NuGet packages.

[verpixeld](https://github.com/Jan1503/verpixeld) and [DeskCast](https://github.com/Jan1503/deskcast) are built on it.

```mermaid
flowchart LR
    A["Your app"] -- "BGRA" --> B["PanelStreamer"]
    A -- "BGRA" --> C["RgbStreamer"]
    B <-- "bit-planes / acks" --> D["verpixeld-panel"]
    C <-- "RGB / acks" --> E["verpixeld receiver"]
```

A *verpixeld-panel* is a 256×128 panel with an RP2350 and a W6300 network chip. A *verpixeld receiver* is a Raspberry Pi with a HUB75 wall of any size.

## Features

- **Only what changed goes out.** A frame is split into 1440-byte slots, and only changed slots are sent. A still picture costs next to nothing.
- **Finds its own speed.** Panels acknowledge every frame. PixPlane speeds up while frames arrive and slows down when losses pile up.
- **Recovers from lost packets.** A panel that missed something asks for a full frame and gets it at once.
- **Easy on the CPU.** It sleeps between datagrams instead of spinning, on Linux and on Windows.
- **Colour pipeline.** Gamma or CIE 1931 curve, contrast, brightness, white balance, dithering and per-column seam correction, all adjustable while streaming.
- **Finds panels** on the LAN, and finds a known panel again after its IP address changed.
- **Live statistics** per panel: Mbit/s, fps, ack time, losses, and where the time of a frame goes.

## Quick start

PixPlane is used as a project reference. Clone it next to your project:

```bash
git clone https://github.com/Jan1503/pixplane.git
```

```xml
<ProjectReference Include="..\pixplane\PixPlane.csproj" />
```

Find a panel and show a colour gradient on it:

```csharp
using PixPlane;

var panels = await PanelDiscovery.ScanAsync();
var panel = panels.First(p => !p.Rgb);          // an RP2350 panel, not an RGB receiver

using var stream = new PanelStreamer(new PanelStreamOptions
{
    Host = panel.Host,                          // an IPv4 address
    Port = panel.UdpPort,
    ColorBits = panel.ColorBits,                // must match the panel
    Color = new PanelColorSettings { Curve = "gamma", Gamma = 2.2 }
});

var frame = new byte[256 * 128 * 4];            // BGRA, top row first
for (var t = 0; t < 600; t++)
{
    stream.WaitReady();                         // wait first, then draw
    for (var i = 0; i < frame.Length; i += 4)
    {
        int x = i / 4 % 256, y = i / 4 / 256;
        frame[i] = (byte)(x + t);               // blue
        frame[i + 1] = (byte)(y * 2);           // green
        frame[i + 2] = (byte)(255 - x);         // red
    }
    stream.SendFrameBgra(frame, strideBytes: 256 * 4);
    await Task.Delay(16);
}
```

A wall of several panels uses one streamer per panel, each on its own thread, so a slow panel only holds up itself.

## What is in the box

| Type | What it does |
|------|--------------|
| `PanelStreamer` | Streams to a 256×128 [verpixeld-panel](https://github.com/Jan1503/verpixeld-panel) in 8, 10, 13 or 14 bits per colour |
| `RgbStreamer` | Streams plain RGB of any size to a verpixeld receiver, and reports the game controllers connected there (`PadState`) |
| `IPanelSender` | What both have in common, for hosts that drive a mix of them |
| `PanelDiscovery` | Finds panels and receivers (`ScanAsync`), finds one by its id (`ResolveAsync`), makes one light up (`IdentifyAsync`) |
| `PanelControl` | Switches a panel between 8 and 14 bit |
| `PanelColorSettings` | Curve, contrast, brightness, white balance, red/blue swap, dithering |
| `SeamColumn` | Brightness correction for single columns |
| `PanelSendStats` | Snapshot of the statistics, from `GetStats()` |

## Options

`PanelStreamOptions`, for `PanelStreamer`:

| Option | Default | Meaning |
|--------|---------|---------|
| `Host` | required | IPv4 address of the panel |
| `Port` | `7777` | UDP port of the panel |
| `ColorBits` | `14` | Bit-planes sent: 8, 10, 13 or 14. Must match the firmware. |
| `TargetMbps` | `19` | Speed to start with |
| `MaxMbps` | `95` | Upper limit for the adaptive speed. The panel has a 100 Mbit/s port. |
| `AdaptivePacing` | `true` | `false` keeps `TargetMbps` fixed |
| `Color` | unchanged | Colour settings, change them live with `UpdateColor` |
| `Seam` | none | Corrected columns, change them live with `UpdateSeam` |

`RgbStreamer` takes host, port, width and height directly. It applies contrast, brightness and white balance, and leaves the tone curve and the colour order to the receiver.

## Statistics

```csharp
var s = stream.GetStats();      // safe to call from any thread
Console.WriteLine($"{s.Fps:0} fps, {s.SentMbps:0.0} Mbit/s, ack {s.AckRttMs:0.0} ms, {s.AckTimeouts} lost");
```

| Values | Meaning |
|--------|---------|
| `Fps`, `KeyFps`, `UnchangedFps` | Frames sent, full frames among them, and frames skipped because nothing changed |
| `SentMbps` | What really went out in the last second |
| `PacingMbps`, `CeilingMbps`, `MaxMbps` | Speed now, limit learned from losses, configured limit |
| `AckRttMs`, `AckRttMaxMs` | Time from the last datagram of a frame to its ack |
| `PackMs`, `SendMs`, `AckWaitMs` | Where the time of a frame goes |
| `Acks`, `AckTimeouts`, `KeyRequests`, `LossesPerSec` | How reliable the connection is |
| `FlowControl`, `SleepPacing` | Whether the panel acknowledges frames, and whether the sender sleeps rather than spins |

## How it works

### Frames and flow control

A full 14-bit frame is 224 KB, or 160 datagrams. At 80 Mbit/s that takes about 23 ms. The panel only has a 16 KB receive buffer, so the timing matters:

1. The datagrams of a frame are spread out evenly at the current speed.
2. The next frame waits for the ack of the previous one, at most 30 ms. A missing ack turns the next frame into a key frame, which contains every slot.
3. Each ack raises the speed by 0.5 Mbit/s. Three losses within 10 seconds lower the limit by 8 %. After 60 seconds without a cut it may rise again.

Key frames go out at the start, when the panel asks for one, after a missing ack, and once a second while the picture changes. Panels with older firmware that send no acks work too, at the fixed `TargetMbps`.

A second socket checks whether the panel is still there. If it disappears, its stream pauses, and it resumes when the panel answers again. A restart does not count as a slow network: the speed limit from before applies again, and losses in the first 15 seconds do not lower it.

### Sleeping between datagrams

At 80 Mbit/s a datagram is due every 0.14 ms, which is too short for an ordinary sleep.

| System | Method |
|--------|--------|
| Linux | `clock_nanosleep` before every datagram |
| Windows 10 1803+ | Small groups of datagrams, at most about 1 ms ahead of schedule, with a high-resolution timer in between |
| Anything else | Spins, which keeps a core busy while a frame goes out |

Measured on a Windows PC with full 14-bit frames at 24 fps and 80 Mbit/s: 10–15 % of a thread per panel instead of about 60 %. Set the environment variable `PIXPLANE_SPIN_PACING=1` to spin anyway.

### 8 or 14 bit

14 bit gives finer shades. 8 bit needs less data and leaves the panel enough memory for a third buffer. A panel cannot hold both modes in memory, so switching reallocates its buffers:

```csharp
await PanelControl.SetColorModeLiveAsync(host, colorBits: 8);   // firmware 1.7+: at once, not saved
await PanelControl.SetColorModeAsync(host, colorBits: 14);      // any firmware: saved, the panel reboots
```

Afterwards open a new `PanelStreamer` with the matching `ColorBits`.

### Seam correction

On the 256×128 panel, columns 63, 127, 191 and 255 are the first line of a scan group and come out too dark in the shadows and too bright in the highlights. Nothing in the panel's driver settings fixes that, so PixPlane corrects these columns before sending:

```
8-bit curve of the column  →  colour settings  →  dithering  →  × gain + lift
```

```csharp
stream.UpdateSeam(new[] { 63, 127, 191, 255 }.Select(x => new SeamColumn
{
    X = x,
    Knots = [new() { In = 0, Out = 0 }, new() { In = 64, Out = 72 }, new() { In = 255, Out = 240 }]
}));
```

The values above are only an example. Points in between are interpolated. Instead of `Knots`, a column can carry a full table of 256 values in `Lut`, or one per colour in `LutR`, `LutG` and `LutB`. verpixeld has an editor for these curves with a grey test picture. The panel's own test patterns do not pass through PixPlane, so they cannot be used for matching.

<details>
<summary><b>Wire format</b></summary>

All ports are UDP unless noted.

**`PanelStreamer` → panel, port 7777** (firmware 1.5+)

| Byte | Content |
|------|---------|
| 0 | Frame id |
| 1 | Slot number; the data belongs at slot × 1440 in the frame buffer |
| 2 | Number of datagrams in this frame |
| 3 | Flags: `0x01` key frame, `0x02` last datagram of the frame |
| 4… | Up to 1440 bytes of bit-plane data |

**`RgbStreamer` → receiver, port 7777**, big endian

| Byte | Content |
|------|---------|
| 0–3 | `VPXR` |
| 4–5 | Frame id |
| 6–7 | Slot number |
| 8–9 | Number of datagrams in this frame |
| 10–13 | Width, height |
| 14 | Flags: `0x01` key frame |
| 15 | 0 |
| 16… | Up to 1440 bytes of RGB |

**Answers**, sent back to the port the stream came from

| Message | Meaning |
|---------|---------|
| `VPXD 0x03` | Please send a key frame (panel firmware 1.10+) |
| `VPXD 0x04 <frame id>` | Frame taken over (panel firmware 1.11+). The id has 1 byte from a panel, 2 bytes from a receiver. |
| `VPXD 0x05 <sequence:2> <controller:1> <buttons:2>` | Game controller at a receiver, see `PadButtons` |

**Discovery, port 7778:** the probe `VPXD 0x01` is answered with `VPXD 0x02` and the device's details. If nobody answers, `ScanAsync` tries `GET /status` on TCP 5000.

</details>

## Build

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
dotnet build -c Release
```

The tests live in the [verpixeld](https://github.com/Jan1503/verpixeld) repository.

## Related projects

| Project | What it is |
|---------|------------|
| [verpixeld](https://github.com/Jan1503/verpixeld) | The LED wall host: scenes, media and web UI |
| [verpixeld-panel](https://github.com/Jan1503/verpixeld-panel) | Firmware and hardware of the 256×128 panel |
| [verpixeld-receiver](https://github.com/Jan1503/verpixeld-receiver) | Receiver for a Pi with a HUB75 wall |
| [DeskCast](https://github.com/Jan1503/deskcast) | Streams a Windows desktop to the wall |
| [PixTone](https://github.com/Jan1503/pixtone) | The same idea for sound |

## License

[MIT](LICENSE)
