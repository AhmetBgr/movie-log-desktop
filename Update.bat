@echo off
rem Closes Movie Log, builds the current code into the publish folder and starts it again.
cd /d "%~dp0"
taskkill /IM MovieLog.exe >nul 2>&1
set tries=0
:wait
tasklist /FI "IMAGENAME eq MovieLog.exe" | "%SystemRoot%\System32\find.exe" /I "MovieLog.exe" >nul || goto build
set /a tries+=1
if %tries% GEQ 15 (
    echo Movie Log is still open. Close it and run this again.
    pause
    exit /b 1
)
ping -n 2 127.0.0.1 >nul
goto wait
:build
echo Updating Movie Log...
dotnet publish -c Release -o publish --nologo -v quiet -clp:ErrorsOnly
if errorlevel 1 (
    echo The update failed. See the messages above.
    pause
    exit /b 1
)
start "" "publish\MovieLog.exe"
