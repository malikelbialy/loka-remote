@echo off
cd /d "%~dp0"
powershell -NoProfile -Command "Get-CimInstance Win32_Process | Where-Object { $_.ExecutablePath -like ((Get-Location).Path + '\*') } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }"
powershell -NoProfile -Command "Remove-Item ([Environment]::GetFolderPath('Startup')+'\Loka Remote.lnk') -ErrorAction SilentlyContinue; Remove-Item \"$env:LOCALAPPDATA\LokaRemote\" -Recurse -ErrorAction SilentlyContinue"
echo Loka Remote is off and its key is deleted. You can delete this folder now.
pause
