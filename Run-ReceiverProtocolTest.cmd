@echo off
setlocal EnableExtensions DisableDelayedExpansion

if not exist "%~dp0BarracudaMeter.exe" goto missing_exe
if not exist "%~dp0AWToolLIB2.dll" goto missing_dll

set "REPORT=%~dp0receiver-protocol-report.txt"
if exist "%REPORT%" del /q "%REPORT%"
if exist "%REPORT%" goto report_locked

echo Keep the receiver plugged in and the headset powered on.
echo Running protocol diagnostics. Please wait...
start "" /wait "%~dp0BarracudaMeter.exe" "--protocol-test-output=%REPORT%"
if errorlevel 1 goto run_failed
if not exist "%REPORT%" goto no_report

findstr /x /c:"PROTOCOL_TEST=FAIL" "%REPORT%" >nul
if not errorlevel 1 goto report_failed
findstr /x /c:"PROTOCOL_TEST=PASS" "%REPORT%" >nul
if errorlevel 1 goto report_failed

echo Report saved. Send this file back for analysis:
echo "%REPORT%"
echo A saved report does not mean the headset protocol is supported.
if /i not "%~1"=="/no-ui" start "" notepad.exe "%REPORT%"
if /i not "%~1"=="/no-ui" pause
exit /b 0

:missing_exe
echo ERROR: BarracudaMeter.exe is missing. Extract the entire ZIP first.
goto failed

:missing_dll
echo ERROR: AWToolLIB2.dll is missing. Extract the entire ZIP first.
goto failed

:report_locked
echo ERROR: Cannot replace the previous report. Check folder permissions.
goto failed

:run_failed
echo ERROR: The diagnostic program could not finish.
goto failed

:no_report
echo ERROR: No report was created. Extract to a writable folder and retry.
goto failed

:report_failed
echo ERROR: Diagnostics did not complete. Send any generated report back.
echo "%REPORT%"
goto failed

:failed
if /i not "%~1"=="/no-ui" pause
exit /b 1
