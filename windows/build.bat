@echo off
rem Builds Riftline.exe with the C# compiler that ships with Windows (.NET Framework 4).
rem Close Riftline first, otherwise the .exe is locked.
rem It builds wintun.dll (fetched once by get-wintun.ps1, pinned and checked) into Riftline.exe.
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set REFS=/r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll
set OPTS=/nologo /target:winexe /optimize+ /platform:x64 /win32manifest:app.manifest
if not exist wintun.dll powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0get-wintun.ps1" || goto failed
set RES=/resource:wintun.dll,Riftline.wintun.dll /resource:wintun-LICENSE.txt,Riftline.wintun-LICENSE.txt
if not exist app.ico (
  "%CSC%" %OPTS% /out:Riftline.exe %REFS% Riftline.cs || goto failed
  rem (written to TEMP first: Windows Security may block new programs from writing into Documents)
  powershell -NoProfile -Command "$a=[Reflection.Assembly]::Load([IO.File]::ReadAllBytes('%~dp0Riftline.exe')); $a.GetType('Riftline.Icons').GetMethod('SaveIco').Invoke($null, @('%TEMP%\Riftline-app.ico'))"
  copy /y "%TEMP%\Riftline-app.ico" "%~dp0app.ico" >nul
)
"%CSC%" %OPTS% /out:Riftline.exe /win32icon:app.ico %RES% %REFS% Riftline.cs || goto failed
echo Built Riftline.exe
exit /b 0
:failed
echo Build failed.
pause
exit /b 1
