# ALGE-TIMING's Timy USB driver setup and USB library, redistributed with ALGE-TIMING's permission. Dot-sourced by
# Package-Windows.ps1 (the Windows package) and Get-AlgeComponents.ps1 (development builds). Downloaded from ALGE when
# needed (never stored in the repository) and accepted only with these exact contents: a changed download fails until the
# new files are reviewed and their hashes updated here and in docs/timing.md.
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
