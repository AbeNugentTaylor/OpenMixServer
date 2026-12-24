# Phone bridge (`--bridge`)

For PCs whose Bluetooth can't hold an encrypted link to the board (seen with a Qualcomm QCA9377 adapter:
pairing reports success, but the board answers every subscribe with ATT "insufficient encryption").

An iPhone, iPad or Android phone connects to the board instead and relays its traffic to OpenMix over the
network. OpenMix still does everything else: polling, card tracking, stacks, lights, battery, the DropMix
button and the game itself. The phone page only moves bytes.

```
board  ←Bluetooth→  phone (bridge.html in Bluefy / Chrome)  ←WebSocket over Tailscale→  OpenMix on the PC
```

## One-time setup

1. **Unpair the board from Windows** (Settings → Bluetooth & devices → Devices → remove every "DropMix"
   entry). A paired board can get grabbed by Windows, and a connected board stops advertising, so the phone
   wouldn't find it.
2. **Tailscale on the PC**, signed in to the same tailnet as the phone: `winget install -e --id tailscale.tailscale`.
   Web Bluetooth only works on HTTPS pages; Tailscale Serve gives OpenMix an HTTPS address.
3. **Bluefy** on iPhone/iPad (Safari has no Web Bluetooth). On Android, Chrome works.

## Each time

1. Start OpenMix from the fork with the bridge:
   ```
   cd $HOME\OpenMix\src\OpenMix.Host
   dotnet run -- --bridge
   ```
2. Once (it stays on across restarts until `tailscale serve reset`), in another PowerShell window:
   ```
   tailscale serve --bg 5080
   ```
   It prints the address, like `https://your-pc.tailXXXX.ts.net/`.
3. On the phone, with Tailscale on, open `https://your-pc.tailXXXX.ts.net/bridge.html` in Bluefy, turn the
   board on and tap **Connect board**. The first time, iOS asks to pair with the board.
4. Keep the bridge page open with the screen on while you play. iOS pauses background pages.

**Moving the board to another phone or iPad**, or if it connects but no cards register: the board only remembers one
device. With the light chasing, hold the DropMix button until one slot turns blue, let go, then press it about four
times until every slot flashes green. Then connect from the new device and tap Pair. Details in `BOARD.md`.

The play page (`/play.html`) opens these steps by itself when the board refuses to pair. Its **Rotate** button turns the
page sideways on a phone whose rotation lock is on; tap the status dots and **Turn the page upright** to turn it back.

## How it works

- `OpenMix.Board/WebSocketBoardLink.cs`: the PC end; `DropMixBoard.ConnectViaLinkAsync` uses it in place of
  the local GATT characteristics. Message format is documented at the top of that file.
- `OpenMix.Host/BoardBridge.cs`: `/bridge/ws` endpoint (only with `--bridge`). Accepts the bridge page from
  this server or a Tailscale `*.ts.net` name; refuses other sites' pages. The newest phone replaces an older one.
- `wwwroot/bridge.html` + `bridge.js`: Web Bluetooth connect, one GATT operation at a time, light writes
  coalesced to the latest frame, automatic reconnect to the board and to OpenMix.
- `?pc=host:port` on the bridge URL points it at another OpenMix server.

## iPad mode (`--ipad`): board, game screen and sound all on the iPad

`dotnet run -- --ipad` runs OpenMix headless (no window, no PC speakers) and serves `/play.html`, one page that:

- connects the board (the same bridge as `bridge.html`),
- shows the game screen full-screen (the host's `table.html`, with host controls), and
- plays the mix, streamed from OpenMix over `/audio/ws` (16-bit stereo, 24 kHz, ≈100 kB/s).

Open `https://your-pc.tailXXXX.ts.net/play.html` in Bluefy and tap **Start** (this one tap opens the board picker
and turns the sound on; iOS only starts audio from a tap). The status pill in the corner opens the connection
details, volume and log. To play on a TV, mirror the iPad (Control Center → Screen Mirroring), e.g. to a Roku
with AirPlay turned on.

- Sound arrives ≈0.1–0.2 s after OpenMix makes it (a small buffer smooths out Wi-Fi hiccups and keeps the PC's and
  iPad's clocks in step); OpenMix delays the board lights and meters by 0.3 s to match.
- Host controls over Tailscale: in `--ipad` mode, requests that Tailscale Serve forwards (they arrive from this PC)
  with an `https://*.ts.net` origin count as this PC's own, and the page gets the run's token from `/api/host-token`
  (loopback, `localhost`/`*.ts.net` Host, same-origin only). Without `--ipad` nothing changes.
- The log is always written to `data/logs/openmix.log` in the content folder, and also to the console when there
  is one.
