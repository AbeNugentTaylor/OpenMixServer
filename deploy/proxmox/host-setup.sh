#!/usr/bin/env bash
# Runs as root on the Proxmox host (deploy-openmix.ps1 copies it there and runs it).
#  1. A case-insensitive volume for OpenMix's content at /srv/OpenMix. The content was made on Windows, where
#     file names ignore case, and mixes the two (trans_Superfreak/trans_superfreak.fusion), so on Linux it has
#     to live on an ext4 "casefold" folder.
#  2. The OpenMix container (Debian 12, unprivileged, Tailscale-ready) with that volume at /srv/openmix.
# Safe to run again: it reuses the volume and the container.
#
# Options (environment): CTID (default: existing "openmix" container, else next free), STORAGE=local-lvm,
#   CONTENT_GB=20 (volume size), CT_NAME=openmix, CORES=2, MEMORY_MB=2048
set -euo pipefail
CTID="${CTID:-0}"; STORAGE="${STORAGE:-local-lvm}"; CONTENT_GB="${CONTENT_GB:-20}"; CT_NAME="${CT_NAME:-openmix}"
CORES="${CORES:-2}"; MEMORY_MB="${MEMORY_MB:-2048}"
DIR=/srv/OpenMix; HERE=/root/openmix-setup

echo "==> Content volume (case-insensitive) at $DIR"
if mountpoint -q "$DIR"; then
  echo "    already mounted"
else
  mkdir -p "$DIR"
  if lvs pve/data >/dev/null 2>&1; then
    DEV=/dev/pve/openmix-content
    [ -e "$DEV" ] || lvcreate -q -V "${CONTENT_GB}G" -T pve/data -n openmix-content
    OPTS=defaults,nofail
  else
    DEV=/var/lib/vz/openmix-content.img
    [ -e "$DEV" ] || truncate -s "${CONTENT_GB}G" "$DEV"
    OPTS=loop,defaults,nofail
  fi
  blkid "$DEV" >/dev/null 2>&1 || mkfs.ext4 -q -O casefold -E encoding=utf8 -L openmix "$DEV"
  grep -q " $DIR " /etc/fstab || echo "$DEV $DIR ext4 $OPTS 0 2" >> /etc/fstab
  systemctl daemon-reload
  mount "$DIR"
fi
mkdir -p "$DIR/content"
if ! lsattr -d "$DIR/content" 2>/dev/null | cut -d' ' -f1 | grep -q F; then
  if [ -n "$(ls -A "$DIR/content")" ]; then
    echo "$DIR/content has files but isn't case-insensitive; empty it and run again" >&2; exit 1
  fi
  chattr +F "$DIR/content"
fi
touch "$DIR/content/.CaseCheck"
if [ -e "$DIR/content/.casecheck" ]; then echo "    case-insensitive: yes"; else
  rm -f "$DIR/content/.CaseCheck"; echo "This host can't make case-insensitive folders (casefold); see deploy/proxmox/README.md" >&2; exit 1; fi
rm -f "$DIR/content/.CaseCheck"
chown 100000:100000 "$DIR" "$DIR/content"      # root inside the unprivileged container
df -h "$DIR" | tail -1 | awk '{print "    size " $2 ", free " $4}'

if [ -z "$CTID" ] || [ "$CTID" = 0 ]; then
  CTID="$(pct list | awk -v n="$CT_NAME" 'NR>1 && $NF==n {print $1; exit}')"
  [ -n "$CTID" ] || CTID="$(pvesh get /cluster/nextid)"
fi
echo "$CTID" > "$HERE/ctid"
if pct status "$CTID" >/dev/null 2>&1; then
  echo "==> Container $CTID already exists; reusing it"
else
  echo "==> Finding the newest Debian 12 template"
  pveam update >/dev/null
  T="$(pveam available --section system | awk '/debian-12-standard/ {print $2}' | sort -V | tail -1)"
  [ -n "$T" ] || { echo "No Debian 12 template is available" >&2; exit 1; }
  pveam list local | grep -q "$T" || pveam download local "$T"
  echo "==> Creating container $CTID ($CT_NAME: $CORES cores, $MEMORY_MB MB RAM, 8 GB disk)"
  pct create "$CTID" "local:vztmpl/$T" --hostname "$CT_NAME" --cores "$CORES" --memory "$MEMORY_MB" --swap 512 \
    --rootfs "$STORAGE:8" --net0 name=eth0,bridge=vmbr0,ip=dhcp --unprivileged 1 --features nesting=1 --onboot 1
  printf '%s\n' 'lxc.cgroup2.devices.allow: c 10:200 rwm' \
    'lxc.mount.entry: /dev/net/tun dev/net/tun none bind,create=file' >> "/etc/pve/lxc/$CTID.conf"
  pct set "$CTID" -mp0 "$DIR,mp=/srv/openmix"
fi
pct start "$CTID" 2>/dev/null || true
echo "==> Waiting for the container's network"
for _ in $(seq 40); do pct exec "$CTID" -- getent hosts deb.debian.org >/dev/null 2>&1 && break; sleep 2; done
pct push "$CTID" "$HERE/container-setup.sh" /root/container-setup.sh
echo "==> Container $CTID ready"
