@echo off
setlocal EnableExtensions DisableDelayedExpansion
if not exist "%~dp0BarracudaMeter.exe" (
  echo ERROR: BarracudaMeter.exe is missing. Extract the entire ZIP first.
  pause
  exit /b 1
)
if not exist "%~dp0AWToolLIB2.dll" (
  echo ERROR: AWToolLIB2.dll is missing. Extract the entire ZIP first.
  pause
  exit /b 1
)

start "" "%~dp0BarracudaMeter.exe"
exit /b 0
