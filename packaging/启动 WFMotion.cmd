@echo off
cd /d "%~dp0"
if not exist WFMotion.exe (
  echo 找不到 WFMotion.exe，请确认本文件与 WFMotion.exe 在同一目录。
  pause & exit /b 1
)
echo 正在启动 WFMotion ...（窗口通常 1 秒内出现）
start "" WFMotion.exe
timeout /t 3 >nul
