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
2. Double-click `Start-LAN-Audio-Test.cmd` on Windows.
3. If Windows Firewall asks, allow access on **Private networks** only.
4. The Windows window prints a URL such as `http://192.168.1.20:8787`.
   Open that URL in Safari or Chrome on the MacBook.
5. For the browser receiver, click **Start listening**, then optionally use
   **Play 3-second test tone**.
6. Start at a 25 ms target buffer. Lower it until audio becomes unstable, then
   raise it one step.
7. Test attacks, abilities, and pings in League's Practice Tool for several
   minutes. What you feel during play matters more than the estimated number.

Press Ctrl+C in the Windows window to stop the sender. The launcher keeps its
original `Start-LAN-Audio-Test.cmd` filename so existing shortcuts continue to
work; the application itself is named **LAN Audio Sender**.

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
  sure League is playing to that endpoint.
- Windows capture is event-driven and feeds a small drift-corrected ring
  buffer. A dedicated packet clock always emits complete 5 ms packets at
  48 kHz; capture gaps are represented as silence instead of draining and
  restarting the Mac receiver's buffer.
- `GET /status` exposes sender-side diagnostics including captured and
  consumed frames, gap-filled frames, capture-queue depth, dropped frames,
  and sender underflows. This distinguishes Windows capture trouble from
  actual network packet loss.
- The sender is intentionally LAN-only and unencrypted. Stop it when finished,
  and do not expose port 8787 to the public internet.
- If the page cannot connect, confirm both devices are on the same non-guest
  network and that Windows Firewall allowed the program on Private networks.
