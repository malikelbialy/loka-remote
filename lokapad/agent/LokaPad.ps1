# LokaPad agent launcher. The Startup shortcut runs this hidden at every sign-in.
#   -Update   only download the newest files from the site, then exit (used by the installer)
param([switch]$Update)

$ErrorActionPreference = 'Stop'
$Dir = $PSScriptRoot
$Site = 'https://malikelbialy.github.io/loka-remote/lokapad/'
$LogFile = Join-Path $Dir 'lokapad.log'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

function Write-Log([string]$message) {
    try { Add-Content -Path $LogFile -Value ((Get-Date -Format 'yyyy-MM-dd HH:mm:ss ') + $message) } catch { }
}

# Returns $true when this launcher itself was replaced (the caller then starts the new copy).
function Update-Files {
    $manifest = Invoke-RestMethod -Uri ($Site + 'manifest.json?t=' + [DateTime]::UtcNow.Ticks) -TimeoutSec 15 -UseBasicParsing
    $versionFile = Join-Path $Dir 'version.txt'
    $current = if (Test-Path $versionFile) { (Get-Content -Raw $versionFile).Trim() } else { '' }
    if ($current -eq [string]$manifest.version) { return $false }
    $self = Join-Path $Dir 'LokaPad.ps1'
    $before = if (Test-Path $self) { (Get-FileHash $self).Hash } else { '' }
    foreach ($file in $manifest.files) {
        $target = Join-Path $Dir $file.to
        New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
        Invoke-WebRequest -Uri ($Site + $file.from + '?v=' + $manifest.version) -OutFile ($target + '.part') -TimeoutSec 30 -UseBasicParsing
        Move-Item -Force ($target + '.part') $target
    }
    Set-Content -Path $versionFile -Value $manifest.version
    Write-Log ('updated to ' + $manifest.version)
    return ((Get-FileHash $self).Hash -ne $before)
}

if ($Update) {
    Update-Files | Out-Null
    exit 0
}

try {
    if ($env:LOKAPAD_NO_UPDATE -ne '1' -and (Update-Files)) {
        Start-Process -FilePath 'powershell.exe' -WindowStyle Hidden -ArgumentList @(
            '-NoProfile', '-ExecutionPolicy', 'Bypass', '-WindowStyle', 'Hidden', '-File', ('"' + (Join-Path $Dir 'LokaPad.ps1') + '"'))
        exit 0
    }
} catch {
    Write-Log ('update skipped: ' + $_.Exception.Message)  # offline is fine, the installed copy runs
}

# One copy at a time.
$mutex = New-Object System.Threading.Mutex($false, 'Local\LokaPadAgent')
try {
    if (-not $mutex.WaitOne(0)) { exit 0 }
} catch [System.Threading.AbandonedMutexException] { }

$configFile = Join-Path $Dir 'config.json'
if (-not (Test-Path $configFile)) {
    Write-Log 'no config.json: run the installer first'
    exit 1
}
$config = Get-Content -Raw $configFile | ConvertFrom-Json

try {
    $references = foreach ($name in 'System.Drawing', 'System.Management', 'System.Web.Extensions') {
        [Reflection.Assembly]::LoadWithPartialName($name).Location
    }
    Add-Type -TypeDefinition (Get-Content -Raw -Encoding UTF8 (Join-Path $Dir 'agent.cs')) -ReferencedAssemblies $references
    [LokaPad.Agent]::Run($Dir, [string]$config.db, [string]$config.room)
} catch {
    Write-Log ('agent stopped: ' + ($_ | Out-String))
    exit 1
}
