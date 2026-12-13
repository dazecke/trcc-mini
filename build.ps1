param([string]$OutputPath, [string]$NativeCompiler)

$ErrorActionPreference = 'Stop'
$output = if ($OutputPath) { [IO.Path]::GetFullPath($OutputPath) } else { Join-Path $PSScriptRoot 'TRCC-Mini.exe' }
$buildHome = Join-Path $PSScriptRoot '.build'
$refs = Join-Path $buildHome 'net48-1.0.3/build/.NETFramework/v4.8'
$codec = Join-Path $PSScriptRoot 'TRCC-Mini.Native/TRCC-Mini.TurboJPEG.dll'
if ((Get-FileHash -LiteralPath $codec).Hash -ne '57F2CBC0F2B0121417D3A4EB8EF284B6FE49E7CDB1F196E23664C6B30668F70D') {
    throw 'The packaged TurboJPEG DLL does not match the verified x64 binary.'
}
if (!$NativeCompiler) {
    $NativeCompiler = Join-Path $buildHome 'llvm-mingw/llvm-mingw-20261117-ucrt-x86_64/bin/clang++.exe'
}
$NativeCompiler = (Get-Command $NativeCompiler -CommandType Application -ErrorAction SilentlyContinue).Source
if (!$NativeCompiler -or !(Test-Path -LiteralPath (Join-Path $refs 'mscorlib.dll') -PathType Leaf)) {
    throw 'Build dependencies missing. Run setup-build.ps1 first.'
}
if ((& $NativeCompiler --version | Select-Object -First 1) -notmatch 'clang version 23\.1\.6\b') {
    throw 'LLVM-MinGW 20261117 with Clang 23.1.6 is required.'
}

Push-Location -LiteralPath $PSScriptRoot
$sensorBuild = Join-Path $buildHome ([Guid]::NewGuid().ToString('N') + '.sensor-build.exe')
try {
    $sdk = & dotnet.exe --version
    if ($LASTEXITCODE -ne 0 -or $sdk -ne '10.0.116') { throw '.NET SDK 10.0.116 x64 is required.' }
    $sdkRecord = & dotnet.exe --list-sdks | Where-Object { $_ -match '^10\.0\.116 \[(.+)\]$' } | Select-Object -First 1
    if (!$sdkRecord -or $sdkRecord -notmatch '^10\.0\.116 \[(.+)\]$') { throw 'Could not locate the .NET SDK.' }
    $compiler = Join-Path $Matches[1] '10.0.116/Roslyn/bincore/csc.dll'
    [void](New-Item -ItemType Directory -Force -Path (Split-Path -Parent $output))
    & $NativeCompiler --target=x86_64-w64-mingw32 -std=c++17 -O2 -Wall -Wextra -Werror -fno-exceptions -fno-rtti -static -municode -mwindows -mguard=cf '-Wl,--no-insert-timestamp' SensorService.cpp -o $sensorBuild -ladvapi32 -lcfgmgr32 -lole32 -loleaut32 -lwbemuuid
    if ($LASTEXITCODE -ne 0) { throw "Native build failed ($LASTEXITCODE)." }

    $references = @('mscorlib', 'System', 'System.Core', 'System.Drawing', 'System.Windows.Forms') |
        ForEach-Object { '/reference:' + (Join-Path $refs "$_.dll") }
    $starterAssets = @('Minimal.jpg','Balanced.jpg','Poster.jpg','Minimal.png','Balanced.png','Poster.png') |
        ForEach-Object { "/resource:Resources/Profiles/$_,TRCCMini.Profiles.$_" }
    $sources = 'Program.cs Language.cs TextResources.cs SettingsWindow.cs SensorServiceSettings.cs GigabyteSensors.cs UserPreferences.cs ProfilePanel.cs ProfileStore.cs StarterProfiles.cs LcdPreview.cs OverlayLayout.cs SensorCatalog.cs ThemeDesign.cs ThemeScene.cs OverlayEditor.cs OverlayGuides.cs ElementList.cs Display.cs SessionGate.cs ImageSelection.cs GifImport.cs VideoImport.cs ImportFrameQueue.cs ImportRaster.cs Playback.cs ClockOverlay.cs OverlayGeneration.cs HardwareStatus.cs WindowsSensors.cs NvidiaTelemetry.cs GpuPerformance.cs TrayAppearance.cs TurboJpeg.cs DirtyJpeg.cs OverlayLayers.cs SegmentedJpeg.cs FrameTimer.cs TileCodec.cs CanonicalJpeg.cs RegionalJpeg.cs'.Split(' ')
    & dotnet.exe $compiler /nologo /noconfig /nostdlib+ /target:winexe /platform:x64 /langversion:5 /optimize+ /unsafe /codepage:65001 /deterministic+ "/pathmap:$PSScriptRoot=/src/TRCC-Mini" "/out:$output" /win32manifest:app.manifest /win32icon:Resources/TRCC-Mini.ico /resource:Default.jpg,TRCCMini.Default.jpg /resource:Resources/TRCC-Mini.ico,TRCCMini.Icons.TRCC-Mini.ico /resource:Resources/Tray-Light.ico,TRCCMini.Icons.Tray-Light.ico /resource:Resources/Tray-Dark.ico,TRCCMini.Icons.Tray-Dark.ico @starterAssets "/resource:$sensorBuild,TRCCMini.SensorService" @references @sources
    if ($LASTEXITCODE -ne 0) { throw "Managed build failed ($LASTEXITCODE)." }
} finally {
    if (Test-Path -LiteralPath $sensorBuild) { Remove-Item -LiteralPath $sensorBuild }
    Pop-Location
}
$config = Join-Path $PSScriptRoot 'TRCC-Mini.exe.config'
if ($config -ne "$output.config") {
    Copy-Item -LiteralPath $config -Destination "$output.config" -Force
}
Get-Item -LiteralPath $output
