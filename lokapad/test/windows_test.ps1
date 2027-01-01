# End-to-end test of the LokaPad agent on real Windows (GitHub Actions).
# Runs the agent against a local stand-in for Firebase and checks both ways in.
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
$dir = Join-Path $env:LOCALAPPDATA 'LokaPad'
$room = 'testroom' + ('x' * 24)
$db = '127.0.0.1:9100'
$fb = "http://$db"
$failures = @()
function Check([bool]$ok, [string]$what) {
    if ($ok) { Write-Host "ok    $what" } else { Write-Host "FAIL  $what" -ForegroundColor Red; $script:failures += $what }
}
function Wait-Until([scriptblock]$test, [int]$seconds = 20) {
    $end = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $end) { try { if (& $test) { return $true } } catch { }; Start-Sleep -Milliseconds 300 }
    return $false
}
function Fb([string]$method, [string]$path, $body = $null) {
    $json = if ($null -ne $body) { $body | ConvertTo-Json -Compress -Depth 5 } else { $null }
    $text = (Invoke-WebRequest -UseBasicParsing -Method $method -Uri "$fb/$path.json" -Body $json -ContentType 'application/json').Content
    if ($text -eq 'null') { return $null }
    return ($text | ConvertFrom-Json)
}
function LogHas([string]$text) { (Get-Content -Raw (Join-Path $dir 'lokapad.log')) -like "*$text*" }

# every script parses
foreach ($f in Get-ChildItem -Recurse $repo -Include *.ps1) {
    $errors = $null
    [System.Management.Automation.Language.Parser]::ParseFile($f.FullName, [ref]$null, [ref]$errors) | Out-Null
    Check ($errors.Count -eq 0) ("parses: " + $f.Name)
}

# install the files the way the manifest lays them out
$manifest = Get-Content -Raw (Join-Path $repo 'manifest.json') | ConvertFrom-Json
foreach ($file in $manifest.files) {
    $target = Join-Path $dir $file.to
    New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
    Copy-Item (Join-Path $repo $file.from) $target
}
@{ db = $db; room = $room } | ConvertTo-Json | Set-Content (Join-Path $dir 'config.json')

$mock = Start-Process python -ArgumentList @((Join-Path $PSScriptRoot 'mock_firebase.py'), '9100') -PassThru -WindowStyle Hidden
Start-Sleep 2
Fb PUT "rooms/$room/c/-old" @{ a = 'key'; k = 'Q'; s = 1 } | Out-Null   # left over from before: must be dropped

$env:LOKAPAD_TEST = '1'
$env:LOKAPAD_NO_UPDATE = '1'
$agent = Start-Process powershell.exe -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $dir 'LokaPad.ps1')) -PassThru -WindowStyle Hidden

Check (Wait-Until { (Fb GET "rooms/$room/s").n -ge 1 } 60) 'agent publishes its state to the relay'
$state = Fb GET "rooms/$room/s"
Write-Host ($state | ConvertTo-Json -Depth 4 -Compress)
Check ($state.lan -like 'http://*:8765/') 'state carries the direct link'
Check ($null -eq (Fb GET "rooms/$room/c/-old")) 'old commands are cleared at start'
Check (-not (LogHas 'key Q down')) 'old commands are not run'
$n1 = $state.n
Check (Wait-Until { (Fb GET "rooms/$room/s").n -gt $n1 } 10) 'state heartbeat keeps counting'

# relay: hold and release
Fb POST "rooms/$room/c" @{ a = 'key'; k = 'W'; s = 1; r = 'page1'; q = 1; t = @{ '.sv' = 'timestamp' } } | Out-Null
Check (Wait-Until { LogHas 'key W down' } 10) 'relay key down'
Fb POST "rooms/$room/c" @{ a = 'key'; k = 'W'; s = 0; r = 'page1'; q = 2; t = @{ '.sv' = 'timestamp' } } | Out-Null
Check (Wait-Until { LogHas 'key W up' } 10) 'relay key up'
Check (Wait-Until { $null -eq (Fb GET "rooms/$room/c") } 10) 'handled commands are deleted from the relay'

# relay: "up" overtakes its "down" -> a short tap, nothing stuck
Fb POST "rooms/$room/c" @{ a = 'key'; k = 'E'; s = 0; r = 'page1'; q = 11 } | Out-Null
Fb POST "rooms/$room/c" @{ a = 'key'; k = 'E'; s = 1; r = 'page1'; q = 10 } | Out-Null
Check (Wait-Until { LogHas 'key E up' } 10) 'late down becomes a tap'

# relay: a held key with no refresh is let go
Fb POST "rooms/$room/c" @{ a = 'key'; k = 'Space'; s = 1; r = 'page1'; q = 20 } | Out-Null
Check (Wait-Until { LogHas 'key Space down' } 10) 'space down'
Start-Sleep 1
Check (-not (LogHas 'key Space up')) 'space still held after 1 s'
Check (Wait-Until { LogHas 'key Space up' } 6) 'space let go when the iPad goes quiet'

# relay: stale command is skipped
Fb POST "rooms/$room/c" @{ a = 'key'; k = 'R'; s = 1; r = 'page1'; q = 30; t = 1000 } | Out-Null
Start-Sleep 3
Check (-not (LogHas 'key R down')) 'a command that waited too long is skipped'

# relay: other commands run without errors
Fb POST "rooms/$room/c" @{ a = 'vol'; d = 'up' } | Out-Null
Fb POST "rooms/$room/c" @{ a = 'mute'; t = 'mic' } | Out-Null
Start-Sleep 2

# apps, RAM, screen, per-app sound
Check (Wait-Until { (Fb GET "rooms/$room/s").apps.n -contains 'chrome' } 30) 'installed apps are found (Chrome on this runner)'
$opened = Invoke-RestMethod -TimeoutSec 20 -Method Post -Uri "http://127.0.0.1:8765/api/cmd?k=$room" -Body '{"a":"app","n":"chrome"}'
Check ($opened.ok -eq $true) 'Chrome opens from its Start menu shortcut'
$missing = Invoke-RestMethod -TimeoutSec 20 -Method Post -Uri "http://127.0.0.1:8765/api/cmd?k=$room" -Body '{"a":"app","n":"telegram"}'
Check ($missing.ok -eq $false) 'an app that is not installed says so'
$ram = Invoke-RestMethod -TimeoutSec 20 -Method Post -Uri "http://127.0.0.1:8765/api/cmd?k=$room" -Body '{"a":"ram"}'
Check ($ram.ok -eq $true -and $ram.apps -gt 0) ("free RAM trims apps (" + $ram.apps + " apps, " + $ram.mb + " MB)")
$wake = Invoke-RestMethod -TimeoutSec 20 -Method Post -Uri "http://127.0.0.1:8765/api/cmd?k=$room" -Body '{"a":"power","d":"wake"}'
Check ($wake.ok -eq $true) 'wake screen'
$lock = Invoke-RestMethod -TimeoutSec 20 -Method Post -Uri "http://127.0.0.1:8765/api/cmd?k=$room" -Body '{"a":"appvol","p":"nothing-here","v":50}'
Check ($lock.ok -eq $false) 'per-app volume answers for an app without sound'
Check (Wait-Until { (Get-ChildItem (Join-Path $dir 'icons2') -Filter *.png -ErrorAction SilentlyContinue).Count -gt 0 } 60) 'real app icons extracted from the shortcuts'

# direct mode on the LAN port
$web = Invoke-WebRequest -UseBasicParsing http://127.0.0.1:8765/
Check ($web.Content -like '*LokaPad*') 'direct page is served'
# the colour button switches the laptop wallpaper when the look pictures are there
Add-Type -AssemblyName System.Drawing
New-Item -ItemType Directory -Force (Join-Path $dir 'looks') | Out-Null
$bmp = New-Object System.Drawing.Bitmap 1920, 1080
$g = [System.Drawing.Graphics]::FromImage($bmp); $g.Clear([System.Drawing.Color]::FromArgb(255, 226, 189)); $g.Dispose()
$bmp.Save((Join-Path $dir 'looks\led.jpg'), [System.Drawing.Imaging.ImageFormat]::Jpeg); $bmp.Dispose()
# the blue picture arrives the easy way: downloaded into Downloads under its LokaPad name
$downloads = Join-Path $env:USERPROFILE 'Downloads'
New-Item -ItemType Directory -Force $downloads | Out-Null
$bmp = New-Object System.Drawing.Bitmap 1920, 1080
$g = [System.Drawing.Graphics]::FromImage($bmp); $g.Clear([System.Drawing.Color]::FromArgb(79, 179, 255)); $g.Dispose()
$bmp.Save((Join-Path $downloads 'lokapad-blue.jpg'), [System.Drawing.Imaging.ImageFormat]::Jpeg); $bmp.Dispose()
Fb POST "rooms/$room/c" @{ a = 'look'; v = 'led' } | Out-Null
Check (Wait-Until { (Fb GET "rooms/$room/w") -like 'data:image/jpeg;base64,*' } 30) 'laptop wallpaper reaches the relay'
Check (Wait-Until { $s = Fb GET "rooms/$room/s"; $s.lh.blue -and $s.lh.led } 40) 'both look pictures are announced'
Check ((Fb GET "rooms/$room/lk/blue") -like 'data:image/jpeg;base64,*') 'blue look picture (taken from Downloads) reaches the relay'
Check (Test-Path (Join-Path $dir 'looks\blue.jpg')) 'blue picture copied into the looks folder'
$lookPic = Invoke-WebRequest -UseBasicParsing "http://127.0.0.1:8765/api/look?k=$room&v=led"
Check ($lookPic.Headers['Content-Type'] -eq 'image/jpeg') 'look picture on the direct page'
$wall = Invoke-WebRequest -UseBasicParsing "http://127.0.0.1:8765/api/wall?k=$room"
Check ($wall.Headers['Content-Type'] -eq 'image/jpeg' -and $wall.RawContentLength -gt 1000) 'laptop wallpaper on the direct page'
$denied = $false
try { Invoke-WebRequest -UseBasicParsing 'http://127.0.0.1:8765/api/state?k=wrong' | Out-Null } catch { $denied = $_.Exception.Response.StatusCode.value__ -eq 403 }
Check $denied 'wrong key is refused'
$direct = Invoke-RestMethod "http://127.0.0.1:8765/api/state?k=$room"
Check ($null -ne $direct.stats) 'direct state'
Invoke-RestMethod -TimeoutSec 20 -Method Post -Uri "http://127.0.0.1:8765/api/cmd?k=$room" -Body '{"a":"key","k":"A","s":1,"r":"page2","q":1}' | Out-Null
Invoke-RestMethod -TimeoutSec 20 -Method Post -Uri "http://127.0.0.1:8765/api/cmd?k=$room" -Body '{"a":"key","k":"A","s":0,"r":"page2","q":2}' | Out-Null
Check ((LogHas 'key A down') -and (LogHas 'key A up')) 'direct key press'

# pairing: pair.ps1 makes a code, the direct page claims it
$pair = Start-Process powershell.exe -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $dir 'pair.ps1'), '-Minutes', '1') -PassThru -RedirectStandardOutput (Join-Path $env:TEMP 'pair.txt')
Check (Wait-Until { Test-Path (Join-Path $dir 'pair-code.txt') } 20) 'pair code made'
$code = ((Get-Content -Raw (Join-Path $dir 'pair-code.txt')) -split '\|')[0]
Check ((Fb GET "pair/$code").room -eq $room) 'pair code is in the relay'
$bad = Invoke-RestMethod "http://127.0.0.1:8765/api/pair?code=WRONG123"
Check ($null -eq $bad.room) 'wrong pair code is refused'
$good = Invoke-RestMethod "http://127.0.0.1:8765/api/pair?code=$code"
Check ($good.room -eq $room) 'right pair code gives the room'
Check ($pair.WaitForExit(15000)) 'pair window notices the iPad connected'
Write-Host (Get-Content -Raw (Join-Path $env:TEMP 'pair.txt'))
Check ($null -eq (Fb GET "pair/$code")) 'pair code is removed afterwards'

Write-Host '----- agent log -----'
Get-Content (Join-Path $dir 'lokapad.log')
Get-ChildItem (Join-Path $dir 'icons') -ErrorAction SilentlyContinue | Format-Table Name, Length
Stop-Process -Id $agent.Id -Force -ErrorAction SilentlyContinue
Stop-Process -Id $mock.Id -Force -ErrorAction SilentlyContinue
if ($failures.Count) { Write-Host ("{0} checks failed" -f $failures.Count) -ForegroundColor Red; exit 1 }
Write-Host 'all checks passed' -ForegroundColor Green
