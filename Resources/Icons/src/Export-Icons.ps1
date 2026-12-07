<#
  Xuất các file SVG trong thư mục này ra PNG (Resources\Icons\<Name>_<size>.png) bằng WPF.
  Chỉ hỗ trợ tập con SVG dùng cho icon: <path d>, <rect>, <circle>, với các thuộc tính
  fill, stroke, stroke-width, stroke-dasharray, stroke-linecap, stroke-linejoin.
  Kích thước PNG lấy từ thuộc tính width của <svg>; hệ toạ độ lấy từ viewBox.
  Chạy:  powershell -ExecutionPolicy Bypass -File .\Export-Icons.ps1
#>
param(
    [string]$SrcDir = $PSScriptRoot,
    [string]$OutDir = (Split-Path $PSScriptRoot -Parent)
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase

$inv = [System.Globalization.CultureInfo]::InvariantCulture
function ConvertTo-Num([string]$s) { [double]::Parse($s, $inv) }

function Get-Brush([string]$c) {
    if ([string]::IsNullOrEmpty($c) -or $c -eq 'none') { return $null }
    $b = New-Object System.Windows.Media.SolidColorBrush ([System.Windows.Media.ColorConverter]::ConvertFromString($c))
    $b.Freeze(); return $b
}

function Get-Pen($el) {
    $brush = Get-Brush $el.GetAttribute('stroke')
    if ($null -eq $brush) { return $null }
    $w = 1.0
    if ($el.HasAttribute('stroke-width')) { $w = ConvertTo-Num $el.GetAttribute('stroke-width') }
    $pen = New-Object System.Windows.Media.Pen($brush, $w)
    $cap = switch ($el.GetAttribute('stroke-linecap')) { 'round' { 'Round' } 'square' { 'Square' } default { 'Flat' } }
    $pen.StartLineCap = $cap; $pen.EndLineCap = $cap; $pen.DashCap = 'Flat'
    $pen.LineJoin = switch ($el.GetAttribute('stroke-linejoin')) { 'round' { 'Round' } 'bevel' { 'Bevel' } default { 'Miter' } }
    $dash = $el.GetAttribute('stroke-dasharray')
    if ($dash) {
        # WPF tính dash theo bội số độ dày nét, SVG tính theo đơn vị người dùng
        $vals = $dash -split '[ ,]+' | Where-Object { $_ } | ForEach-Object { (ConvertTo-Num $_) / $w }
        $pen.DashStyle = New-Object System.Windows.Media.DashStyle([double[]]$vals, 0)
    }
    $pen.Freeze(); return $pen
}

function Get-Geometry($el) {
    switch ($el.LocalName) {
        'path' { return [System.Windows.Media.Geometry]::Parse($el.GetAttribute('d')) }
        'rect' {
            $rx = 0.0; if ($el.HasAttribute('rx')) { $rx = ConvertTo-Num $el.GetAttribute('rx') }
            $r = New-Object System.Windows.Rect((ConvertTo-Num $el.GetAttribute('x')), (ConvertTo-Num $el.GetAttribute('y')),
                (ConvertTo-Num $el.GetAttribute('width')), (ConvertTo-Num $el.GetAttribute('height')))
            return New-Object System.Windows.Media.RectangleGeometry($r, $rx, $rx)
        }
        'circle' {
            $c = New-Object System.Windows.Point((ConvertTo-Num $el.GetAttribute('cx')), (ConvertTo-Num $el.GetAttribute('cy')))
            $r = ConvertTo-Num $el.GetAttribute('r')
            return New-Object System.Windows.Media.EllipseGeometry($c, $r, $r)
        }
        default { throw "Phần tử SVG không hỗ trợ: <$($el.LocalName)>" }
    }
}

Get-ChildItem -Path $SrcDir -Filter *.svg | ForEach-Object {
    $file = $_
    try {
        [xml]$doc = Get-Content -Path $file.FullName -Raw -Encoding UTF8
        $svg = $doc.DocumentElement
        $size = [int](ConvertTo-Num $svg.GetAttribute('width'))
        $vb = ($svg.GetAttribute('viewBox') -split '[ ,]+') | ForEach-Object { ConvertTo-Num $_ }
        $scale = $size / $vb[2]

        $dv = New-Object System.Windows.Media.DrawingVisual
        $dc = $dv.RenderOpen()
        [double]$offX = -1.0 * $vb[0] * $scale
        [double]$offY = -1.0 * $vb[1] * $scale
        $m = New-Object System.Windows.Media.Matrix([double]$scale, 0.0, 0.0, [double]$scale, $offX, $offY)
        $dc.PushTransform([System.Windows.Media.MatrixTransform]::new($m))
        foreach ($el in $svg.ChildNodes) {
            if ($el.NodeType -ne 'Element') { continue }
            $fill = Get-Brush $el.GetAttribute('fill')
            if ($el.LocalName -ne 'path' -and -not $el.HasAttribute('fill')) {
                $fill = Get-Brush '#000000'   # mặc định SVG của rect/circle là fill đen
            }
            $dc.DrawGeometry($fill, (Get-Pen $el), (Get-Geometry $el))
        }
        $dc.Pop(); $dc.Close()

        $bmp = New-Object System.Windows.Media.Imaging.RenderTargetBitmap($size, $size, 96, 96, [System.Windows.Media.PixelFormats]::Pbgra32)
        $bmp.Render($dv)
        $enc = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
        $enc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bmp))
        $outPath = Join-Path $OutDir ($file.BaseName + '.png')
        $fs = [System.IO.File]::Create($outPath)
        try { $enc.Save($fs) } finally { $fs.Dispose() }
        Write-Output "OK  $($file.Name) -> $outPath ($size px)"
    }
    catch {
        Write-Error "ERROR $($file.Name): $($_.Exception.Message)`n$($_.InvocationInfo.PositionMessage)`n$($_.Exception.ToString())"
    }
}
