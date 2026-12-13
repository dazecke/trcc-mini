#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'TRCC-Mini.exe'
$destination = Join-Path $env:ProgramW6432 'TRCC-Mini.exe'
$nativeSource = Join-Path $PSScriptRoot 'TRCC-Mini.Native'
$nativeDestination = Join-Path $env:ProgramW6432 'TRCC-Mini.Native'
$nativeFiles = @('TRCC-Mini.TurboJPEG.dll', 'LICENSE.md', 'README.ijg', 'NOTICE.txt')
$command = '"' + $destination + '" --background'
if ($command.Length -gt 260) { throw 'Der Windows-Autostartbefehl ist zu lang.' }
if (-not (Test-Path -LiteralPath $source -PathType Leaf) -or -not (Test-Path -LiteralPath "$source.config" -PathType Leaf)) {
    throw 'TRCC-Mini.exe oder die zugehörige Konfiguration fehlt. Bitte zuerst build.ps1 ausführen.'
}
foreach ($file in $nativeFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $nativeSource $file) -PathType Leaf)) {
        throw "Die native Komponente ist unvollständig. Fehlende Datei $file."
    }
}
$codec = Join-Path $nativeSource 'TRCC-Mini.TurboJPEG.dll'
if ((Get-FileHash -LiteralPath $codec).Hash -ne '57F2CBC0F2B0121417D3A4EB8EF284B6FE49E7CDB1F196E23664C6B30668F70D') {
    throw 'Die native DLL stimmt nicht mit dem geprüften x64-Build überein.'
}
if (Test-Path -LiteralPath $nativeDestination) {
    $directory = Get-Item -LiteralPath $nativeDestination
    if (-not $directory.PSIsContainer -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Der native Installationsordner muss ein gewöhnlicher Ordner unter Program Files sein.'
    }
} else {
    [IO.Directory]::CreateDirectory($nativeDestination) | Out-Null
}

# Stage a fresh file so that the installed EXE inherits the ACL of Program Files.
function Copy-ProtectedFile([string] $From, [string] $To) {
    if ((Test-Path -LiteralPath $To) -and
        ((Get-Item -LiteralPath $To).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Der Installationspfad darf keine Verknüpfung sein. $To"
    }
    $temporary = Join-Path ([IO.Path]::GetDirectoryName($To)) ('TRCC-Mini-' + [Guid]::NewGuid().ToString('N') + '.tmp')
    try {
        [IO.File]::Copy($From, $temporary)
        if (Test-Path -LiteralPath $To) {
            [IO.File]::Replace($temporary, $To, [NullString]::Value)
        } else {
            [IO.File]::Move($temporary, $To)
        }
    } finally {
        [IO.File]::Delete($temporary)
    }
}
foreach ($file in $nativeFiles) {
    Copy-ProtectedFile (Join-Path $nativeSource $file) (Join-Path $nativeDestination $file)
}
Copy-ProtectedFile "$source.config" "$destination.config"
Copy-ProtectedFile $source $destination

$machine = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', 'Registry64')
try {
    $run = $machine.OpenSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\Run', $true)
    try { $run.SetValue('TRCC Mini', $command, 'String') }
    finally { $run.Dispose() }
} finally { $machine.Dispose() }
Write-Output "Autostart für alle Benutzer eingerichtet. EXE: $destination"
