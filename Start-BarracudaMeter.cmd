@echo off
setlocal

rem 便携版启动入口：用户只需双击本文件或 BarracudaMeter.exe。
rem 先检查关键文件，避免 DLL 缺失时出现没有解释的启动失败。
if not exist "%~dp0BarracudaMeter.exe" (
  echo 找不到 BarracudaMeter.exe，请确认压缩包已完整解压。
  pause
  exit /b 1
)
if not exist "%~dp0AWToolLIB2.dll" (
  echo 找不到 AWToolLIB2.dll，请确认压缩包已完整解压。
  pause
  exit /b 1
)

start "" "%~dp0BarracudaMeter.exe"
exit /b 0
