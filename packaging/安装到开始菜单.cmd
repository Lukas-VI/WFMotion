@echo off
setlocal
set SRC=%~dp0WFMotion.exe
set DST=%LOCALAPPDATA%\Programs\WFMotion
if not exist "%SRC%" (
  echo 找不到 WFMotion.exe，请把本脚本放在解压后的同一目录运行。
  pause & exit /b 1
)
mkdir "%DST%" 2>nul
copy /y "%SRC%" "%DST%\WFMotion.exe" >nul
copy /y "%~dp0使用说明.txt" "%DST%\" >nul 2>nul
copy /y "%~dp0LICENSE" "%DST%\" >nul 2>nul
powershell -NoProfile -Command ^
  "$s=(New-Object -ComObject WScript.Shell); $lnk=$s.CreateShortcut([Environment]::GetFolderPath('Programs')+'\WFMotion.lnk'); $lnk.TargetPath='%DST%\WFMotion.exe'; $lnk.WorkingDirectory='%DST%'; $lnk.Save(); $d=$s.CreateShortcut([Environment]::GetFolderPath('Desktop')+'\WFMotion.lnk'); $d.TargetPath='%DST%\WFMotion.exe'; $d.WorkingDirectory='%DST%'; $d.Save()"
echo 安装完成：开始菜单 / 桌面 已创建 WFMotion 快捷方式。
echo 程序目录：%DST%
pause
