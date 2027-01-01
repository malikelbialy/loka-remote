# LokaPad installer. On the laptop, in PowerShell:
#   irm https://malikelbialy.github.io/loka-remote/lokapad/install.ps1 | iex
# Safe to run again: it updates the files and keeps your pairing.
$ErrorActionPreference = 'Stop'
$Site = 'https://malikelbialy.github.io/loka-remote/lokapad/'
$Dir = Join-Path $env:LOCALAPPDATA 'LokaPad'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

function Step([string]$text) { Write-Host ('  ' + $text) -ForegroundColor Cyan }

function ConvertTo-DatabaseHost([string]$text) {
    $t = $text.Trim().ToLower() -replace '^https?://', ''
    $t = ($t -split '/')[0]
    if ($t -match '-default-rtdb$') { return $t + '.firebaseio.com' }
    if ($t -notmatch '\.') { return $t + '-default-rtdb.firebaseio.com' }
    return $t
}

function New-Secret([int]$length) {
    $alphabet = 'abcdefghijklmnopqrstuvwxyz0123456789'
    $bytes = New-Object byte[] $length
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    return -join ($bytes | ForEach-Object { $alphabet[$_ % $alphabet.Length] })
}

Write-Host ''
Write-Host '  LokaPad' -ForegroundColor White
Write-Host ''

Step '[1/4] Stopping the old copy...'
Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" |
    Where-Object { $_.CommandLine -like '*LokaPad.ps1*' -and $_.ProcessId -ne $PID } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }

Step '[2/4] Downloading...'
New-Item -ItemType Directory -Force -Path $Dir | Out-Null
Remove-Item (Join-Path $Dir 'version.txt') -ErrorAction SilentlyContinue
Invoke-WebRequest -Uri ($Site + 'agent/LokaPad.ps1?t=' + [DateTime]::UtcNow.Ticks) -OutFile (Join-Path $Dir 'LokaPad.ps1') -UseBasicParsing
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $Dir 'LokaPad.ps1') -Update
if ($LASTEXITCODE -ne 0) { throw 'download failed' }

Step '[3/4] Connecting to your Firebase database...'
$configFile = Join-Path $Dir 'config.json'
$wasPaired = Test-Path $configFile
$config = if (Test-Path $configFile) { Get-Content -Raw $configFile | ConvertFrom-Json } else { $null }
$tries = 0
while ($true) {
    if (++$tries -gt 5) { throw 'Could not reach the Firebase database.' }
    if (-not $config -or $null -eq $config.db) {
        Write-Host ''
        Write-Host '  Paste the Realtime Database link from Firebase' -ForegroundColor White
        Write-Host '  (looks like https://your-project-default-rtdb.firebaseio.com/)' -ForegroundColor DarkGray
        Write-Host '  or just press Enter to use LokaPad on home Wi-Fi only (add Firebase later by running this again)' -ForegroundColor DarkGray
        $answer = Read-Host '  Link'
        $db = if ($answer) { ConvertTo-DatabaseHost $answer } else { '' }
        $config = [pscustomobject]@{ db = $db; room = $(if ($config -and $config.room) { $config.room } else { New-Secret 32 }) }
    }
    if ($config.db -eq '') { break }  # Wi-Fi only
    try {
        $scheme = if ($config.db -match '^(127\.0\.0\.1|localhost):') { 'http://' } else { 'https://' }  # http only for the test double
        Invoke-RestMethod -Method Put -Uri ($scheme + $config.db + '/rooms/' + $config.room + '/t.json') -Body '{".sv":"timestamp"}' -ContentType 'application/json' -TimeoutSec 15 | Out-Null
        break
    } catch {
        Write-Host ('  That database said no: ' + $_.Exception.Message) -ForegroundColor Red
        Write-Host '  Check the link, and that the rules from the guide are published.' -ForegroundColor DarkGray
        $config.db = $null
    }
}
$config | ConvertTo-Json | Set-Content -Path $configFile -Encoding UTF8

Step '[4/4] Starting with Windows...'
$launch = '--headless powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + (Join-Path $Dir 'LokaPad.ps1') + '"'
$shell = New-Object -ComObject WScript.Shell
$startup = $shell.CreateShortcut((Join-Path ([Environment]::GetFolderPath('Startup')) 'LokaPad.lnk'))
$startup.TargetPath = Join-Path $env:WINDIR 'System32\conhost.exe'
$startup.Arguments = $launch
$startup.WindowStyle = 7
$startup.Save()
$pair = $shell.CreateShortcut((Join-Path ([Environment]::GetFolderPath('Desktop')) 'Pair LokaPad.lnk'))
$pair.TargetPath = 'powershell.exe'
$pair.Arguments = '-NoProfile -ExecutionPolicy Bypass -NoExit -File "' + (Join-Path $Dir 'pair.ps1') + '"'
$pair.IconLocation = (Join-Path $env:WINDIR 'System32\imageres.dll') + ',27'
$pair.Save()
if ($env:LOKAPAD_CI -ne '1') {
    Start-Process -FilePath (Join-Path $env:WINDIR 'System32\conhost.exe') -ArgumentList $launch
}

Write-Host ''
Write-Host '  LokaPad is running and will start by itself with Windows.' -ForegroundColor Green
Write-Host '  If Windows asks whether PowerShell may use the network, allow Private networks:' -ForegroundColor DarkGray
Write-Host '  that is the faster direct mode for game keys on home Wi-Fi.' -ForegroundColor DarkGray
# a separate PowerShell with Bypass, so a locked execution policy doesn't stop it (nothing machine-wide changes)
if ($wasPaired) {
    Write-Host '  Your iPad stays connected. For a new code, open "Pair LokaPad" on the desktop.' -ForegroundColor Green
} elseif ($env:LOKAPAD_CI -ne '1') {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $Dir 'pair.ps1')
}
