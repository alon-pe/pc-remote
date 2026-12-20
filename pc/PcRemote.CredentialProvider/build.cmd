@echo off
rem Builds PcRemoteCredProv.dll (x64, static C runtime so it has no dependencies inside LogonUI)
rem and copies it into pc\PcRemote\Unlock\ so the PC Remote build embeds it.
setlocal
cd /d "%~dp0"
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
if not exist "%VSWHERE%" ( echo Visual Studio C++ build tools not found. & exit /b 1 )
for /f "usebackq tokens=*" %%i in (`call "%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VS=%%i"
if not defined VS ( echo Visual Studio C++ build tools not found. & exit /b 1 )
call "%VS%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
if not exist obj mkdir obj
cl /nologo /c /O2 /MT /W4 /EHsc /permissive- /std:c++17 /DUNICODE /D_UNICODE /Foobj\ Dll.cpp Provider.cpp Logon.cpp || exit /b 1
link /nologo /DLL /OUT:obj\PcRemoteCredProv.dll /DEF:PcRemoteCredProv.def obj\Dll.obj obj\Provider.obj obj\Logon.obj ^
     ole32.lib advapi32.lib secur32.lib shlwapi.lib user32.lib || exit /b 1
copy /y obj\PcRemoteCredProv.dll ..\PcRemote\Unlock\PcRemoteCredProv.dll >nul
echo Built PcRemoteCredProv.dll
