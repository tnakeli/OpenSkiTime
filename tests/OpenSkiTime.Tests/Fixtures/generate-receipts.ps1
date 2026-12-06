# Regenerates the synthetic receipt OCR fixtures on Windows. No race data is used.
# Like generate-blurred-receipt.ps1, each receipt is drawn at four times its final size and reduced, so that the
# rows look like a phone photograph of an ALGE thermal printout: fixed character cells, separators that take a
# full cell, and about 1.5 character heights from row to row.
Add-Type -AssemblyName System.Drawing

function New-Receipt {
    param(
        [string]$Name, [int]$Width, [int]$Height, [string[]]$Rows, [double]$FontSize, [double]$Pitch,
        [double]$Left, [double]$Top, [int]$Background = 242, [double]$Rotate = 0,
        [scriptblock]$Before = $null, [scriptblock]$After = $null
    )
    $scale = 4
    $large = New-Object System.Drawing.Bitmap(($Width * $scale), ($Height * $scale))
    $graphics = [System.Drawing.Graphics]::FromImage($large)
    $font = New-Object System.Drawing.Font('Consolas', ($FontSize * $scale), [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
    $ink = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(70, 70, 70))
    # The printer's separators are small, faint dots.
    $faint = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(205, 205, 205))
    try {
        $graphics.Clear([System.Drawing.Color]::FromArgb($Background, $Background, $Background))
        $graphics.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
        $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        # Background and paper are drawn in final-size coordinates.
        $graphics.ScaleTransform($scale, $scale)
        if ($Before) { & $Before $graphics }
        $graphics.ResetTransform()
        if ($Rotate -ne 0) {
            $graphics.TranslateTransform($Width * $scale / 2, $Height * $scale / 2); $graphics.RotateTransform($Rotate)
            $graphics.TranslateTransform(-$Width * $scale / 2, -$Height * $scale / 2)
        }
        $cell = $graphics.MeasureString('0', $font, [System.Drawing.PointF]::Empty, [System.Drawing.StringFormat]::GenericTypographic).Width
        for ($r = 0; $r -lt $Rows.Length; $r++) {
            # Fixed pitch: every character, including spaces and separators, advances one cell.
            $chars = $Rows[$r].ToCharArray()
            for ($c = 0; $c -lt $chars.Length; $c++) {
                if ($chars[$c] -eq ' ') { continue }
                $brush = if ($chars[$c] -eq ':' -or $chars[$c] -eq '.') { $faint } else { $ink }
                $graphics.DrawString([string]$chars[$c], $font, $brush, [float]($Left * $scale + $c * $cell), [float](($Top + $r * $Pitch) * $scale))
            }
        }
        $graphics.ResetTransform()
        $graphics.ScaleTransform($scale, $scale)
        if ($After) { & $After $graphics ($cell / $scale) }
        $small = New-Object System.Drawing.Bitmap($Width, $Height)
        $reduce = [System.Drawing.Graphics]::FromImage($small)
        try {
            $reduce.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBilinear
            $reduce.DrawImage($large, 0, 0, $Width, $Height)
            $small.Save((Join-Path $PSScriptRoot $Name), [System.Drawing.Imaging.ImageFormat]::Png)
        } finally { $reduce.Dispose(); $small.Dispose() }
    } finally { $ink.Dispose(); $faint.Dispose(); $font.Dispose(); $graphics.Dispose(); $large.Dispose() }
}

# Thermal paper, slightly darker towards the bottom.
function Get-Paper([int]$X, [int]$Width, [int]$Height) {
    return {
        param($graphics)
        for ($y = 0; $y -lt $Height; $y++) {
            $shade = 246 - [int](40 * $y / $Height)
            $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb($shade, $shade, $shade - 4))
            try { $graphics.DrawLine($pen, $X, $y, $X + $Width, $y) } finally { $pen.Dispose() }
        }
    }.GetNewClosure()
}

# Sixteen start/finish records with 1/100 s (TIMY3 layout).
$records = 0..15 | ForEach-Object { '{0,3} C{1}M {2:00}:{3:00}:{4:00}.{5:00}' -f ($_ + 1), ($_ % 2), 12, (10 + $_), (23 + $_ * 2), (45 + $_) }

# Clean printout: header, then four start/finish records with 1/10 000 s.
New-Receipt -Name 'timing-receipt.png' -Width 640 -Height 360 -FontSize 18 -Pitch 21 -Left 60 -Top 30 -Rows @(
    'TIMY3 V 24C1', 'PROG: PC-TIMER', '',
    '  1 C0  12:00:00.1234', '  2 C1  12:01:00.1234', '  3 C0  12:02:00.5678', '  4 C1  12:03:00.5678')

# The receipt lies rotated by 4 degrees on a dark background, with printed text beside its rows.
$paper = Get-Paper 320 300 760
New-Receipt -Name 'timing-receipt-noisy.png' -Width 900 -Height 760 -FontSize 18 -Pitch 20 -Left 360 -Top 180 -Rotate 4 -Background 120 -Rows $records -Before {
    param($graphics)
    & $paper $graphics
    $font = New-Object System.Drawing.Font('Consolas', 18, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
    $brush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(30, 30, 30))
    try { for ($i = 0; $i -lt 16; $i++) { $graphics.DrawString('weave', $font, $brush, 150, 180 + $i * 20) } } finally { $font.Dispose(); $brush.Dispose() }
}.GetNewClosure()

# The photograph cuts the receipt through its fractions: every row reaches the right edge of the image.
New-Receipt -Name 'timing-receipt-clipped.png' -Width 232 -Height 480 -FontSize 18 -Pitch 20 -Left 60 -Top 50 -Rows $records -Before (Get-Paper 40 200 480)

# An ink blot covers the hour of the fourth row.
New-Receipt -Name 'timing-receipt-blot.png' -Width 420 -Height 480 -FontSize 18 -Pitch 20 -Left 60 -Top 50 -Rows $records -Before (Get-Paper 40 330 480) -After {
    param($graphics, $cell)
    $blot = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(60, 60, 60))
    try { $graphics.FillEllipse($blot, [float](60 + 8 * $cell - 1), [float](50 + 3 * 20 + 2), [float](2 * $cell + 2), 17) } finally { $blot.Dispose() }
}
