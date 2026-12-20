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

rem Lock-screen tile for fingerprint unlock (needs Visual Studio C++ build tools; skipped if they're missing).
call pc\PcRemote.CredentialProvider\build.cmd || echo Lock-screen component not built - fingerprint unlock "Set up" will be unavailable.

dotnet publish pc\PcRemote -c Release -o dist || exit /b 1
rem Same file under the setup name: run as PcRemote-Setup.exe it shows the installer.
copy /y dist\PcRemote.exe dist\PcRemote-Setup.exe >nul
echo.
echo Done: %cd%\dist\PcRemote.exe  and  %cd%\dist\PcRemote-Setup.exe
