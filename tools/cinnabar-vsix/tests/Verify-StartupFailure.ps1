$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$csc = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -find 'MSBuild\Current\Bin\Roslyn\csc.exe' |
    Select-Object -First 1
if (-not $csc) { throw 'Visual Studio Roslyn csc.exe was not found.' }
$directory = Join-Path ([System.IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $directory | Out-Null
try {
    $exe = Join-Path $directory 'StartupFailureSignalTests.exe'
    & $csc /nologo /target:exe "/out:$exe" (Join-Path $PSScriptRoot '..\StartupFailureSignal.cs') (Join-Path $PSScriptRoot 'StartupFailureSignalTests.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Startup failure signal test compilation failed.' }
    & $exe
    if ($LASTEXITCODE -ne 0) { throw 'Startup failure signal tests failed.' }
}
finally { Remove-Item -LiteralPath $directory -Recurse -Force }
