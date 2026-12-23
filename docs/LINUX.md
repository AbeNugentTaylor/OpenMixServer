# Running OpenMix on Linux

On Windows, nothing changes. On other platforms the projects build for plain .NET 9 (see `Directory.Build.props`)
as a **headless server for the phone/iPad bridge**: run it with `--ipad` (or `--bridge` plus `--stream-audio`).

Not available outside Windows (they need Windows APIs, and stay behind `#if WINDOWS` / Windows-only items):
the PC's own Bluetooth (use the bridge), speaker output (the mix streams to the iPad page), the native window,
first-time setup and card downloads (the importer). Import on Windows, then copy the content folder over.

The content must sit on a **case-insensitive** folder (ext4 casefold): it was made on Windows and mixes
upper/lower case in file names. OpenMix warns at startup if it isn't.

```
dotnet publish src/OpenMix.Host -c Release -o out
out/OpenMix --ipad --content /path/to/content
```

For a Proxmox container with all of this set up (casefold volume, service, Tailscale), see
`deploy/proxmox/README.md`.
