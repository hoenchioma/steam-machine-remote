# Builds SteamMachineRemote.exe and SteamMachineRemote-Setup.exe with the C# compiler that ships with Windows
# (.NET Framework 4.8). No SDK or downloads needed.
#   powershell -ExecutionPolicy Bypass -File windows\build.ps1
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = Join-Path $here 'dist'
$csc  = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw ".NET Framework 4.8 compiler not found at $csc" }
New-Item -ItemType Directory -Force $dist | Out-Null

# App icon: a white power symbol on a green disc (same art as the tray icon).
Add-Type -AssemblyName System.Drawing
$ico = Join-Path $dist 'steam-machine-remote.ico'
$bmp = New-Object System.Drawing.Bitmap 32, 32
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = 'AntiAlias'
$g.Clear([System.Drawing.Color]::Transparent)
$g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(46, 160, 67))), 1, 1, 30, 30)
$pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), 3
$pen.StartCap = 'Round'; $pen.EndCap = 'Round'
$g.DrawArc($pen, 9, 10, 14, 14, -60, 300); $g.DrawLine($pen, 16, 7, 16, 16)
$icon = [System.Drawing.Icon]::FromHandle($bmp.GetHicon())
$fs = [System.IO.File]::Create($ico); $icon.Save($fs); $fs.Close()
$g.Dispose(); $bmp.Dispose()

& $csc /nologo /codepage:65001 /target:winexe /optimize+ "/win32icon:$ico" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll `
    "/out:$dist\SteamMachineRemote.exe" (Join-Path $here 'App.cs') (Join-Path $here 'Remote.cs')
if ($LASTEXITCODE -ne 0) { throw 'SteamMachineRemote.exe build failed' }

# Installer: embeds the app exe built above.
& $csc /nologo /codepage:65001 /target:winexe /optimize+ "/win32icon:$ico" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:Microsoft.CSharp.dll `
    "/resource:$dist\SteamMachineRemote.exe,SteamMachineRemote.exe" `
    "/out:$dist\SteamMachineRemote-Setup.exe" (Join-Path $here 'Setup.cs')
if ($LASTEXITCODE -ne 0) { throw 'SteamMachineRemote-Setup.exe build failed' }
Get-ChildItem $dist -Filter *.exe | Select-Object Name, Length
