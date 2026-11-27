$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$target = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\AnytxtPlus.App\Assets'
[IO.Directory]::CreateDirectory($target) | Out-Null
$images = [Collections.Generic.List[byte[]]]::new()
foreach ($size in @(256, 128, 64, 48, 32, 24, 16))
{
    $bitmap = [Drawing.Bitmap]::new($size, $size)
    $g = [Drawing.Graphics]::FromImage($bitmap)
    $g.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.ScaleTransform($size / 256.0, $size / 256.0)
    $path = [Drawing.Drawing2D.GraphicsPath]::new()
    $path.AddArc(8, 8, 56, 56, 180, 90)
    $path.AddArc(192, 8, 56, 56, 270, 90)
    $path.AddArc(192, 192, 56, 56, 0, 90)
    $path.AddArc(8, 192, 56, 56, 90, 90)
    $path.CloseFigure()
    $gradient = [Drawing.Drawing2D.LinearGradientBrush]::new([Drawing.Point]::new(0, 0), [Drawing.Point]::new(256, 256), [Drawing.ColorTranslator]::FromHtml('#913FFF'), [Drawing.ColorTranslator]::FromHtml('#03D8CB'))
    $colors = [Drawing.Drawing2D.ColorBlend]::new(3)
    $colors.Colors = @([Drawing.ColorTranslator]::FromHtml('#913FFF'), [Drawing.ColorTranslator]::FromHtml('#367DFF'), [Drawing.ColorTranslator]::FromHtml('#03D8CB'))
    $colors.Positions = @(0.0, 0.5, 1.0)
    $gradient.InterpolationColors = $colors
    $g.FillPath($gradient, $path)
    $white = [Drawing.SolidBrush]::new([Drawing.Color]::White)
    $g.FillRectangle($white, 62, 48, 104, 146)
    $line = [Drawing.Pen]::new([Drawing.ColorTranslator]::FromHtml('#6F43CD'), 10)
    $g.DrawLine($line, 82, 78, 146, 78)
    if ($size -gt 24) { $g.DrawLine($line, 82, 104, 140, 104) }
    $fill = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#382B83'))
    $g.FillEllipse($fill, 108, 112, 82, 82)
    $ring = [Drawing.Pen]::new([Drawing.Color]::White, 15)
    $g.DrawEllipse($ring, 111, 115, 76, 76)
    $ring.StartCap = [Drawing.Drawing2D.LineCap]::Round
    $ring.EndCap = [Drawing.Drawing2D.LineCap]::Round
    $g.DrawLine($ring, 178, 182, 208, 212)
    $memory = [IO.MemoryStream]::new()
    $bitmap.Save($memory, [Drawing.Imaging.ImageFormat]::Png)
    $images.Add($memory.ToArray())
    $memory.Dispose()
    $ring.Dispose()
    $fill.Dispose()
    $line.Dispose()
    $white.Dispose()
    $gradient.Dispose()
    $path.Dispose()
    $g.Dispose()
    $bitmap.Dispose()
}
$stream = [IO.File]::Create((Join-Path $target 'AnytxtPlus.ico'))
$writer = [IO.BinaryWriter]::new($stream)
$writer.Write([uint16]0)
$writer.Write([uint16]1)
$writer.Write([uint16]$images.Count)
$offset = 6 + 16 * $images.Count
$index = 0
foreach ($size in @(256, 128, 64, 48, 32, 24, 16))
{
    $dimension = if ($size -eq 256) { 0 } else { $size }
    $writer.Write([byte]$dimension)
    $writer.Write([byte]$dimension)
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]32)
    $writer.Write([uint32]$images[$index].Length)
    $writer.Write([uint32]$offset)
    $offset += $images[$index].Length
    $index++
}
foreach ($bytes in $images)
{
    $writer.Write($bytes)
}
$writer.Dispose()
