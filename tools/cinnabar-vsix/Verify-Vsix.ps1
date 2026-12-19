param([Parameter(Mandatory = $true)][string]$Vsix)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Vsix).Path)
function Read-Entry($Entry) {
    $reader = [IO.StreamReader]::new($Entry.Open())
    try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
}
try {
    $manifestEntry = $archive.GetEntry('extension.vsixmanifest')
    if (!$manifestEntry) { throw 'VSIX manifest missing.' }
    [xml]$manifest = Read-Entry $manifestEntry
    $assets = $manifest.SelectNodes("//*[local-name()='Asset']")
    if (!($assets | Where-Object { $_.Type -eq 'Microsoft.VisualStudio.MefComponent' })) {
        throw 'Cinnabar MEF component asset missing.'
    }
    $package = $assets | Where-Object { $_.Type -eq 'Microsoft.VisualStudio.VsPackage' }
    if (!$package) { throw 'Cinnabar command package asset missing.' }
    $registered = $false
    foreach ($asset in $package) {
        $path = ([string]$asset.Path).Replace('\','/').TrimStart('/')
        $entry = $archive.GetEntry($path)
        if (!$entry -or !$entry.FullName.EndsWith('.pkgdef', [StringComparison]::OrdinalIgnoreCase)) { continue }
        $definition = Read-Entry $entry
        if ($definition -match '(?i)1B57D0D0-9BCC-4D14-911B-142A9E12E83B' -and
            $definition -match '(?i)Menus\.ctmenu') {
            $section = [regex]::Match($definition, '(?im)^\[[^\r\n]*\\Packages\\\{1B57D0D0-9BCC-4D14-911B-142A9E12E83B\}\]\s*\r?\n([^\[]*)')
            $codeBase = [regex]::Match($section.Groups[1].Value, '(?im)^"CodeBase"\s*=\s*"\$PackageFolder\$[\\/]+Cinnabar\.dll"\s*$')
            if (!$codeBase.Success) {
                throw 'Cinnabar package must register CodeBase as $PackageFolder$\Cinnabar.dll.'
            }
            $directory = $path.Substring(0, $path.Length - $entry.Name.Length)
            if (!$archive.GetEntry($directory + 'Cinnabar.dll')) {
                throw 'Cinnabar package CodeBase does not resolve to a DLL inside the VSIX.'
            }
            $registered = $true
        }
    }
    if (!$registered) { throw 'Cinnabar VSIX has no package definition registering its command table.' }

    $assemblyEntry = $archive.Entries | Where-Object { $_.Name -eq 'Cinnabar.dll' } | Select-Object -First 1
    if (!$assemblyEntry) { throw 'Cinnabar assembly missing.' }
    $stream = $assemblyEntry.Open()
    $bytes = [IO.MemoryStream]::new()
    try {
        $stream.CopyTo($bytes)
        $assembly = [Reflection.Assembly]::ReflectionOnlyLoad($bytes.ToArray())
        $names = $assembly.GetManifestResourceNames()
        $menuFound = [bool]($names | Where-Object { $_ -match '(?i)(^|\.)Menus\.ctmenu$' })
        # Some SDK versions place VSCT output in the package resource set.
        foreach ($name in ($names | Where-Object { $_ -match '(?i)\.resources$' })) {
            if ($menuFound) { break }
            $resourceStream = $assembly.GetManifestResourceStream($name)
            $resources = [Resources.ResourceReader]::new($resourceStream)
            try {
                $enumerator = $resources.GetEnumerator()
                while ($enumerator.MoveNext()) {
                    if ($enumerator.Key -eq 'Menus.ctmenu') { $menuFound = $true; break }
                }
            } finally { $resources.Dispose(); $resourceStream.Dispose() }
        }
        if (!$menuFound) {
            throw 'Cinnabar.dll does not contain its compiled Menus.ctmenu resource.'
        }
    } finally { $stream.Dispose(); $bytes.Dispose() }
    Write-Output 'Cinnabar package registration and command resource verified.'
} finally { $archive.Dispose() }
