# Regenerate the synthetic low-resolution receipt photograph on Windows. No race data is used.
# The receipt is drawn at four times its final size and reduced, so that each printed row is only
# about 11 pixels high, with faint separators and background text beside the top rows, as in a
# photograph of a long thermal receipt. Times are pseudo-random but fixed (seed 2027) and increasing.
Add-Type -AssemblyName System.Drawing
$scale = 4
$rows = 64
$large = New-Object System.Drawing.Bitmap((640 * $scale), (1060 * $scale))
$graphics = [System.Drawing.Graphics]::FromImage($large)
$font = New-Object System.Drawing.Font('Consolas', (11 * $scale), [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
$ink = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(70, 70, 70))
$faint = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(185, 185, 185))
$label = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(40, 40, 40))
$paper = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(242, 242, 238))
$random = New-Object System.Random(2027)
$expected = New-Object System.Collections.Generic.List[string]
try {
    $graphics.Clear([System.Drawing.Color]::FromArgb(205, 208, 210))
    $graphics.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
    $graphics.FillRectangle($paper, 230 * $scale, 30 * $scale, 210 * $scale, 1000 * $scale)
    # Background text level with the first receipt rows (for example a device label beside the roll).
    for ($i = 0; $i -lt 6; $i++) { $graphics.DrawString('Wi-Fi HDMI Speed', $font, $label, 105 * $scale, (52 + $i * 14) * $scale) }
    $cell = $graphics.MeasureString('0', $font, [System.Drawing.PointF]::Empty, [System.Drawing.StringFormat]::GenericTypographic).Width
    $ticks = [long](13 * 3600 + 17 * 60) * 10000
    for ($i = 0; $i -lt $rows; $i++) {
        $ticks += 300000 + $random.Next(0, 500000)
        $hours = [math]::Floor($ticks / 36000000); $minutes = [math]::Floor(($ticks / 600000) % 60)
        $seconds = [math]::Floor(($ticks / 10000) % 60); $fraction = $ticks % 10000
        $parts = @(('{0,3} C{1}' -f (120 + $i), ($i % 2)), '   ', ('{0:00}' -f $hours), ':', ('{0:00}' -f $minutes), ':', ('{0:00}' -f $seconds), '.', ('{0:0000}' -f $fraction))
        $expected.Add(('{0:00}:{1:00}:{2:00}.{3:0000}' -f $hours, $minutes, $seconds, $fraction))
        $x = 245 * $scale; $y = (50 + $i * 14) * $scale
        foreach ($part in $parts) {
            $brush = if ($part -eq ':' -or $part -eq '.') { $faint } else { $ink }
            $graphics.DrawString($part, $font, $brush, $x, $y)
            # Fixed pitch: every character, including spaces and separators, advances one cell.
            $x += $part.Length * $cell
        }
    }
    $small = New-Object System.Drawing.Bitmap(640, 1060)
    $reduce = [System.Drawing.Graphics]::FromImage($small)
    try {
        $reduce.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBilinear
        $reduce.DrawImage($large, 0, 0, 640, 1060)
        $small.Save((Join-Path $PSScriptRoot 'timing-receipt-blurred.png'), [System.Drawing.Imaging.ImageFormat]::Png)
    } finally { $reduce.Dispose(); $small.Dispose() }
    Set-Content -Path (Join-Path $PSScriptRoot 'timing-receipt-blurred.txt') -Value $expected -Encoding ascii
} finally {
    $ink.Dispose(); $faint.Dispose(); $label.Dispose(); $paper.Dispose()
    $font.Dispose(); $graphics.Dispose(); $large.Dispose()
}
