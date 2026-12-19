@echo off
setlocal
cd /d "%~dp0"

echo ==============================================================
echo  STAR WARS: Squadrons - SimHub Telemetry Bridge Diagnostics
echo ==============================================================
echo.
echo Checking installed .NET Desktop Runtimes...
where dotnet >nul 2>nul
if %errorlevel% neq 0 (
    echo [WARNING] 'dotnet' was not found on PATH.
    echo You need the .NET 8 Desktop Runtime ^(x64^):
    echo   https://dotnet.microsoft.com/en-us/download/dotnet/8.0
    echo.
) else (
    dotnet --list-runtimes | findstr /I "WindowsDesktop"
    if %errorlevel% neq 0 (
        echo [ERROR] No Microsoft.WindowsDesktop.App runtime found!
        echo Install ".NET Desktop Runtime 8.0 ^(x64^)" ^(NOT just the Console/ASP.NET runtime^):
        echo   https://dotnet.microsoft.com/en-us/download/dotnet/8.0
        echo.
    )
)

echo.
echo Launching SquadronsSimHubBridge.exe...
"%~dp0SquadronsSimHubBridge.exe"
set EXITCODE=%errorlevel%

echo.
echo Exit code: %EXITCODE%
if exist "%LOCALAPPDATA%\SquadronsSimHubBridge\startup.log" (
    echo.
    echo --- Last lines of %LOCALAPPDATA%\SquadronsSimHubBridge\startup.log ---
    powershell -NoProfile -Command "Get-Content -LiteralPath \"$env:LOCALAPPDATA\SquadronsSimHubBridge\startup.log\" -Tail 25"
)

echo.
pause
