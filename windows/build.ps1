# Builds MicLink.exe and MicLink-Setup.exe with the C# compiler that ships with
# Windows (.NET Framework 4.8). No SDK or downloads needed.
#   powershell -ExecutionPolicy Bypass -File build.ps1
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = Join-Path $here 'dist'
$csc  = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw ".NET Framework 4.8 compiler not found at $csc" }
New-Item -ItemType Directory -Force $dist | Out-Null

# App icon: green circle with a white microphone (same art as the tray icon).
Add-Type -AssemblyName System.Drawing
$ico = Join-Path $dist 'miclink.ico'
$bmp = New-Object System.Drawing.Bitmap 32, 32
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = 'AntiAlias'
$g.Clear([System.Drawing.Color]::Transparent)
$g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(46, 160, 67))), 1, 1, 30, 30)
$white = [System.Drawing.Brushes]::White
$pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), 2.2
$g.FillEllipse($white, 12, 6, 8, 8); $g.FillRectangle($white, 12, 10, 8, 5); $g.FillEllipse($white, 12, 11, 8, 8)
$g.DrawArc($pen, 9, 9, 14, 12, 0, 180); $g.DrawLine($pen, 16, 21, 16, 25); $g.DrawLine($pen, 12, 25.5, 20, 25.5)
$icon = [System.Drawing.Icon]::FromHandle($bmp.GetHicon())
$fs = [System.IO.File]::Create($ico); $icon.Save($fs); $fs.Close()
$g.Dispose(); $bmp.Dispose()

$common = @('/nologo', '/codepage:65001', '/target:winexe', '/optimize+', "/win32icon:$ico",
            '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:System.Core.dll')

& $csc @common "/out:$dist\MicLink.exe" `
    (Join-Path $here 'App.cs') (Join-Path $here 'CoreAudio.cs') (Join-Path $here 'Streamer.cs')
if ($LASTEXITCODE -ne 0) { throw 'MicLink.exe build failed' }

& $csc @common '/r:Microsoft.CSharp.dll' "/resource:$dist\MicLink.exe,MicLink.exe" `
    "/out:$dist\MicLink-Setup.exe" (Join-Path $here 'Setup.cs')
if ($LASTEXITCODE -ne 0) { throw 'MicLink-Setup.exe build failed' }

Get-ChildItem $dist -Filter *.exe | Select-Object Name, Length
