$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName PresentationCore

$root = Split-Path -Parent $PSScriptRoot
$icoPath = Join-Path $root 'assets\nailong.ico'
$png256Path = Join-Path $root 'assets\nailong_256.png'

# Decode highest-res frame from ICO using WPF BitmapDecoder (supports PNG-compressed 256x256 ICO frames reliably)
$stream = [System.IO.File]::OpenRead($icoPath)
try {
    $decoder = New-Object System.Windows.Media.Imaging.IconBitmapDecoder($stream, [System.Windows.Media.Imaging.BitmapCreateOptions]::PreservePixelFormat, [System.Windows.Media.Imaging.BitmapCacheOption]::OnLoad)
    $best = $decoder.Frames | Sort-Object PixelWidth -Descending | Select-Object -First 1
    Write-Output "Decoded best ICO frame: $($best.PixelWidth)x$($best.PixelHeight)"
    $encoder = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $encoder.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($best))
    $outFs = [System.IO.File]::Create($png256Path)
    try { $encoder.Save($outFs) } finally { $outFs.Dispose() }
} finally {
    $stream.Dispose()
}

function Resize-IconPng {
    param([string]$Src, [string]$Dst, [int]$Size, [switch]$Round)
    $dir = Split-Path -Parent $Dst
    if (!(Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    $srcImg = [System.Drawing.Image]::FromFile($Src)
    try {
        $bmp = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        try {
            $g = [System.Drawing.Graphics]::FromImage($bmp)
            try {
                $g.Clear([System.Drawing.Color]::Transparent)
                $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
                $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
                $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
                if ($Round) {
                    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
                    $path.AddEllipse(0, 0, $Size, $Size)
                    $g.SetClip($path)
                }
                $g.DrawImage($srcImg, 0, 0, $Size, $Size)
            } finally { $g.Dispose() }
            $bmp.Save($Dst, [System.Drawing.Imaging.ImageFormat]::Png)
        } finally { $bmp.Dispose() }
    } finally { $srcImg.Dispose() }
    Write-Output "Generated: $Dst (${Size}x${Size})"
}

$res = Join-Path $root 'android\app\src\main\res'
$sizes = @{
    'mipmap-mdpi' = 48
    'mipmap-hdpi' = 72
    'mipmap-xhdpi' = 96
    'mipmap-xxhdpi' = 144
    'mipmap-xxxhdpi' = 192
}
foreach ($kv in $sizes.GetEnumerator()) {
    Resize-IconPng -Src $png256Path -Dst (Join-Path $res "$($kv.Key)\ic_launcher.png") -Size $kv.Value
    Resize-IconPng -Src $png256Path -Dst (Join-Path $res "$($kv.Key)\ic_launcher_round.png") -Size $kv.Value -Round
}
Resize-IconPng -Src $png256Path -Dst (Join-Path $res 'drawable\ic_nailong_logo.png') -Size 192
