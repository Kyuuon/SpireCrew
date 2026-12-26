@echo off
setlocal
set "NODE_OPTIONS="
set "NODE_PATH="
for %%I in (node.exe) do set "PLAYER_NODE=%%~$PATH:I"
if not defined PLAYER_NODE (
  echo Install Node.js 22 or newer from https://nodejs.org/ and reopen start.cmd.
  pause
  exit /b 1
)
"%PLAYER_NODE%" "%~dp0start.mjs" %*
if errorlevel 1 (
  pause
  exit /b 1
)
