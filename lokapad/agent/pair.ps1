# Shows a one-time code that connects an iPad to this laptop. Good for 10 minutes.
param([int]$Minutes = 10)
$ErrorActionPreference = 'Stop'
$Dir = $PSScriptRoot
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
$config = Get-Content -Raw (Join-Path $Dir 'config.json') | ConvertFrom-Json
$minutes = $Minutes

$alphabet = 'ABCDEFGHJKLMNPQRSTUVWXYZ23456789'  # no 0/O or 1/I to mix up
$bytes = New-Object byte[] 8
[Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
$code = -join ($bytes | ForEach-Object { $alphabet[$_ % $alphabet.Length] })
$expires = [DateTimeOffset]::UtcNow.AddMinutes($minutes).ToUnixTimeMilliseconds()

# The direct page on home Wi-Fi checks this file; the hosted page checks Firebase.
$codeFile = Join-Path $Dir 'pair-code.txt'
Set-Content -Path $codeFile -Value ($code + '|' + $expires) -NoNewline
$scheme = if ($config.db -match '^(127\.0\.0\.1|localhost):') { 'http://' } else { 'https://' }  # http only for the test double
$relay = [bool]$config.db
$pairUrl = $scheme + $config.db + '/pair/' + $code + '.json'
if ($relay) {
    $body = @{ room = $config.room; expires = $expires } | ConvertTo-Json -Compress
    Invoke-RestMethod -Method Put -Uri $pairUrl -Body $body -ContentType 'application/json' -TimeoutSec 15 | Out-Null
}

$ip = $null
try {
    $socket = New-Object Net.Sockets.Socket ([Net.Sockets.AddressFamily]::InterNetwork), ([Net.Sockets.SocketType]::Dgram), ([Net.Sockets.ProtocolType]::Udp)
    $socket.Connect('10.255.255.255', 1)
    $ip = $socket.LocalEndPoint.Address.ToString()
    $socket.Close()
} catch { }

$project = $config.db -replace '-default-rtdb\.firebaseio\.com$', ''
Write-Host ''
Write-Host '  On the iPad, open:' -ForegroundColor Gray
if ($relay) {
    Write-Host '    malikelbialy.github.io/loka-remote/lokapad' -ForegroundColor White
    Write-Host ('  Database:  ' + $project) -ForegroundColor Gray
} else {
    Write-Host ('    http://' + $ip + ':8765') -ForegroundColor White
}
Write-Host ''
Write-Host ('  Code:  ' + $code.Substring(0, 4) + ' ' + $code.Substring(4)) -ForegroundColor Yellow
Write-Host ''
if ($ip -and $relay) {
    Write-Host ('  Same code also works on home Wi-Fi at  http://' + $ip + ':8765') -ForegroundColor DarkGray
}
Write-Host ('  The code works for ' + $minutes + ' minutes, once.') -ForegroundColor DarkGray
Write-Host ''

$deadline = (Get-Date).AddMinutes($minutes)
$paired = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 2
    $stillThere = $true
    if ($relay) { try { $stillThere = $null -ne (Invoke-RestMethod -Uri $pairUrl -TimeoutSec 10) } catch { } }
    if (-not $stillThere -or -not (Test-Path $codeFile)) { $paired = $true; break }
}
if ($relay) { try { Invoke-RestMethod -Method Delete -Uri $pairUrl -TimeoutSec 10 | Out-Null } catch { } }
Remove-Item $codeFile -ErrorAction SilentlyContinue

if ($paired) {
    Write-Host '  iPad connected. You can close this window.' -ForegroundColor Green
} else {
    Write-Host '  The code ran out. Open "Pair LokaPad" on the desktop for a new one.' -ForegroundColor Red
}
Write-Host ''
