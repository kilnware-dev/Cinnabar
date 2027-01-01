$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$csc = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -find 'MSBuild\Current\Bin\Roslyn\csc.exe' |
    Select-Object -First 1
if (-not $csc) { throw 'Visual Studio Roslyn csc.exe was not found.' }
$newtonsoft = Join-Path $env:USERPROFILE '.nuget\packages\newtonsoft.json\13.0.3\lib\net45\Newtonsoft.Json.dll'
if (-not (Test-Path -LiteralPath $newtonsoft)) { throw 'Restore Cinnabar VSIX NuGet packages first.' }
$directory = Join-Path ([System.IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $directory | Out-Null
try {
    $exe = Join-Path $directory 'LaunchMetadataTests.exe'
    Copy-Item -LiteralPath $newtonsoft -Destination $directory
    & $csc /nologo /target:exe "/out:$exe" "/reference:$newtonsoft" (Join-Path $PSScriptRoot '..\LaunchMetadata.cs') (Join-Path $PSScriptRoot '..\NativeDebugSymbols.cs') (Join-Path $PSScriptRoot 'LaunchMetadataTests.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Launch metadata test compilation failed.' }
    & $exe
    if ($LASTEXITCODE -ne 0) { throw 'Launch metadata tests failed.' }
    $feedback = Join-Path $directory 'CommandFeedbackTests.exe'
    & $csc /nologo /target:exe "/out:$feedback" "/reference:$newtonsoft" (Join-Path $PSScriptRoot '..\LaunchMetadata.cs') (Join-Path $PSScriptRoot '..\CommandFeedback.cs') (Join-Path $PSScriptRoot 'CommandFeedbackTests.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Command feedback test compilation failed.' }
    & $feedback
    if ($LASTEXITCODE -ne 0) { throw 'Command feedback tests failed.' }
}
finally {
    Remove-Item -LiteralPath (Join-Path $directory 'LaunchMetadataTests.exe') -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath (Join-Path $directory 'CommandFeedbackTests.exe') -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath (Join-Path $directory 'Newtonsoft.Json.dll') -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $directory -Force
}
