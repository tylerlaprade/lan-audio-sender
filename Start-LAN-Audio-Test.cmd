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

set "SENDER_PROJECT=%~dp0LanAudioTest.csproj"
set "SENDER_OUTPUT=%~dp0.runtime"
set "SENDER_EXE=%SENDER_OUTPUT%\LanAudioTest.exe"

if not exist "%SENDER_PROJECT%" (
  echo.
  echo The Git checkout is incomplete: LanAudioTest.csproj was not found.
  echo Start the sender with the desktop shortcut that points to the checkout.
  pause
  exit /b 1
)

echo Checking the Git checkout build...
dotnet build "%SENDER_PROJECT%" --configuration Release --output "%SENDER_OUTPUT%" --nologo --verbosity quiet
if errorlevel 1 (
  echo.
  echo The current checkout did not build, so no older sender was started.
  echo Fix the build or restore the checkout, then try again.
  pause
  exit /b 1
)

if not exist "%SENDER_EXE%" (
  echo.
  echo The build succeeded but the sender executable was not found:
  echo %SENDER_EXE%
  pause
  exit /b 1
)

echo Starting LAN Audio Sender...
echo Close this window to stop it.
echo.
"%SENDER_EXE%" --capture-buffer-ms 10 --send-queue-ms 30

if errorlevel 1 (
  echo.
  echo The sender stopped with an error.
  pause
)
