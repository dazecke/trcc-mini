#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
$machine = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', 'Registry64')
try {
    $run = $machine.OpenSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\Run', $true)
    if ($null -ne $run) {
        try { $run.DeleteValue('TRCC Mini', $false) }
        finally { $run.Dispose() }
    }
} finally { $machine.Dispose() }

$destination = Join-Path $env:ProgramW6432 'TRCC-Mini.exe'
$nativeDestination = Join-Path $env:ProgramW6432 'TRCC-Mini.Native'
try {
    [IO.File]::Delete($destination)
    [IO.File]::Delete("$destination.config")
    if (Test-Path -LiteralPath $nativeDestination) {
        $directory = Get-Item -LiteralPath $nativeDestination
        if (-not $directory.PSIsContainer -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Der native Installationsordner muss ein gewöhnlicher Ordner unter Program Files sein.'
        }
        foreach ($file in 'TRCC-Mini.TurboJPEG.dll', 'LICENSE.md', 'README.ijg', 'NOTICE.txt') {
            [IO.File]::Delete((Join-Path $nativeDestination $file))
        }
        if (-not (Get-ChildItem -LiteralPath $nativeDestination -Force)) {
            [IO.Directory]::Delete($nativeDestination, $false)
        }
    }
}
catch [IO.IOException] {
    throw "Autostart entfernt. Bitte TRCC Mini in allen Sitzungen beenden und dieses Skript erneut ausführen. $($_.Exception.Message)"
}
Write-Output 'Autostart, installierte EXE und native Bibliothek entfernt. Die persönlichen Bilddateien bleiben erhalten.'
