@echo off
rem CR option key levels - installer for ATAS on Windows (English-only text: cmd.exe garbles UTF-8 on the default codepage)
setlocal
set "SRC=%~dp0CR.OptionKeyLevels.dll"
echo.
echo  CR option key levels - ATAS installer
echo  -------------------------------------
if not exist "%SRC%" (
  echo  [X] CR.OptionKeyLevels.dll not found next to this script. Extract the whole zip first.
  pause
  exit /b 1
)
rem A loaded DLL is locked and cannot be replaced.
tasklist /FI "IMAGENAME eq OFT.Platform.exe" 2>nul | find /I "OFT.Platform.exe" >nul
if not errorlevel 1 (
  echo  [!] ATAS is running. Close ATAS completely, then run install.bat again.
  pause
  exit /b 1
)
rem The ATAS data folder is created the first time ATAS runs.
set "ROOT="
if exist "%APPDATA%\ATAS" set "ROOT=%APPDATA%\ATAS"
if not defined ROOT if exist "%USERPROFILE%\Documents\ATAS" set "ROOT=%USERPROFILE%\Documents\ATAS"
if not defined ROOT (
  echo  [X] ATAS data folder not found. Start ATAS once, close it, then run install.bat again.
  echo      Manual install: copy CR.OptionKeyLevels.dll into the "Indicators" folder of your ATAS data folder.
  pause
  exit /b 1
)
if not exist "%ROOT%\Indicators" mkdir "%ROOT%\Indicators"
copy /Y "%SRC%" "%ROOT%\Indicators\CR.OptionKeyLevels.dll" >nul
if errorlevel 1 (
  echo  [X] Copy failed: %ROOT%\Indicators
  pause
  exit /b 1
)
echo  [OK] Installed to %ROOT%\Indicators
echo.
echo  Start ATAS, add the indicator "CR option key levels" to an ES / MES chart,
echo  then paste your licence into the indicator setting "License".
echo.
pause
