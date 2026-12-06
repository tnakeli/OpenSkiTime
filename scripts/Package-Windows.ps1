#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$')][string] $Version,
    [string] $OutputDirectory = 'artifacts/windows',
    [string] $Dotnet = 'dotnet',
    [string] $Iscc = 'ISCC.exe',
    [switch] $SkipInstaller,
    # Publish creates artifacts/windows/app; Assemble turns an existing (possibly signed) app directory into the ZIP,
    # installer and SHA256SUMS. All does both. Release signing runs Assemble on the signed app directory.
    [ValidateSet('All','Publish','Assemble')][string] $Stage = 'All',
    # ssign.exe path. The installer and its uninstaller are then signed while Inno Setup compiles them.
    [string] $SignTool
)
$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$output = [IO.Path]::GetFullPath((Join-Path $repository $OutputDirectory))
if (!$output.StartsWith($repository + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Package output must be within this repository.'
}
$app = Join-Path $output 'app'
if ($Stage -eq 'Assemble') {
    if (!(Test-Path -LiteralPath $app -PathType Container)) { throw 'Assemble needs an existing app directory in the package output.' }
    if (@(Get-ChildItem -LiteralPath $output | Where-Object FullName -ne $app).Count) { throw 'Package output must contain only the app directory before assembly.' }
} else {
    if (Test-Path -LiteralPath $output) { throw 'Package output already exists. Choose a new empty output directory to avoid stale release files.' }
    New-Item -ItemType Directory -Path $output | Out-Null
}
$assemblyVersion = ($Version -split '-')[0] + '.0'
# ALGE-TIMING's Timy USB driver setup and USB library, redistributed with ALGE-TIMING's permission. Downloaded from ALGE
# at packaging time (never stored in the repository) and accepted only with these exact contents: a changed download
# fails the package until the new files are reviewed and their hashes updated here and in docs/timing.md.
$algeComponents = @(
    @{ Url = 'https://alge-timing.com/alge/download/driver/TimyUSB_Driver_Setup_2.80.0.exe'; Sha256 = 'd8df7aebd27e2a7e5747d8a22f12bc566e5aef044748b8c3deefdee35b784adf' },
    @{ Url = 'https://alge-timing.com/alge/download/software/AlgeTimyUsb.zip'; Sha256 = 'cf71562a31a8564e825815e14c2ffce2d763ccf06b1584e5c8b01aacf552b2f2';
       Extract = 'Dependencies/net48/AlgeTimyUsb.dll'; ExtractSha256 = '763c7afbe071057623a90d2ae2042c2073774ec646806bf47d08cc1314a7d86f' }
)
function Add-AlgeComponents([string] $Destination) {
    $download = Join-Path ([IO.Path]::GetTempPath()) ('openskitime-alge-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $download, $Destination | Out-Null
    try {
        foreach ($component in $algeComponents) {
            $file = Join-Path $download ([Uri]$component.Url).Segments[-1]
            Invoke-WebRequest -Uri $component.Url -OutFile $file -UseBasicParsing -MaximumRedirection 0
            $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($hash -ne $component.Sha256) { throw "ALGE download $($component.Url) changed (SHA-256 $hash). Review it before updating the pinned hash." }
            if (!$component.Extract) { Copy-Item -LiteralPath $file -Destination $Destination; continue }
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $zip = [IO.Compression.ZipFile]::OpenRead($file)
            try {
                $entry = $zip.GetEntry($component.Extract) ?? $(throw "ALGE archive lacks $($component.Extract).")
                $target = Join-Path $Destination $entry.Name
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target)
            } finally { $zip.Dispose() }
            $hash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($hash -ne $component.ExtractSha256) { throw "ALGE library $($component.Extract) has SHA-256 $hash, not the reviewed one." }
        }
    } finally { Remove-Item -LiteralPath $download -Recurse -Force -ErrorAction SilentlyContinue }
}
function Publish-Project([string] $Project, [string] $Destination) {
    & $Dotnet publish (Join-Path $repository "src/$Project/$Project.csproj") -c Release -r win-x64 --self-contained true `
        -p:SkipLiveTimingArtifacts=true -p:PublishSingleFile=false -p:PublishTrimmed=false -p:DebugType=None -p:DebugSymbols=false `
        "-p:Version=$Version" "-p:AssemblyVersion=$assemblyVersion" "-p:FileVersion=$assemblyVersion" -o $Destination
    if ($LASTEXITCODE -ne 0) { throw "Publish failed: $Project" }
}
if ($Stage -ne 'Assemble') {
    Publish-Project 'OpenSkiTime.Desktop' $app
    Publish-Project 'OpenSkiTime.LiveTiming.ControlPanel' (Join-Path $app 'LiveTiming/ControlPanel')
    Publish-Project 'OpenSkiTime.LiveTiming.Worker' (Join-Path $app 'LiveTiming/Worker')
    Publish-Project 'OpenSkiTime.LiveTiming.RadioWorker' (Join-Path $app 'LiveTiming/RadioWorker')
    Publish-Project 'OpenSkiTime.LiveTiming.Server' (Join-Path $app 'LiveTiming/Server')
    Copy-Item -LiteralPath (Join-Path $repository 'LICENSE') -Destination (Join-Path $app 'LICENSE.txt')
    Copy-Item -LiteralPath (Join-Path $repository 'deploy/windows/NOTICE.txt') -Destination (Join-Path $app 'NOTICE.txt')
    Add-AlgeComponents (Join-Path $app 'alge')
}
foreach ($relative in @('OpenSkiTime.Desktop.exe','TimyUsbHost.exe','models/ch_PP-OCRv4_rec_infer.onnx','OpenCvSharpExtern.dll','onnxruntime.dll',
    'alge/TimyUSB_Driver_Setup_2.80.0.exe','alge/AlgeTimyUsb.dll',
    'LiveTiming/ControlPanel/OpenSkiTime.LiveTiming.ControlPanel.exe','LiveTiming/Worker/OpenSkiTime.LiveTiming.Worker.exe',
    'LiveTiming/RadioWorker/OpenSkiTime.LiveTiming.RadioWorker.exe','LiveTiming/Server/wwwroot/live-radio.js',
    'LiveTiming/Server/OpenSkiTime.LiveTiming.Server.exe','LiveTiming/Server/wwwroot/live.js')) {
    if (!(Test-Path -LiteralPath (Join-Path $app $relative))) { throw "Missing package component: $relative" }
}
foreach ($directory in @($app,(Join-Path $app 'LiveTiming/ControlPanel'),(Join-Path $app 'LiveTiming/Worker'),(Join-Path $app 'LiveTiming/RadioWorker'),(Join-Path $app 'LiveTiming/Server'))) {
    if (!(Test-Path -LiteralPath (Join-Path $directory 'coreclr.dll'))) { throw "Missing self-contained runtime in $directory" }
}
if ($Stage -ne 'Assemble' -and !(Test-Path -LiteralPath (Join-Path $app 'LiveTiming/ControlPanel/LiveTiming/Worker'))) {
    # The control panel resolves its children relative to its own installation directory.
    New-Item -ItemType Directory -Path (Join-Path $app 'LiveTiming/ControlPanel/LiveTiming') -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $app 'LiveTiming/Worker') -Destination (Join-Path $app 'LiveTiming/ControlPanel/LiveTiming/Worker') -Recurse
    Copy-Item -LiteralPath (Join-Path $app 'LiveTiming/Server') -Destination (Join-Path $app 'LiveTiming/ControlPanel/LiveTiming/Server') -Recurse
    Copy-Item -LiteralPath (Join-Path $app 'LiveTiming/RadioWorker') -Destination (Join-Path $app 'LiveTiming/ControlPanel/LiveTiming/RadioWorker') -Recurse
}
if ($Stage -eq 'Publish') {
    Write-Host "Unsigned Windows application published in $app"
    return
}
$portable = Join-Path $output "OpenSkiTime-$Version-win-x64.zip"
Compress-Archive -Path (Join-Path $app '*') -DestinationPath $portable
if (!$SkipInstaller) {
    $definitions = @("/DAppVersion=$Version", "/DAppNumericVersion=$assemblyVersion", "/DSourceDir=$app", "/DOutputDir=$output")
    if ($SignTool) {
        $tool = [IO.Path]::GetFullPath($SignTool)
        if (!(Test-Path -LiteralPath $tool -PathType Leaf)) { throw 'Sign tool not found.' }
        # Inno Setup replaces $q with a quote and $f with the quoted file name. ssign signs in place and
        # reuses the cloud session that signing the application files opened, so no new code is needed.
        $definitions += @('/DSignInstaller', ('/Sssign=$q' + $tool + '$q -n OpenSkiTime -u https://openskiti.me $f'))
    }
    & $Iscc @definitions (Join-Path $repository 'deploy/windows/installer.iss')
    if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
}
$hashes = Get-ChildItem -LiteralPath $output -File | Where-Object Extension -in '.exe','.zip' | Sort-Object Name | ForEach-Object {
    $hash = Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256
    $hash.Hash.ToLowerInvariant() + '  ' + $_.Name + "`n"
}
# Standard sha256sum format: LF terminators and no BOM, so `sha256sum -c` works and the release job can append lines.
[IO.File]::WriteAllText((Join-Path $output 'SHA256SUMS.txt'), (-join $hashes), [Text.UTF8Encoding]::new($false))
Write-Host "$(if ($SignTool) { 'Signed' } else { 'Unsigned' }) Windows package created in $output"
