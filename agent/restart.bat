@echo off
cd /d "%~dp0"
powershell -NoProfile -Command "$here=(Get-Location).Path; Get-CimInstance Win32_Process | Where-Object { $_.ExecutablePath -like ($here + '\*') -or ($_.Name -like 'python*' -and $_.CommandLine -like ('*' + $here + '*agent.py*')) } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }"
timeout /t 2 /nobreak >nul 2>&1 || ping -n 3 127.0.0.1 >nul
start "" venv\Scripts\pythonw.exe agent.py
