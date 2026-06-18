@echo off
REM ============================================================
REM  Build RDR2Coop and package it to send to your friend.
REM  Just double-click this from anywhere - it finds the project
REM  and MSBuild on its own.
REM ============================================================

REM --- jump to the folder this .bat lives in (the project folder) ---
cd /d "%~dp0"
if not exist "RDR2Coop.csproj" (
    echo Could not find RDR2Coop.csproj next to this script.
    echo Make sure build_and_zip.bat stayed in the same folder as the project.
    pause
    exit /b 1
)

REM --- find MSBuild.exe (no Developer Command Prompt needed) ---
set "MSB=C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe"
if not exist "%MSB%" (
    for /f "usebackq tokens=*" %%i in (`"C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe" -latest -requires Microsoft.Component.MSBuild -find MSBuild\**\Bin\MSBuild.exe`) do set "MSB=%%i"
)
if not exist "%MSB%" (
    echo Could not find MSBuild automatically.
    echo Open "Developer Command Prompt for VS 2022", cd to the project folder, and run:
    echo    msbuild RDR2Coop.csproj -p:Configuration=Release -p:Platform=x64
    pause
    exit /b 1
)

echo Building with:
echo    "%MSB%"
echo.
"%MSB%" RDR2Coop.csproj -p:Configuration=Release -p:Platform=x64
if errorlevel 1 (
    echo.
    echo BUILD FAILED - see the errors above, fix them, run this again.
    pause
    exit /b 1
)

echo.
echo Packaging...
if exist dist rmdir /s /q dist
mkdir dist
copy /y bin\Release\RDR2Coop.dll dist\RDR2Coop.dll >nul
powershell -NoProfile -Command "Compress-Archive -Path 'dist\*' -DestinationPath 'RDR2Coop_for_friend.zip' -Force"

echo.
echo ============================================================
echo  Done.  Send this file to your friend:
echo     %CD%\RDR2Coop_for_friend.zip
echo  He drops RDR2Coop.dll into his scripts folder (over the old
echo  one) and keeps his own RDR2Coop.ini.
echo ============================================================
pause
