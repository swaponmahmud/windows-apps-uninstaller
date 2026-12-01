$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase

$assets = Join-Path $PSScriptRoot 'Assets'
$exporter = Join-Path $PSScriptRoot 'Packaging\Export-Icons.ps1'
$temporary = New-TemporaryFile
try {
    $reader = [System.Xml.XmlReader]::Create((Join-Path $assets 'ProductMark.xaml'))
    try { $resources = [Windows.Markup.XamlReader]::Load($reader) }
    finally { $reader.Dispose() }

    $visual = [Windows.Media.DrawingVisual]::new()
    $context = $visual.RenderOpen()
    try {
        $context.PushTransform([Windows.Media.ScaleTransform]::new(2, 2))
        $context.DrawDrawing($resources['ProductMark'].Drawing)
        $context.Pop()
    }
    finally { $context.Close() }

    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new(512, 512, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = [IO.File]::Create($temporary.FullName)
    try { $encoder.Save($stream) }
    finally { $stream.Dispose() }

    $options = @{
        Source = $temporary.FullName
        WindowsIcon = Join-Path $assets 'WindowsAppsUninstaller.ico'
        StoreLogo = Join-Path $assets 'WindowsAppsUninstaller.png'
    }
    & $exporter @options
}
finally { Remove-Item -LiteralPath $temporary.FullName }
