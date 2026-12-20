@echo off
rem Builds dist\PcRemote.exe: one self-contained file, no .NET install needed on the PC that runs it.
rem If mobile\build\app\outputs\flutter-apk\app-release.apk exists, it is embedded so phones can install it.
setlocal
cd /d "%~dp0"

set APK=mobile\build\app\outputs\flutter-apk\app-release.apk
if exist "%APK%" (
  if not exist pc\PcRemote\mobile mkdir pc\PcRemote\mobile
  copy /y "%APK%" pc\PcRemote\mobile\PcRemote.apk >nul
  echo Embedding Android app from %APK%
) else (
  echo No Android APK found - building without it. Run "flutter build apk --release" in mobile\ to include it.
)

rem Release key (tools\make-release-key.ps1): the PC app embeds its public part to check update files.
set KEYPROPS=mobile\android\key.properties
if not exist pc\PcRemote\Update mkdir pc\PcRemote\Update
if exist "%KEYPROPS%" (
  dotnet run --project tools\releasesign -c Release -- pubkey "%KEYPROPS%" pc\PcRemote\Update\update-key.cer || exit /b 1
) else (
  del /q pc\PcRemote\Update\update-key.cer 2>nul
  echo No release key - this build won't check for updates. Run tools\make-release-key.ps1 once to make one.
)

rem Lock-screen tile for fingerprint unlock (needs Visual Studio C++ build tools; skipped if they're missing).
call pc\PcRemote.CredentialProvider\build.cmd || echo Lock-screen component not built - fingerprint unlock "Set up" will be unavailable.

dotnet publish pc\PcRemote -c Release -o dist || exit /b 1
rem Same file under the setup name: run as PcRemote-Setup.exe it shows the installer.
copy /y dist\PcRemote.exe dist\PcRemote-Setup.exe >nul
rem latest.json for the GitHub release: versions, checksums and a signature the apps check.
if exist "%KEYPROPS%" if exist "%APK%" (
  dotnet run --project tools\releasesign -c Release --no-build -- manifest "%KEYPROPS%" dist\latest.json dist\PcRemote-Setup.exe "%APK%" mobile\pubspec.yaml || exit /b 1
)
echo.
echo Done: %cd%\dist\PcRemote.exe  and  %cd%\dist\PcRemote-Setup.exe
