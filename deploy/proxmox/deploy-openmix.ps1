# Moves OpenMix to the Proxmox box: run in PowerShell on the Windows PC that has OpenMix's content.
#
#   powershell -ExecutionPolicy Bypass -File deploy\proxmox\deploy-openmix.ps1 -Pve 192.168.50.20
#
# It signs into the Proxmox host over SSH (root password; you'll be asked a few times unless you use an SSH key),
#  1. makes a case-insensitive volume at /srv/OpenMix and the "openmix" container (host-setup.sh),
#  2. copies this PC's OpenMix content there (skip with -SkipContent, e.g. on a re-run),
#  3. installs .NET, builds OpenMix from GitHub and starts it in iPad mode, then joins Tailscale (container-setup.sh).
# Options: -Ctid 120  -ContentGB 20  -Storage local-lvm  -Content <folder>  -SkipContent
param(
    [Parameter(Mandatory = $true)][string]$Pve,
    [int]$Ctid = 0,
    [int]$ContentGB = 20,
    [string]$Storage = 'local-lvm',
    [string]$Content = (Join-Path $env:LOCALAPPDATA 'OpenMix\content'),
    [switch]$SkipContent
)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not (Test-Path (Join-Path $env:USERPROFILE '.ssh\id_ed25519'))) {
    Write-Host 'Tip: you will type the Proxmox root password several times. To skip that, first run'
    Write-Host '  ssh-keygen -t ed25519      (press Enter at each question)'
    Write-Host "  type `$env:USERPROFILE\.ssh\id_ed25519.pub | ssh root@$Pve `"cat >> ~/.ssh/authorized_keys`""
}
$target = "root@$Pve"
function Run-Remote([string]$cmd, [switch]$Tty) {
    if ($Tty) { & ssh -t $target $cmd } else { & ssh $target $cmd }
    if ($LASTEXITCODE -ne 0) { throw "Step failed on $Pve (exit $LASTEXITCODE): $cmd" }
}

if (-not $SkipContent -and -not (Test-Path (Join-Path $Content 'data\cards.csv'))) {
    throw "No OpenMix content in $Content (expected data\cards.csv). Pass -Content <folder>, or -SkipContent."
}
if (-not $SkipContent) {
    $mb = [math]::Round(((Get-ChildItem $Content -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB)
    Write-Host "==> OpenMix content: $Content ($mb MB)"
}

Write-Host "==> Copying the setup scripts to $Pve"
Run-Remote 'mkdir -p /root/openmix-setup'
& scp (Join-Path $here 'host-setup.sh') (Join-Path $here 'container-setup.sh') "${target}:/root/openmix-setup/"
if ($LASTEXITCODE -ne 0) { throw 'Copying the setup scripts failed' }
Run-Remote "sed -i 's/\r$//' /root/openmix-setup/*.sh && chmod +x /root/openmix-setup/*.sh"   # in case Git gave them Windows line endings

Write-Host '==> Volume and container'
Run-Remote "CTID=$Ctid STORAGE=$Storage CONTENT_GB=$ContentGB bash /root/openmix-setup/host-setup.sh"

if (-not $SkipContent) {
    Write-Host "==> Copying the content (this can take a few minutes)"
    # into /srv/OpenMix/content itself, so everything lands inside the case-insensitive folder
    foreach ($item in Get-ChildItem -LiteralPath $Content) {
        Write-Host "    $($item.Name)"
        & scp -r -q $item.FullName "${target}:/srv/OpenMix/content/"
        if ($LASTEXITCODE -ne 0) { throw "Copying $($item.Name) failed" }
    }
    Run-Remote 'chown -R 100000:100000 /srv/OpenMix/content && du -sh /srv/OpenMix/content'
}

Write-Host '==> Building OpenMix in the container and joining Tailscale (open the login link if one appears)'
Run-Remote 'pct exec $(cat /root/openmix-setup/ctid) -- bash /root/container-setup.sh' -Tty
