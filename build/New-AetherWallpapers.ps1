param([string]$OutputDirectory = '')

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = Split-Path $PSScriptRoot -Parent
if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $root 'src\SystemCockpit\Assets\DesignPackages\4K'
}
$logoPath = Join-Path $root 'src\SystemCockpit\Assets\aether-logo.png'
$logo = [Drawing.Image]::FromFile($logoPath)
$width = 3840
$height = 2160
$horizon = 1110
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null

function New-Pen([int]$r, [int]$g, [int]$b, [int]$a, [single]$thickness) {
    New-Object Drawing.Pen (New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb($a, $r, $g, $b))), $thickness
}

function Fill-Gradient([Drawing.Graphics]$Graphics, [Drawing.Color]$Top, [Drawing.Color]$Middle, [Drawing.Color]$Bottom) {
    $sky = New-Object Drawing.Drawing2D.LinearGradientBrush(
        [Drawing.Rectangle]::new(0, 0, $width, $horizon), $Top, $Middle, 90)
    $ground = New-Object Drawing.Drawing2D.LinearGradientBrush(
        [Drawing.Rectangle]::new(0, $horizon, $width, $height - $horizon), $Middle, $Bottom, 90)
    try {
        $Graphics.FillRectangle($sky, 0, 0, $width, $horizon)
        $Graphics.FillRectangle($ground, 0, $horizon, $width, $height - $horizon)
    } finally {
        $sky.Dispose()
        $ground.Dispose()
    }
}

function Add-Stars([Drawing.Graphics]$Graphics, [int]$Seed, [int]$Count, [int]$Alpha = 145) {
    $random = New-Object Random($Seed)
    $cyan = New-Object Drawing.SolidBrush([Drawing.Color]::FromArgb($Alpha, 64, 245, 230))
    $magenta = New-Object Drawing.SolidBrush([Drawing.Color]::FromArgb([int]($Alpha * .75), 235, 82, 255))
    try {
        for ($index = 0; $index -lt $Count; $index++) {
            $x = $random.Next(80, $width - 80)
            $y = $random.Next(55, $horizon - 160)
            $size = $random.Next(1, 5)
            $Graphics.FillEllipse($(if ($index % 4) { $cyan } else { $magenta }), $x, $y, $size, $size)
        }
    } finally {
        $cyan.Dispose()
        $magenta.Dispose()
    }
}

function Add-Mountains([Drawing.Graphics]$Graphics, [int]$Seed, [bool]$Strong = $true) {
    $random = New-Object Random($Seed)
    $left = New-Object Collections.Generic.List[Drawing.Point]
    $right = New-Object Collections.Generic.List[Drawing.Point]
    $left.Add([Drawing.Point]::new(0, $horizon))
    for ($x = 0; $x -le 1540; $x += 110) {
        $left.Add([Drawing.Point]::new($x, $horizon - $random.Next($(if ($Strong) { 120 } else { 60 }), $(if ($Strong) { 500 } else { 250 }))))
    }
    $left.Add([Drawing.Point]::new(1540, $horizon))
    $right.Add([Drawing.Point]::new($width - 1540, $horizon))
    for ($x = $width - 1540; $x -le $width; $x += 110) {
        $right.Add([Drawing.Point]::new($x, $horizon - $random.Next($(if ($Strong) { 90 } else { 50 }), $(if ($Strong) { 470 } else { 220 }))))
    }
    $right.Add([Drawing.Point]::new($width, $horizon))
    $fill = New-Object Drawing.SolidBrush([Drawing.Color]::FromArgb(230, 5, 8, 22))
    $wire = New-Pen 105 62 190 125 2
    try {
        $Graphics.FillPolygon($fill, $left.ToArray())
        $Graphics.FillPolygon($fill, $right.ToArray())
        $Graphics.DrawLines($wire, $left.ToArray())
        $Graphics.DrawLines($wire, $right.ToArray())
        foreach ($points in @($left.ToArray(), $right.ToArray())) {
            foreach ($point in $points) {
                if ($point.Y -lt $horizon - 20) {
                    $Graphics.DrawLine($wire, $point.X, $point.Y, $point.X - 36, $horizon)
                    $Graphics.DrawLine($wire, $point.X, $point.Y, $point.X + 55, $horizon)
                }
            }
        }
    } finally {
        $fill.Dispose()
        $wire.Dispose()
    }
}

function Add-Grid([Drawing.Graphics]$Graphics, [int]$VanishingX, [bool]$Strong = $true) {
    $cyan = New-Pen 27 242 225 $(if ($Strong) { 150 } else { 85 }) $(if ($Strong) { 2.5 } else { 1.8 })
    $magenta = New-Pen 246 63 225 $(if ($Strong) { 125 } else { 72 }) 2
    try {
        for ($x = -2400; $x -le $width + 2400; $x += $(if ($Strong) { 150 } else { 190 })) {
            $Graphics.DrawLine($(if (($x / 190) % 2) { $cyan } else { $magenta }),
                $VanishingX, $horizon, $x, $height)
        }
        for ($row = 1; $row -le 15; $row++) {
            $ratio = $row / 15.0
            $y = $horizon + [Math]::Pow($ratio, 1.8) * ($height - $horizon)
            $Graphics.DrawLine($(if ($row % 3 -eq 0) { $magenta } else { $cyan }), 0, $y, $width, $y)
        }
    } finally {
        $cyan.Dispose()
        $magenta.Dispose()
    }
}

function Add-Horizon([Drawing.Graphics]$Graphics, [bool]$Strong = $true) {
    $glow = New-Pen 243 55 224 $(if ($Strong) { 65 } else { 36 }) 24
    $core = New-Pen 255 93 231 $(if ($Strong) { 220 } else { 145 }) 4
    $cyan = New-Pen 36 255 229 $(if ($Strong) { 170 } else { 90 }) 2
    try {
        $Graphics.DrawLine($glow, 0, $horizon, $width, $horizon)
        $Graphics.DrawLine($core, 0, $horizon, $width, $horizon)
        $Graphics.DrawLine($cyan, 0, $horizon - 8, $width, $horizon - 8)
    } finally {
        $glow.Dispose()
        $core.Dispose()
        $cyan.Dispose()
    }
}

function Add-Logo([Drawing.Graphics]$Graphics, [single]$X, [single]$Y, [single]$TargetWidth, [single]$Opacity) {
    $targetHeight = $TargetWidth * $logo.Height / $logo.Width
    $rect = [Drawing.RectangleF]::new($X, $Y, $TargetWidth, $targetHeight)
    $matrix = New-Object Drawing.Imaging.ColorMatrix
    $matrix.Matrix33 = $Opacity * .22
    $attributes = New-Object Drawing.Imaging.ImageAttributes
    $attributes.SetColorMatrix($matrix, [Drawing.Imaging.ColorMatrixFlag]::Default, [Drawing.Imaging.ColorAdjustType]::Bitmap)
    try {
        foreach ($offset in @(-12, 12)) {
            $glowRect = [Drawing.Rectangle]::new([int]($X + $offset), [int]($Y), [int]$TargetWidth, [int]$targetHeight)
            $Graphics.DrawImage($logo, $glowRect, 0, 0, $logo.Width, $logo.Height,
                [Drawing.GraphicsUnit]::Pixel, $attributes)
        }
        $Graphics.DrawImage($logo, $rect)
    } finally {
        $attributes.Dispose()
    }
}

function Add-QuietTaskbar([Drawing.Graphics]$Graphics) {
    $shade = New-Object Drawing.SolidBrush([Drawing.Color]::FromArgb(155, 1, 2, 9))
    try { $Graphics.FillRectangle($shade, 0, $height - 175, $width, 175) }
    finally { $shade.Dispose() }
}

function Render-Wallpaper([string]$Name, [scriptblock]$Painter) {
    $bitmap = New-Object Drawing.Bitmap($width, $height, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::HighQuality
        $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $graphics.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        & $Painter $graphics
        Add-QuietTaskbar $graphics
        $bitmap.Save((Join-Path $OutputDirectory ("aether-" + $Name + "-4k.png")), [Drawing.Imaging.ImageFormat]::Png)
    } finally {
        $graphics.Dispose()
        $bitmap.Dispose()
    }
}

try {
    Render-Wallpaper 'synthwave-horizon' {
        param($g)
        Fill-Gradient $g ([Drawing.Color]::FromArgb(2, 2, 13)) ([Drawing.Color]::FromArgb(37, 8, 55)) ([Drawing.Color]::FromArgb(2, 3, 12))
        Add-Stars $g 1107 170
        Add-Mountains $g 808 $true
        Add-Horizon $g $true
        Add-Grid $g 2380 $true
        Add-Logo $g 2020 170 1500 .9
    }
    Render-Wallpaper 'neon-grid' {
        param($g)
        Fill-Gradient $g ([Drawing.Color]::FromArgb(1, 1, 7)) ([Drawing.Color]::FromArgb(8, 3, 18)) ([Drawing.Color]::FromArgb(1, 2, 8))
        Add-Stars $g 2219 52 88
        Add-Horizon $g $false
        Add-Grid $g 2800 $false
        $trace = New-Pen 31 240 225 78 3
        $tracePink = New-Pen 238 67 222 58 2
        try {
            $g.DrawLines($trace, @(
                [Drawing.Point]::new(2100, 330), [Drawing.Point]::new(2100, 520),
                [Drawing.Point]::new(2280, 520), [Drawing.Point]::new(2280, 760)))
            $g.DrawLines($tracePink, @(
                [Drawing.Point]::new(3370, 210), [Drawing.Point]::new(3370, 430),
                [Drawing.Point]::new(3180, 430), [Drawing.Point]::new(3180, 620)))
        } finally {
            $trace.Dispose()
            $tracePink.Dispose()
        }
        Add-Logo $g 2700 240 760 .72
    }
    Render-Wallpaper 'outrun-mainboard' {
        param($g)
        Fill-Gradient $g ([Drawing.Color]::FromArgb(2, 2, 14)) ([Drawing.Color]::FromArgb(31, 7, 48)) ([Drawing.Color]::FromArgb(2, 4, 14))
        Add-Stars $g 3301 115 120
        Add-Mountains $g 904 $true
        Add-Horizon $g $true
        Add-Grid $g 2200 $true
        $cyan = New-Pen 35 245 225 130 5
        $pink = New-Pen 238 58 221 112 4
        $random = New-Object Random(86)
        try {
            for ($index = 0; $index -lt 18; $index++) {
                $x = $random.Next(80, 750)
                $y = 1180 + $index * 46
                $g.DrawLines($(if ($index % 3 -eq 0) { $pink } else { $cyan }), @(
                    [Drawing.Point]::new($x, $y), [Drawing.Point]::new($x + 320, $y),
                    [Drawing.Point]::new($x + 430, $y + 95), [Drawing.Point]::new($x + 1050, $y + 95)))
                $mirror = $width - $x
                $g.DrawLines($(if ($index % 3 -eq 0) { $cyan } else { $pink }), @(
                    [Drawing.Point]::new($mirror, $y), [Drawing.Point]::new($mirror - 320, $y),
                    [Drawing.Point]::new($mirror - 430, $y + 95), [Drawing.Point]::new($mirror - 1050, $y + 95)))
            }
        } finally {
            $cyan.Dispose()
            $pink.Dispose()
        }
        Add-Logo $g 1940 150 1250 .88
    }
} finally {
    $logo.Dispose()
}
