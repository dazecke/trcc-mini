param([switch]$ReferenceOnly)

$ErrorActionPreference = 'Stop'
$buildHome = Join-Path $PSScriptRoot '.build'
[void](New-Item -ItemType Directory -Force -Path $buildHome)
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Install-BuildArchive($Name, $Uri, $Sha256, $Destination, $Marker) {
    if (Test-Path -LiteralPath (Join-Path $Destination $Marker) -PathType Leaf) { return }
    if (Test-Path -LiteralPath $Destination) {
        throw "An incomplete dependency exists at $Destination. Remove it before retrying."
    }
    $archive = Join-Path $buildHome $Name
    if (!(Test-Path -LiteralPath $archive)) {
        $download = "$archive.download"
        try {
            Invoke-WebRequest -UseBasicParsing -Uri $Uri -OutFile $download
            Move-Item -LiteralPath $download -Destination $archive
        } finally {
            if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download }
        }
    }
    if ((Get-FileHash -LiteralPath $archive).Hash -ne $Sha256) {
        throw "SHA-256 mismatch: $archive. Remove the archive and retry."
    }
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $Destination)
    if (!(Test-Path -LiteralPath (Join-Path $Destination $Marker) -PathType Leaf)) {
        throw "Expected file missing after extraction: $Marker"
    }
}

$refs = Join-Path $buildHome 'net48-1.0.3'
$refsUri = 'https://api.nuget.org/v3-flatcontainer/microsoft.netframework.referenceassemblies.net48/1.0.3/microsoft.netframework.referenceassemblies.net48.1.0.3.nupkg'
Install-BuildArchive 'net48-1.0.3.nupkg' $refsUri `
    '8A7E348538E7EB91351696911689F49E3D4F63F8BAB517432BBE159B8B1104A2' $refs 'build/.NETFramework/v4.8/mscorlib.dll'

if (!$ReferenceOnly) {
    $nativeUri = 'https://github.com/mstorsjo/llvm-mingw/releases/download/20261117/llvm-mingw-20261117-ucrt-x86_64.zip'
    $native = Join-Path $buildHome 'llvm-mingw'
    Install-BuildArchive 'llvm-mingw-20261117-ucrt-x86_64.zip' $nativeUri `
        '4D002E330A0F703625AA5CCBC37E96F8F824413E163BFC7336774AABD2C3A412' $native `
        'llvm-mingw-20261117-ucrt-x86_64/bin/clang++.exe'
}
