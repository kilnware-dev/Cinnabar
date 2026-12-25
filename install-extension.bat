@echo off
cd /d "%~dp0"

for /f "usebackq delims=" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.Component.MSBuild -find MSBuild\Current\Bin\MSBuild.exe`) do (
    "%%i" "tools\cinnabar-vsix\Cinnabar.csproj" /restore /m /p:Configuration=Release /p:Platform=AnyCPU
    if errorlevel 1 goto failed
)

copy /y "tools\cinnabar-vsix\bin\Release\Cinnabar.vsix" ".\Cinnabar.vsix"
if errorlevel 1 goto failed

start "" "%~dp0Cinnabar.vsix"
exit /b 0

:failed
echo Build failed.
pause
exit /b 1