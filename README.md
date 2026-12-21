# LAN Audio Sender

LAN Audio Sender streams this Windows PC's complete audio mix to another device
on the same local network with very low delay. It sends uncompressed 48 kHz
stereo PCM in 5 ms packets. It does not use Bluetooth, WebRTC, an audio codec,
or the internet.

The native Mac receiver used for everyday listening is maintained separately.
This repository also includes the original browser receiver for setup,
diagnostics, and fallback use.

## Run the sender

1. Put the Windows PC and MacBook on the same normal home network. Avoid a
   guest Wi-Fi network or a VPN that blocks local-network traffic.
2. Download `LAN-Audio-Sender-windows-x64.zip` from the
   [latest release](https://github.com/tylerlaprade/lan-audio-sender/releases/latest),
   unzip it, and double-click `Start LAN Audio Sender.cmd`. Nothing needs to
   be installed: `LanAudioTest.exe` is a single program that carries the .NET
   runtime and the browser receiver inside it. Double-clicking
   `LanAudioTest.exe` directly starts the sender with the same settings.
3. If Windows Firewall asks, allow access on **Private networks** only.
4. The Windows window prints a URL such as `http://192.168.1.20:8787`.
   Open that URL in Safari or Chrome on the MacBook.
5. For the browser receiver, click **Start listening**, then optionally use
   **Play 3-second test tone**.
6. Start at a 25 ms target buffer. Lower it until audio becomes unstable, then
   raise it one step.
7. Test attacks, abilities, and pings in League's Practice Tool for several
   minutes. What you feel during play matters more than the estimated number.

Press Ctrl+C in the Windows window to stop the sender.

## Run from a Git checkout

On a PC with the .NET SDK, double-click `Start-LAN-Audio-Test.cmd` in this
checkout instead of using the release. The launcher performs an incremental
Release build from this Git checkout, then runs that build. It keeps its
original `Start-LAN-Audio-Test.cmd` filename so existing shortcuts continue to
work; the application itself is named **LAN Audio Sender**.

The desktop shortcut should point to the launcher in this Git checkout, not to
a separately copied publish directory. After a pull, the next launch therefore
builds and runs the newly checked-out source. If the checkout does not build,
the launcher stops with an error instead of silently running an older binary.

## Sender settings

The sender requests a 10 ms WASAPI capture buffer and independently keeps a
30 ms Windows send queue. Both launchers pass these values on the command line,
so edit the launcher to change them. These are deliberately separate settings:

- `--capture-buffer-ms` controls how often Windows is asked to deliver captured
  audio.
- `--send-queue-ms` controls how much captured audio protects the packetizer
  from Windows scheduling jitter.

`senderUnderflows` counts when a primed sender runs short of capture samples.
It plays any remaining samples and fills the missing part with silence.
After an underflow, playback resumes once 15 ms of capture is ready (or the
queue target if it is lower), then the normal drift correction rebuilds the
queue. `underflowFilledFrames` counts the silence inserted during these events,
excluding initial priming. Divide by 48 for milliseconds.

`/status` also reports `packetizerLateWakeups` and `packetizerMaxLateMs`, which
count the times the 5 ms packet clock woke more than 10 ms late, and the .NET
`gcGen0`, `gcGen1`, and `gcGen2` collection counts. If both climb together, the
whole process is stalling, not the audio path alone. UDP packets go out on the
packet clock directly, so a late wakeup sends a burst instead of dropping
packets. The packet clock asks Windows for 1 ms timer resolution while the
sender runs; without it every wait rounds up to the default 15.6 ms tick and a
third of all packets leave more than 10 ms late.

## Interpret the result

- **Promising:** about 65 ms or less, no missing packets, and League feels
  synchronized.
- **Borderline:** 65–90 ms or occasional underruns. A native Mac receiver might
  recover roughly 5–15 ms, but only proceed if the game already feels close.
- **Not viable:** over 90 ms, recurring underruns, or audio that plainly trails
  the picture.

The page separates the Mac browser's output buffer from the estimated total.
The estimate includes sample capture time, network delivery, queued audio, and
the browser's reported output latency; it cannot measure the MacBook speaker's
physical acoustic delay.

## Notes

- The Windows window prints the exact playback endpoint it is capturing. Make
  sure League is playing to that endpoint. If capture stops unexpectedly or
  the device is unavailable at sign-in, the sender retries the default playback
  device after 250 ms, doubling the delay up to 5 seconds. The server and
  receiver subscriptions stay live. Check `captureRunning` and `captureRestarts`
  at `/status` for the current capture state and retry count.
- Windows capture is event-driven and feeds a small drift-corrected ring
  buffer. A dedicated packet clock always emits complete 5 ms packets at
  48 kHz; capture gaps are represented as silence instead of draining and
  restarting the Mac receiver's buffer. The capture, packetizer, and UDP sender
  register with Windows multimedia scheduling while they run.
- The native receiver binds a UDP port and refreshes `POST /udp/subscribe` with
  JSON such as `{"port": 54321}` every few seconds. Subscriptions expire after
  10 seconds. The packetizer sends UDP directly using a non-blocking socket.
- If the packetizer falls more than 80 ms behind its clock, it keeps the newest
  captured audio, resets its schedule, and resumes from there instead of
  sending a stale burst.
- The browser receiver continues to use `GET /ws` as a diagnostic and fallback
  path. UDP and WebSocket carry the same `LAT1` packet format.
- The browser receiver's files in `wwwroot` are compiled into the program, so
  the sender serves them from a checkout build and from the single-file exe
  alike, whatever folder it starts in.
- `GET /status` exposes sender-side diagnostics including captured and
  consumed frames, gap-filled frames, capture-queue depth, dropped frames,
  sender underflows and the frames filled during recovery, stale schedule
  resets and skipped packets, UDP packets sent, and UDP send errors.
  This distinguishes Windows capture trouble from actual network packet loss.
- The sender is intentionally LAN-only and unencrypted. Stop it when finished,
  and do not expose port 8787 to the public internet.
- If the page cannot connect, confirm both devices are on the same non-guest
  network and that Windows Firewall allowed the program on Private networks.

## Release builds

Pushing a version tag such as `v1.1.0` runs the Windows build workflow in
`.github/workflows/windows.yml` on a GitHub-hosted Windows runner. It publishes
the self-contained single-file `LanAudioTest.exe`, installs a virtual sound
card, and runs `.github/smoke-test.ps1`. The smoke test starts the exe with no
arguments from an empty folder and checks that it serves the receiver page
byte for byte, `/status`, and audio packets on `/ws`. It then plays the test
tone and checks that the tone shows on the output's meter, that loopback
capture delivers audio at the full 48 kHz rate, and that UDP delivers packets
at the full 5 ms rate. Loopback capture on GitHub's Windows runners records
only silence, even while the meter shows the tone, so the smoke test cannot
prove that captured sound reaches a receiver; it reports whether the packets
carried sound without failing on silence. Only after the smoke test passes
does the workflow attach `LAN-Audio-Sender-windows-x64.zip` (the exe,
`Start LAN Audio Sender.cmd`, `LICENSE`, and `THIRD-PARTY-NOTICES.txt`) and the
bare exe to the release. Pushes to `master` and pull requests run the same
build and smoke test without releasing.

## License

Licensed under [GPL-3.0-only](LICENSE). NAudio and the other bundled components keep their own licenses, listed in `THIRD-PARTY-NOTICES.txt`.
