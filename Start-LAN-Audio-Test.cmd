@echo off
setlocal
cd /d "%~dp0"
title LAN Audio Sender

powershell.exe -NoProfile -Command "if (Get-NetTCPConnection -LocalPort 8787 -State Listen -ErrorAction SilentlyContinue) { exit 88 }"
if errorlevel 88 (
  echo.
  echo LAN Audio Sender is already running.
  ping.exe 127.0.0.1 -n 3 >nul
  exit /b 0
)

echo Starting LAN Audio Sender...
echo Close this window to stop it.
echo.
LanAudioTest.exe --capture-buffer-ms 10 --send-queue-ms 30

if errorlevel 1 (
  echo.
  echo The sender stopped with an error.
  pause
)
