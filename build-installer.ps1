$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

function New-FallbackLogoPng {
    param([string]$PngPath)
    Add-Type -AssemblyName System.Drawing
    $bmp = New-Object System.Drawing.Bitmap(256, 256)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::FromArgb(24, 26, 31))

    $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(59, 130, 246), 10)
    $g.DrawRectangle($pen, 14, 14, 228, 228)

    $font = New-Object System.Drawing.Font("Consolas", 68, [System.Drawing.FontStyle]::Bold)
    $brush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(245, 158, 11))
    $sf = New-Object System.Drawing.StringFormat
    $sf.Alignment = [System.Drawing.StringAlignment]::Center
    $sf.LineAlignment = [System.Drawing.StringAlignment]::Center
    $g.DrawString("ST", $font, $brush, (New-Object System.Drawing.RectangleF(0, 0, 256, 256)), $sf)

    $bmp.Save($PngPath, [System.Drawing.Imaging.ImageFormat]::Png)
    $sf.Dispose(); $brush.Dispose(); $font.Dispose(); $pen.Dispose(); $g.Dispose(); $bmp.Dispose()
}

function New-AppIconFromPng {
    param([string]$PngPath, [string]$IcoPath)
    Add-Type -AssemblyName System.Drawing
    $src = [System.Drawing.Image]::FromFile((Resolve-Path $PngPath))
    $sizes = @(16, 32, 48, 256)
    $pngBlobs = @()

    foreach ($s in $sizes) {
        $bmp = New-Object System.Drawing.Bitmap($s, $s)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
        $g.DrawImage($src, 0, 0, $s, $s)
        $g.Dispose()

        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $pngBlobs += ,($ms.ToArray())
        $ms.Dispose()
        $bmp.Dispose()
    }
    $src.Dispose()

    $fs = [System.IO.File]::Create($IcoPath)
    $bw = New-Object System.IO.BinaryWriter($fs)
    $bw.Write([UInt16]0)
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]$sizes.Count)

    $offset = 6 + (16 * $sizes.Count)
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $dim = if ($sizes[$i] -ge 256) { [byte]0 } else { [byte]$sizes[$i] }
        $blob = $pngBlobs[$i]
        $bw.Write($dim)
        $bw.Write($dim)
        $bw.Write([byte]0)
        $bw.Write([byte]0)
        $bw.Write([UInt16]1)
        $bw.Write([UInt16]32)
        $bw.Write([UInt32]$blob.Length)
        $bw.Write([UInt32]$offset)
        $offset += $blob.Length
    }
    foreach ($blob in $pngBlobs) {
        $bw.Write($blob)
    }
    $bw.Dispose()
    $fs.Dispose()
}

Write-Host "=== 1/4 Locating project & icon assets ===" -ForegroundColor Cyan
$csproj = Get-ChildItem -Path $PSScriptRoot -Filter "*.csproj" -Recurse -Depth 2 | Select-Object -First 1
if (-not $csproj) {
    throw "No .csproj file found in '$PSScriptRoot'. Run 'dotnet new wpf' or place your .csproj in this folder."
}
$projDir = $csproj.DirectoryName
Write-Host "Found project: $($csproj.FullName)" -ForegroundColor Gray

$pngPath = Join-Path $projDir "logo.png"
$icoPath = Join-Path $projDir "app.ico"

if (-not (Test-Path $pngPath)) {
    Write-Host "logo.png not found — generating default logo.png..." -ForegroundColor Yellow
    New-FallbackLogoPng -PngPath $pngPath
}
if (-not (Test-Path $icoPath)) {
    Write-Host "app.ico not found — converting logo.png to multi-size app.ico..." -ForegroundColor Yellow
    New-AppIconFromPng -PngPath $pngPath -IcoPath $icoPath
}

Write-Host "=== 2/4 Cleaning previous builds ===" -ForegroundColor Cyan
$publishDir = Join-Path $PSScriptRoot "publish\win-x64"
$distDir = Join-Path $PSScriptRoot "dist"
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
if (Test-Path $distDir) { Remove-Item $distDir -Recurse -Force }

Write-Host "=== 3/4 Publishing self-contained .NET 8 Windows x64 binaries ===" -ForegroundColor Cyan
dotnet publish $csproj.FullName `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishReadyToRun=true `
    -o $publishDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE. Fix any C# compiler errors above and re-run."
}

Write-Host "=== 4/4 Compiling Windows Installer with Inno Setup ===" -ForegroundColor Cyan
$candidatePaths = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles}\Inno Setup 6\ISCC.exe"
)

$regKeys = @(
    "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1",
    "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1",
    "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1"
)
foreach ($rk in $regKeys) {
    if (Test-Path $rk) {
        $loc = (Get-ItemProperty $rk -ErrorAction SilentlyContinue).InstallLocation
        if ($loc) { $candidatePaths += (Join-Path $loc "ISCC.exe") }
    }
}

$iscc = $candidatePaths | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $iscc) {
    $cmd = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
    if ($cmd) { $iscc = $cmd.Source }
}

if (-not $iscc) {
    throw "ISCC.exe was not found in Program Files or %LOCALAPPDATA%\Programs\Inno Setup 6. Reinstall via: winget install JRSoftware.InnoSetup"
}

Write-Host "Using Inno Setup compiler: $iscc" -ForegroundColor Gray
& $iscc "/DAppIconPath=$icoPath" (Join-Path $PSScriptRoot "installer.iss")
if ($LASTEXITCODE -ne 0) {
    throw "Inno Setup compilation failed with exit code $LASTEXITCODE."
}

Write-Host "`nSUCCESS! Distributable installer created at: dist\FactoryST-Setup-0.1.1.exe" -ForegroundColor Green