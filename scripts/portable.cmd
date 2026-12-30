@echo off
setlocal
chcp 65001 >nul
set "NODE_OPTIONS="
set "NODE_PATH="
if not exist "%~dp0player\node.exe" goto incomplete
if not exist "%~dp0player\codex.exe" goto incomplete
"%~dp0player\node.exe" "%~dp0player\start.mjs" %*
if errorlevel 1 goto failed
exit /b 0
:incomplete
echo 请先将整个压缩包解压到同一个文件夹，再双击 start.cmd。
:failed
pause
exit /b 1
