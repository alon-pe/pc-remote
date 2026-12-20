@echo off
rem Builds a full release into dist\release-<version>: the four files to attach to a GitHub release
rem (PcRemote-Setup.exe, PcRemote.exe, PcRemote.apk, latest.json). Needs the release key: tools\make-release-key.ps1.
setlocal
cd /d "%~dp0"
if not exist mobile\android\key.properties (
  echo No release key yet. Run this once first:  powershell -ExecutionPolicy Bypass -File tools\make-release-key.ps1
  exit /b 1
)
rem Flutter's packages and the Android SDK in fixed folders (not in AppData, which some sandboxed apps replace).
if not defined PUB_CACHE set PUB_CACHE=%USERPROFILE%\.pub-cache
if not defined ANDROID_HOME if exist "%USERPROFILE%\dev\android-sdk" set ANDROID_HOME=%USERPROFILE%\dev\android-sdk
set FLUTTER=flutter
where flutter >nul 2>nul || set FLUTTER=%USERPROFILE%\dev\flutter\bin\flutter.bat

pushd mobile
call "%FLUTTER%" build apk --release || (popd & exit /b 1)
popd
call "%~dp0publish.cmd" || exit /b 1

for /f "tokens=3 delims=<>" %%v in ('findstr /c:"<Version>" pc\PcRemote\PcRemote.csproj') do set VER=%%v
set OUT=dist\release-%VER%
if exist "%OUT%" rmdir /s /q "%OUT%"
mkdir "%OUT%"
move /y dist\PcRemote-Setup.exe "%OUT%\" >nul
move /y dist\PcRemote.exe "%OUT%\" >nul
move /y dist\latest.json "%OUT%\" >nul
copy /y mobile\build\app\outputs\flutter-apk\app-release.apk "%OUT%\PcRemote.apk" >nul
echo.
echo Release %VER% is ready in %cd%\%OUT%
echo Attach all four files to a new GitHub release named v%VER%, without renaming them.
explorer "%OUT%"

exit /b 0
