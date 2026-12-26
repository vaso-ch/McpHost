using namespace System.Drawing
using namespace System.Drawing.Drawing2D

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$assetDirectory = Join-Path $PSScriptRoot '../McpHost.Tray/Assets'
New-Item -ItemType Directory -Path $assetDirectory -Force | Out-Null
$entries = [System.Collections.Generic.List[object]]::new()

foreach ($size in @(16, 24, 32, 48, 256)) {
    $bitmap = [Bitmap]::new($size, $size, [Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [Graphics]::FromImage($bitmap)
    $graphics.SmoothingMode = [SmoothingMode]::AntiAlias
    $graphics.Clear([Color]::Transparent)
    $scale = [single]$size

    $background = [SolidBrush]::new([Color]::FromArgb(255, 24, 53, 85))
    $path = [GraphicsPath]::new()
    $inset = $scale * 0.04
    $edge = $scale - 2 * $inset
    $radius = $scale * 0.23
    $diameter = 2 * $radius
    $path.AddArc($inset, $inset, $diameter, $diameter, 180, 90)
    $path.AddArc($inset + $edge - $diameter, $inset, $diameter, $diameter, 270, 90)
    $path.AddArc($inset + $edge - $diameter, $inset + $edge - $diameter, $diameter, $diameter, 0, 90)
    $path.AddArc($inset, $inset + $edge - $diameter, $diameter, $diameter, 90, 90)
    $path.CloseFigure()
    $graphics.FillPath($background, $path)

    $stroke = [Pen]::new([Color]::White, [single]($scale * 0.105))
    $stroke.StartCap = [LineCap]::Round
    $stroke.EndCap = [LineCap]::Round
    $stroke.LineJoin = [LineJoin]::Round
    $points = [PointF[]]@(
        [PointF]::new($scale * 0.25, $scale * 0.72),
        [PointF]::new($scale * 0.25, $scale * 0.30),
        [PointF]::new($scale * 0.50, $scale * 0.55),
        [PointF]::new($scale * 0.75, $scale * 0.30),
        [PointF]::new($scale * 0.75, $scale * 0.72)
    )
    $graphics.DrawLines($stroke, $points)
    $accent = [SolidBrush]::new([Color]::FromArgb(255, 39, 215, 195))
    $graphics.FillEllipse($accent, [single]($scale * 0.445), [single]($scale * 0.69),
        [single]($scale * 0.11), [single]($scale * 0.11))

    $stream = [IO.MemoryStream]::new()
    $bitmap.Save($stream, [Imaging.ImageFormat]::Png)
    $entries.Add([pscustomobject]@{ Size = $size; Bytes = $stream.ToArray() })
    $stream.Dispose()
    $accent.Dispose()
    $stroke.Dispose()
    $path.Dispose()
    $background.Dispose()
    $graphics.Dispose()
    $bitmap.Dispose()
}

$iconPath = Join-Path $assetDirectory 'McpHost.ico'
$file = [IO.File]::Create($iconPath)
$writer = [IO.BinaryWriter]::new($file)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$entries.Count)
    $offset = 6 + 16 * $entries.Count
    foreach ($entry in $entries) {
        $writer.Write([byte]($entry.Size % 256))
        $writer.Write([byte]($entry.Size % 256))
        $writer.Write([byte]0)
        $writer.Write([byte]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$entry.Bytes.Length)
        $writer.Write([uint32]$offset)
        $offset += $entry.Bytes.Length
    }
    foreach ($entry in $entries) { $writer.Write([byte[]]$entry.Bytes) }
}
finally { $writer.Dispose() }

Write-Output $iconPath
