<#
.SYNOPSIS
    Draws the app icon again.

.DESCRIPTION
        tools\make-icon.ps1 [-Sheet <png>]

    The icon is the Mac app's (scripts/make-icon.swift there): a dark blue
    square with round corners, and on it a "U" drawn like two branches that
    join, blue to purple, with a commit dot at each tip. The Mac draws it
    with Core Graphics. This script draws the same shapes with WPF, at
    every size Windows asks an icon for.

    It writes, into app\Utopia\Icon:
      Utopia.ico   the icon Windows shows: the program file, the windows,
                   the taskbar. Ten sizes, 16 to 256 pixels
      Utopia.png   a picture of it, for the installed-apps list and the README

    Both are kept in the repository, so building the app does not need this
    script. The Mac leaves a margin round its square, for the shadow macOS
    icons have. Windows icons have none, so the square fills the picture
    here. Below 40 pixels the letter is drawn thicker and without its dots:
    at their true size they are a smudge.

    -Sheet also writes every size side by side, on white and on black, to
    the file named: something to look at.
#>
[CmdletBinding()]
param(
    [string]$Sheet
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2

Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase, System.Xaml

$Root = Split-Path -Parent $PSScriptRoot
$Icon = Join-Path $Root 'app\Utopia\Icon'
$Sizes = 16, 20, 24, 32, 40, 48, 64, 96, 128, 256
$Canvas = 1024.0

function New-Colour([double]$red, [double]$green, [double]$blue, [double]$alpha = 1.0) {
    return [System.Windows.Media.Color]::FromArgb(
        [byte][Math]::Round($alpha * 255), [byte][Math]::Round($red * 255),
        [byte][Math]::Round($green * 255), [byte][Math]::Round($blue * 255))
}

function New-Point([double]$x, [double]$y) { return New-Object System.Windows.Point $x, $y }

# The icon at one size, as a bitmap with straight (not premultiplied) alpha.
# The numbers are the Mac script's, with y counted from the top.
function New-IconBitmap([int]$size) {
    $visual = New-Object System.Windows.Media.DrawingVisual
    $context = $visual.RenderOpen()

    # The Mac's square is 824 wide in a picture of 1024. Here it fills it.
    $grow = $Canvas / 824.0
    $context.PushTransform((New-Object System.Windows.Media.ScaleTransform ($size / $Canvas), ($size / $Canvas)))
    $context.PushTransform((New-Object System.Windows.Media.ScaleTransform $grow, $grow, 512, 512))

    $plate = New-Object System.Windows.Rect 100, 100, 824, 824
    $background = New-Object System.Windows.Media.LinearGradientBrush
    $background.MappingMode = [System.Windows.Media.BrushMappingMode]::Absolute
    $background.StartPoint = New-Point 512 100
    $background.EndPoint = New-Point 512 924
    $background.GradientStops.Add((New-Object System.Windows.Media.GradientStop (New-Colour 0.12 0.16 0.29), 0.0))
    $background.GradientStops.Add((New-Object System.Windows.Media.GradientStop (New-Colour 0.04 0.05 0.10), 1.0))
    $context.DrawRoundedRectangle($background, $null, $plate, 186, 186)

    # The "U": down the left, round the bottom, up the right.
    $figure = New-Object System.Windows.Media.PathFigure
    $figure.StartPoint = New-Point 338 324
    $figure.IsClosed = $false
    $figure.IsFilled = $false
    $figure.Segments.Add((New-Object System.Windows.Media.LineSegment (New-Point 338 524), $true))
    $figure.Segments.Add((New-Object System.Windows.Media.ArcSegment (New-Point 686 524), (New-Object System.Windows.Size 174, 174), 0.0, $false,
        ([System.Windows.Media.SweepDirection]::Counterclockwise), $true))
    $figure.Segments.Add((New-Object System.Windows.Media.LineSegment (New-Point 686 324), $true))
    $letter = New-Object System.Windows.Media.PathGeometry
    $letter.Figures.Add($figure)

    $stroke = New-Object System.Windows.Media.LinearGradientBrush
    $stroke.MappingMode = [System.Windows.Media.BrushMappingMode]::Absolute
    $stroke.StartPoint = New-Point 290 512
    $stroke.EndPoint = New-Point 734 512
    $stroke.GradientStops.Add((New-Object System.Windows.Media.GradientStop (New-Colour 0.23 0.63 1.0), 0.0))
    $stroke.GradientStops.Add((New-Object System.Windows.Media.GradientStop (New-Colour 0.78 0.47 0.87), 1.0))
    $width = if ($size -le 20) { 124.0 } elseif ($size -le 32) { 108.0 } else { 92.0 }
    $pen = New-Object System.Windows.Media.Pen $stroke, $width
    $pen.StartLineCap = [System.Windows.Media.PenLineCap]::Round
    $pen.EndLineCap = [System.Windows.Media.PenLineCap]::Round
    $pen.LineJoin = [System.Windows.Media.PenLineJoin]::Round
    $context.DrawGeometry($null, $pen, $letter)

    # The commit dots at the two branch tips.
    if ($size -ge 40) {
        $dark = New-Object System.Windows.Media.SolidColorBrush (New-Colour 0.05 0.07 0.13)
        $light = New-Object System.Windows.Media.SolidColorBrush (New-Colour 1.0 1.0 1.0 0.95)
        foreach ($x in 338.0, 686.0) {
            $context.DrawEllipse($dark, $null, (New-Point $x 324), 27, 27)
            $context.DrawEllipse($light, $null, (New-Point $x 324), 15, 15)
        }
    }
    $context.Pop()
    $context.Pop()
    $context.Close()

    $target = New-Object System.Windows.Media.Imaging.RenderTargetBitmap $size, $size, 96, 96, ([System.Windows.Media.PixelFormats]::Pbgra32)
    $target.Render($visual)
    $straight = New-Object System.Windows.Media.Imaging.FormatConvertedBitmap $target, ([System.Windows.Media.PixelFormats]::Bgra32), $null, 0
    $straight.Freeze()
    return $straight
}

function Get-Pixels($bitmap) {
    $stride = $bitmap.PixelWidth * 4
    $pixels = New-Object byte[] ($stride * $bitmap.PixelHeight)
    $bitmap.CopyPixels($pixels, $stride, 0)
    return , $pixels
}

function Get-PngBytes($bitmap) {
    $encoder = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $encoder.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = New-Object System.IO.MemoryStream
    $encoder.Save($stream)
    return , $stream.ToArray()
}

# One picture of an .ico file below 256 pixels: a bitmap header, the pixels
# from the bottom row up, and a mask of one bit a pixel that says which are
# see-through, for whatever still reads it.
function Get-IconBitmapBytes($bitmap) {
    $size = $bitmap.PixelWidth
    $pixels = Get-Pixels $bitmap
    $maskStride = [int]([Math]::Ceiling($size / 32.0) * 4)
    $stream = New-Object System.IO.MemoryStream
    $writer = New-Object System.IO.BinaryWriter $stream
    $writer.Write([int]40)
    $writer.Write([int]$size)
    $writer.Write([int]($size * 2))
    $writer.Write([int16]1)
    $writer.Write([int16]32)
    $writer.Write([int]0)
    $writer.Write([int]($size * $size * 4 + $maskStride * $size))
    $writer.Write([int]0); $writer.Write([int]0); $writer.Write([int]0); $writer.Write([int]0)
    for ($row = $size - 1; $row -ge 0; $row--) { $writer.Write($pixels, $row * $size * 4, $size * 4) }
    for ($row = $size - 1; $row -ge 0; $row--) {
        $line = New-Object byte[] $maskStride
        for ($column = 0; $column -lt $size; $column++) {
            if ($pixels[($row * $size + $column) * 4 + 3] -eq 0) { $line[[int][Math]::Floor($column / 8)] = $line[[int][Math]::Floor($column / 8)] -bor (0x80 -shr ($column % 8)) }
        }
        $writer.Write($line)
    }
    $writer.Flush()
    return , $stream.ToArray()
}

New-Item -ItemType Directory -Force $Icon | Out-Null
$bitmaps = @{}
foreach ($size in $Sizes) { $bitmaps[$size] = New-IconBitmap $size }

# The .ico: a directory of the pictures, then the pictures. The largest is
# kept as a PNG, as Windows expects of it; the rest as plain bitmaps.
$images = @()
foreach ($size in $Sizes) {
    if ($size -ge 256) { $images += , (Get-PngBytes $bitmaps[$size]) }
    else { $images += , (Get-IconBitmapBytes $bitmaps[$size]) }
}
$ico = New-Object System.IO.MemoryStream
$writer = New-Object System.IO.BinaryWriter $ico
$writer.Write([int16]0); $writer.Write([int16]1); $writer.Write([int16]$Sizes.Count)
$offset = 6 + 16 * $Sizes.Count
for ($index = 0; $index -lt $Sizes.Count; $index++) {
    $size = $Sizes[$index]
    # 256 is written as 0: the field is one byte.
    $writer.Write([byte]($size % 256)); $writer.Write([byte]($size % 256))
    $writer.Write([byte]0); $writer.Write([byte]0)
    $writer.Write([int16]1); $writer.Write([int16]32)
    $writer.Write([int]$images[$index].Length)
    $writer.Write([int]$offset)
    $offset += $images[$index].Length
}
foreach ($image in $images) { $writer.Write($image) }
$writer.Flush()
[System.IO.File]::WriteAllBytes((Join-Path $Icon 'Utopia.ico'), $ico.ToArray())
[System.IO.File]::WriteAllBytes((Join-Path $Icon 'Utopia.png'), (Get-PngBytes $bitmaps[256]))
Write-Host "ok: $(Join-Path $Icon 'Utopia.ico') ($($Sizes -join ', ') pixels; $($ico.Length) bytes)"
Write-Host "ok: $(Join-Path $Icon 'Utopia.png')"

if ($Sheet) {
    # Every size in a row, on white and on black.
    $gap = 16
    $width = $gap
    foreach ($size in $Sizes) { $width += $size + $gap }
    $height = 256 + 2 * $gap
    $visual = New-Object System.Windows.Media.DrawingVisual
    $context = $visual.RenderOpen()
    $context.DrawRectangle([System.Windows.Media.Brushes]::White, $null, (New-Object System.Windows.Rect 0, 0, $width, $height))
    $context.DrawRectangle([System.Windows.Media.Brushes]::Black, $null, (New-Object System.Windows.Rect 0, $height, $width, $height))
    foreach ($band in 0, 1) {
        $x = $gap
        foreach ($size in $Sizes) {
            $context.DrawImage($bitmaps[$size], (New-Object System.Windows.Rect $x, ($band * $height + $gap + 256 - $size), $size, $size))
            $x += $size + $gap
        }
    }
    $context.Close()
    $picture = New-Object System.Windows.Media.Imaging.RenderTargetBitmap $width, ($height * 2), 96, 96, ([System.Windows.Media.PixelFormats]::Pbgra32)
    $picture.Render($visual)
    $Sheet = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine((Get-Location).Path, $Sheet))
    [System.IO.File]::WriteAllBytes($Sheet, (Get-PngBytes $picture))
    Write-Host "ok: $Sheet"
}
