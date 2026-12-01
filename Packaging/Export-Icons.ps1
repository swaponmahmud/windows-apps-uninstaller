param(
    [Parameter(Mandatory)][string]$Source,
    [Parameter(Mandatory)][string]$WindowsIcon,
    [Parameter(Mandatory)][string]$StoreLogo
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function Resize-Art([System.Drawing.Image]$Art, [int]$Size) {
    $bitmap = [Drawing.Bitmap]::new($Size, $Size, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.CompositingMode = [Drawing.Drawing2D.CompositingMode]::SourceCopy
        $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $graphics.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $graphics.DrawImage($Art, 0, 0, $Size, $Size)
    } finally {
        $graphics.Dispose()
    }
    return $bitmap
}

function Write-IconBitmap([Drawing.Bitmap]$Bitmap, [IO.BinaryWriter]$Writer) {
    $size = $Bitmap.Width
    $maskStride = 4 * [int][Math]::Ceiling($size / 32.0)
    $mask = [byte[]]::new($size * $maskStride)
    $Writer.Write([int]40)
    $Writer.Write([int]$size)
    $Writer.Write([int]($size * 2))
    $Writer.Write([uint16]1)
    $Writer.Write([uint16]32)
    $Writer.Write([byte[]]::new(24))
    for ($row = 0; $row -lt $size; $row++) {
        for ($x = 0; $x -lt $size; $x++) {
            $pixel = $Bitmap.GetPixel($x, $size - 1 - $row)
            $Writer.Write([int]$pixel.ToArgb())
            if ($pixel.A -eq 0) {
                $index = $row * $maskStride + ($x -shr 3)
                $mask[$index] = $mask[$index] -bor (128 -shr ($x -band 7))
            }
        }
    }
    $Writer.Write($mask)
}

$art = [Drawing.Image]::FromFile((Resolve-Path -LiteralPath $Source).Path)
try {
    if ($art.Width -ne $art.Height) { throw 'The icon artwork must be square.' }
    $sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)
    $frames = foreach ($size in $sizes) {
        $bitmap = Resize-Art $art $size
        $buffer = [IO.MemoryStream]::new()
        $writer = [IO.BinaryWriter]::new($buffer)
        try {
            if ($size -eq 256) { $bitmap.Save($buffer, [Drawing.Imaging.ImageFormat]::Png) }
            else { Write-IconBitmap $bitmap $writer }
            ,($buffer.ToArray())
        } finally {
            $writer.Dispose()
            $bitmap.Dispose()
        }
    }

    $file = [IO.File]::Create($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($WindowsIcon))
    $writer = [IO.BinaryWriter]::new($file)
    try {
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]$sizes.Length)
        $offset = 6 + 16 * $sizes.Length
        for ($i = 0; $i -lt $sizes.Length; $i++) {
            $dimension = [byte]($sizes[$i] % 256)
            $writer.Write([byte[]]@($dimension, $dimension, 0, 0))
            $writer.Write([uint16]1)
            $writer.Write([uint16]32)
            $writer.Write([int]$frames[$i].Length)
            $writer.Write([int]$offset)
            $offset += $frames[$i].Length
        }
        foreach ($frame in $frames) { $writer.Write([byte[]]$frame) }
    } finally {
        $writer.Dispose()
    }

    $logo = Resize-Art $art 300
    try {
        $logo.Save($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($StoreLogo),
            [Drawing.Imaging.ImageFormat]::Png)
    } finally {
        $logo.Dispose()
    }
} finally {
    $art.Dispose()
}
