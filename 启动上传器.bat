@echo off
chcp 65001 >nul 2>&1
setlocal enabledelayedexpansion
cd /d "%~dp0"

rem First run: copy steam_api64.dll from the game folder.
rem That file is Valve's, ships with the game, cannot be redistributed here.

if exist "steam_api64.dll" goto :run
if not exist "steam_appid.txt" echo 4348910>steam_appid.txt

echo.
echo   steam_api64.dll not found. Looking for your game folder...

set "SP="
for /f "tokens=2,*" %%a in ('reg query "HKCU\Software\Valve\Steam" /v SteamPath 2^>nul ^| findstr SteamPath') do set "SP=%%b"
if not defined SP goto :manual
set "SP=!SP:/=\!"

set "FOUND="
set "GAMEDIR=!SP!\steamapps\common\Probably Stolen"
if exist "!GAMEDIR!\Probably Stolen_Data\Plugins\x86_64\steam_api64.dll" set "FOUND=!GAMEDIR!\Probably Stolen_Data\Plugins\x86_64"
if not defined FOUND if exist "!GAMEDIR!\steam_api64.dll" set "FOUND=!GAMEDIR!"
if not defined FOUND goto :manual

copy /y "!FOUND!\steam_api64.dll" "steam_api64.dll" >nul
echo   Copied from: !FOUND!
goto :run

:manual
echo.
echo   Could not locate it automatically.
echo   Copy steam_api64.dll from your game folder into this folder.
echo   It is here:
echo     ^<Steam library^>\steamapps\common\Probably Stolen\Probably Stolen_Data\Plugins\x86_64\
echo.
pause
exit /b 1

:run
rem Tray mode: no console window. Icon sits in the notification area.
rem Right-click it to quit, or to turn off autostart.
start "" "PsuUpload.exe" --tray
exit /b 0
