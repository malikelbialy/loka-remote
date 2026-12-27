@echo off
cd /d "%~dp0"
powershell -NoProfile -Command "$here=(Get-Location).Path; Get-CimInstance Win32_Process | Where-Object { $_.ExecutablePath -like ($here + '\*') -or ($_.Name -like 'python*' -and $_.CommandLine -like ('*' + $here + '*agent.py*')) } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }"
powershell -NoProfile -Command "Remove-Item ([Environment]::GetFolderPath('Startup')+'\Loka Remote.lnk') -ErrorAction SilentlyContinue; Remove-Item \"$env:LOCALAPPDATA\LokaRemote\" -Recurse -ErrorAction SilentlyContinue"
echo Loka Remote is off and its key is deleted. You can delete this folder now.
pause
