<#
.SYNOPSIS
    Drives The Movie Vault through its test pipe: simulated controller input, state and screenshots.
    Never touches the real mouse, keyboard or controller.

.EXAMPLE
    pwsh tools/ui-drive.ps1 -Root D:\vault -Launch -Commands 'state','nav Right','shot C:\tmp\home.png'

.PARAMETER Launch
    Start the app first (Debug x64 build) on the tablet display (X=1920, Y=0, 1371x857).
    Without it, connects to an app already started with --test-pipe <Pipe>.
#>
param(
    [string]$Root,
    [string[]]$Commands = @('state'),
    [string]$Pipe = 'movievault-test',
    [switch]$Launch,
    [string]$Window = '1920,0,1371,857',
    [int]$DelayMs = 350,
    # Launch this exe instead of the Debug build (e.g. a published "The Movie Vault.exe").
    [string]$Exe
)

$ErrorActionPreference = 'Stop'
$exe = if ($Exe) { $Exe } else { Join-Path $PSScriptRoot '..\src\Vault.App\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\TheMovieVault.exe' }

if ($Launch) {
    $arguments = @('--test-pipe', $Pipe, '--window', $Window)
    if ($Root) { $arguments += @('--root', "`"$Root`"") }
    Start-Process -FilePath (Resolve-Path $exe) -ArgumentList $arguments | Out-Null
}

$client = [System.IO.Pipes.NamedPipeClientStream]::new('.', $Pipe, [System.IO.Pipes.PipeDirection]::InOut)
$client.Connect(15000)
$reader = [System.IO.StreamReader]::new($client)
$writer = [System.IO.StreamWriter]::new($client)
$writer.AutoFlush = $true

function Send([string]$line) {
    $writer.WriteLine($line)
    return $reader.ReadLine()
}

# Wait until the vault is open (splash gone) or it reports an error.
if ($Launch) {
    for ($i = 0; $i -lt 60; $i++) {
        $state = Send 'state' | ConvertFrom-Json
        if ($state.ready) { break }
        Start-Sleep -Milliseconds 250
    }
}

# A screenshot of the window as it is on screen (video included, which the app's own "shot" cannot capture).
function Save-ScreenShot([string]$path) {
    $state = Send 'state' | ConvertFrom-Json
    $w = $state.window
    Add-Type -AssemblyName System.Drawing
    $bitmap = [System.Drawing.Bitmap]::new([int]$w.Width, [int]$w.Height)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.CopyFromScreen([int]$w.x, [int]$w.y, 0, 0, $bitmap.Size)
    New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
    $bitmap.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $graphics.Dispose(); $bitmap.Dispose()
}

foreach ($command in $Commands) {
    if ($command -match '^sleep (\d+)$') { Start-Sleep -Milliseconds $Matches[1]; continue }
    if ($command -match '^screen (.+)$') { Save-ScreenShot $Matches[1]; Write-Output "$command => ok"; continue }
    $reply = Send $command
    Write-Output "$command => $reply"
    if ($command -like 'nav *' -or $command -like 'mouse *') { Start-Sleep -Milliseconds $DelayMs }
}
$client.Dispose()
