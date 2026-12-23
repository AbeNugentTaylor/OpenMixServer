#!/usr/bin/env bash
# Runs as root inside the OpenMix container. Installs .NET 9 and Tailscale, builds OpenMix from the fork,
# runs it as a service in iPad mode (`--ipad`), and publishes it at https://openmix.<tailnet>.ts.net/play.html.
# Run `update-openmix` in the container later to pull and rebuild the newest version.
set -euo pipefail
# `pct exec` starts with a short PATH that leaves out /usr/local/bin.
export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
# It also passes on the host's login session folder (/run/user/0), which doesn't exist here and makes dotnet crash.
unset XDG_RUNTIME_DIR
REPO="${REPO:-https://github.com/AbeNugentTaylor/OpenMixServer.git}"; BRANCH="${BRANCH:-master}"
export DEBIAN_FRONTEND=noninteractive DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
CONTENT=/srv/openmix/content

echo "==> Packages"
apt-get update -q
apt-get install -y -q curl ca-certificates git
if ! command -v dotnet >/dev/null || ! dotnet --list-sdks | grep -q '^9\.'; then
  echo "==> .NET 9 SDK"
  curl -fsSL https://packages.microsoft.com/config/debian/12/packages-microsoft-prod.deb -o /tmp/packages-microsoft-prod.deb
  dpkg -i /tmp/packages-microsoft-prod.deb
  apt-get update -q
  apt-get install -y -q dotnet-sdk-9.0
fi

cat > /usr/local/bin/update-openmix <<SCRIPT
#!/usr/bin/env bash
# Pull the newest OpenMix from GitHub, rebuild it and restart the service.
set -euo pipefail
unset XDG_RUNTIME_DIR
export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin HOME=/root
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
if [ -d /opt/openmix/src/.git ]; then git -C /opt/openmix/src pull --ff-only
else git clone -q --depth 50 -b "$BRANCH" "$REPO" /opt/openmix/src; fi
git -C /opt/openmix/src log -1 --format='building %h %s'
rm -rf /opt/openmix/app.new
dotnet publish /opt/openmix/src/src/OpenMix.Host -c Release -o /opt/openmix/app.new --nologo -v q
rm -rf /opt/openmix/app.old; [ -d /opt/openmix/app ] && mv /opt/openmix/app /opt/openmix/app.old
mv /opt/openmix/app.new /opt/openmix/app
systemctl restart openmix
echo "OpenMix updated and restarted."
SCRIPT
chmod +x /usr/local/bin/update-openmix

cat > /etc/systemd/system/openmix.service <<UNIT
[Unit]
Description=OpenMix (headless; the iPad runs the board, screen and sound)
After=network-online.target
Wants=network-online.target

[Service]
Environment=DOTNET_CLI_TELEMETRY_OPTOUT=1
WorkingDirectory=/opt/openmix/app
ExecStart=/opt/openmix/app/OpenMix --ipad --content $CONTENT --port 5080
Restart=always
RestartSec=10

[Install]
WantedBy=multi-user.target
UNIT
systemctl daemon-reload
systemctl enable -q openmix
echo "==> Building OpenMix (a few minutes the first time)"
mkdir -p /opt/openmix
/usr/local/bin/update-openmix

if [ ! -f "$CONTENT/data/cards.csv" ]; then
  echo "!! No OpenMix content in $CONTENT yet; copy it over (deploy-openmix.ps1 does) and run: systemctl restart openmix" >&2
fi
touch "$CONTENT/.CaseCheck" 2>/dev/null && { [ -e "$CONTENT/.casecheck" ] || echo "!! $CONTENT is case-sensitive; some songs may not load" >&2; rm -f "$CONTENT/.CaseCheck"; }

echo "==> Tailscale (open the login link if one appears)"
command -v tailscale >/dev/null || curl -fsSL https://tailscale.com/install.sh | sh
tailscale up --hostname=openmix ${TS_AUTHKEY:+--authkey="$TS_AUTHKEY"}
tailscale serve --bg 5080
sleep 3
echo
(systemctl --no-pager --lines=12 status openmix || true) | head -20
echo
echo "All set. On the iPad (Tailscale on), open this in Bluefy and tap Start:"
tailscale serve status | grep -o 'https://[^ ]*' | head -1 | sed 's#/*$#/play.html#'
