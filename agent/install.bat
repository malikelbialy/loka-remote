@echo off
setlocal
cd /d "%~dp0"
title Loka Remote

set "PY="
py -3 -c "import sys;sys.exit(sys.version_info<(3,10))" >nul 2>&1 && set "PY=py -3"
if not defined PY python -c "import sys;sys.exit(sys.version_info<(3,10))" >nul 2>&1 && set "PY=python"
if not defined PY (
  echo Python 3.10 or newer is missing. Install it from python.org, then run this file again.
  pause
  exit /b 1
)

echo [1/3] Setting up Python packages...
if not exist venv\Scripts\python.exe %PY% -m venv venv || goto failed
venv\Scripts\python.exe -m pip install -q --disable-pip-version-check -r requirements.txt || goto failed

echo [2/3] Downloading the Cloudflare tunnel (about 60 MB)...
if not exist cloudflared.exe (
  curl.exe -fL --retry 3 -o cloudflared.part https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe || goto failed
  move /y cloudflared.part cloudflared.exe >nul
)

echo [3/3] Starting with Windows...
powershell -NoProfile -Command "$s=(New-Object -ComObject WScript.Shell).CreateShortcut([Environment]::GetFolderPath('Startup')+'\Loka Remote.lnk');$s.TargetPath='%~dp0venv\Scripts\pythonw.exe';$s.Arguments='agent.py';$s.WorkingDirectory='%~dp0';$s.Save()" || goto failed

if "%LOKA_CI%"=="1" exit /b 0
start "" venv\Scripts\pythonw.exe agent.py
start "" venv\Scripts\pythonw.exe agent.py --pair
echo.
echo Done. Scan the QR code with your phone.
timeout /t 6 >nul
exit /b 0

:failed
echo.
echo Something went wrong. Send Claude a photo of this window.
pause
exit /b 1
