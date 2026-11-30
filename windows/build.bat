@echo off
rem Builds GameRoute.exe with the C# compiler that ships with Windows (.NET Framework 4).
rem Close Game Route first, otherwise the .exe is locked.
rem To reroute, GameRoute.exe needs wintun.dll (amd64) from https://www.wintun.net next to it.
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set REFS=/r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll
set OPTS=/nologo /target:winexe /optimize+ /platform:x64 /win32manifest:app.manifest
if not exist app.ico (
  "%CSC%" %OPTS% /out:GameRoute.exe %REFS% GameRoute.cs || goto failed
  rem (written to TEMP first: Windows Security may block new programs from writing into Documents)
  powershell -NoProfile -Command "$a=[Reflection.Assembly]::Load([IO.File]::ReadAllBytes('%~dp0GameRoute.exe')); $a.GetType('GameRoute.Icons').GetMethod('SaveIco').Invoke($null, @('%TEMP%\GameRoute-app.ico'))"
  copy /y "%TEMP%\GameRoute-app.ico" "%~dp0app.ico" >nul
)
"%CSC%" %OPTS% /out:GameRoute.exe /win32icon:app.ico %REFS% GameRoute.cs || goto failed
echo Built GameRoute.exe
exit /b 0
:failed
echo Build failed.
pause
exit /b 1
