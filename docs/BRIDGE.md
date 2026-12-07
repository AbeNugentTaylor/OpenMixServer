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

## How it works

- `OpenMix.Board/WebSocketBoardLink.cs`: the PC end; `DropMixBoard.ConnectViaLinkAsync` uses it in place of
  the local GATT characteristics. Message format is documented at the top of that file.
- `OpenMix.Host/BoardBridge.cs`: `/bridge/ws` endpoint (only with `--bridge`). Accepts the bridge page from
  this server or a Tailscale `*.ts.net` name; refuses other sites' pages. The newest phone replaces an older one.
- `wwwroot/bridge.html` + `bridge.js`: Web Bluetooth connect, one GATT operation at a time, light writes
  coalesced to the latest frame, automatic reconnect to the board and to OpenMix.
- `?pc=host:port` on the bridge URL points it at another OpenMix server.
