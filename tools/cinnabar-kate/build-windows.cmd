@echo off
setlocal
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo .NET Framework C# compiler not found. 1>&2
  exit /b 1
)
set "OUT=%~dp0..\..\.build\cinnabar-kate-windows"
if not exist "%OUT%" mkdir "%OUT%"
"%CSC%" /nologo /target:exe /platform:anycpu /optimize+ /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll "/out:%OUT%\CinnabarKateLsp.exe" "%~dp0CinnabarKateWindows.cs" "%~dp0KateWindowsRun.cs" "%~dp0KateWindowsDocuments.cs" "%~dp0KateWindowsDap.cs" "%~dp0KateWindowsDebugConsole.cs" "%~dp0KateWindowsWorkspace.cs"
exit /b %errorlevel%
