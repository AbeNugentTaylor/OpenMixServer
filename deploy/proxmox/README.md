# OpenMix on a Proxmox box (headless, iPad mode)

OpenMix runs in a small Debian container and the iPad does everything else (board, screen, sound) from
`https://openmix.<tailnet>.ts.net/play.html`. The PC is only needed once, to copy its imported content over.

## What it sets up
- **`/srv/OpenMix` on the Proxmox host**: a 20 GB volume whose `content` folder is case-insensitive (ext4
  casefold). OpenMix's content was made on Windows and mixes upper/lower case in file names, so this is needed
  on Linux. It's an LVM-thin volume (`pve/openmix-content`), or an image file in `/var/lib/vz` if there's no
  `pve/data` thin pool; mounted from `/etc/fstab`.
- **Container `openmix`** (Debian 12, unprivileged, 2 cores, 2 GB RAM, starts on boot) with that volume at
  `/srv/openmix`, .NET 9, OpenMix built from `AbeNugentTaylor/OpenMixServer`, a systemd service running
  `OpenMix --ipad --content /srv/openmix/content`, and Tailscale (`tailscale serve` → port 5080).

## Run it (PowerShell on the Windows PC with OpenMix's content)
Before you start: Tailscale admin console → DNS → **MagicDNS** and **HTTPS Certificates** on (already true if
the Dropboard stems box works). Close OpenMix on the PC.
```
cd C:\Users\<you>\OpenMix
git pull
powershell -ExecutionPolicy Bypass -File deploy\proxmox\deploy-openmix.ps1 -Pve <proxmox address>
```
You'll type the Proxmox root password a few times (the script prints how to set up an SSH key to skip that),
then open the Tailscale login link it shows. It ends by printing the iPad address.

Re-running is safe: it reuses the volume and container. Add `-SkipContent` to skip copying the content again.

## Later
- **Update OpenMix** (after new commits on GitHub): on the Proxmox host,
  `pct exec <id> -- update-openmix` (the id is in `/root/openmix-setup/ctid`).
- **Logs**: `pct exec <id> -- journalctl -u openmix -f`, or `/srv/OpenMix/content/data/logs/openmix.log`.
- **More stems or cards** (made on the PC): run the script again, or copy one folder, e.g.
  `scp -r "$env:LOCALAPPDATA\OpenMix\content\audio_unpacked\Bangarang" root@<proxmox>:/srv/OpenMix/content/audio_unpacked/`
  then `ssh root@<proxmox> "chown -R 100000:100000 /srv/OpenMix/content"`.
- **Card downloads and first-time setup** use the Windows importer, so do those on the PC and copy over.

## If the casefold step fails
`host-setup.sh` checks that the folder really ignores case and stops if it doesn't (old kernel or e2fsprogs).
Proxmox VE 8 supports it. Without it OpenMix starts, warns in its log, and some songs or images won't load.
