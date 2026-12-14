@echo off
title LAN Audio Sender
cd /d "%~dp0"
LanAudioTest.exe --capture-buffer-ms 10 --send-queue-ms 30
if errorlevel 1 pause
