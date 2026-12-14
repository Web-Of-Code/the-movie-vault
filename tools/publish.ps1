<#
.SYNOPSIS
    Builds the portable The Movie Vault folder.

.DESCRIPTION
    Creates (or updates) a self-contained vault folder that runs on any Windows 10/11 x64 PC with nothing installed:

      <Out>\
        The Movie Vault.exe     launcher (Native AOT, starts App\ with this folder as the vault)
        App\                    the app, with .NET, the Windows App SDK and LibVLC (the player, every codec) inside
        Tools\                  vault.exe (command-line tool), ffmpeg.exe, ffprobe.exe
        Packs\<pack>\           pack data files (pack.json, timeline.json, themes.json, dossiers\)
        Vault\  Incoming\       settings, database, drop folder

    Running it again replaces App\ and Tools\ only. Packs, media, settings and watch history are never touched;
    pack data files are copied only when the pack folder does not have them yet (your edits are kept).

.EXAMPLE
    ./tools/publish.ps1 -Out 'E:\The Movie Vault'

.EXAMPLE
    ./tools/publish.ps1 -Master -Out 'G:\the-movie-vault-app\Master'

    The master vault: the same App\ and Tools\, started by "The Movie Vault Master.exe", which shows every vault on
    every drive in one hub. No packs, database or vault-id.json of its own; its saved catalogs, art and settings go
    in Master\. HANDOFF.md (docs\master-handoff.md) goes along for setting it up on another PC.
#>
param(
    [Parameter(Mandatory)] [string]$Out,
    [string[]]$Packs = @('classics'),
    [switch]$NoFfmpeg,
    [switch]$Master
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$Out = [System.IO.Path]::GetFullPath($Out)
$work = Join-Path ([System.IO.Path]::GetTempPath()) "movievault-publish-$PID"

if (Get-Process -Name TheMovieVault -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$Out*" }) {
    throw 'The Movie Vault is running from that folder. Close it first so its files can be replaced.'
}

function Publish([string]$project, [string]$dest, [string[]]$extra) {
    Write-Host "Publishing $project..."
    dotnet publish (Join-Path $repo $project) -c Release -r win-x64 -o $dest --nologo -v:q @extra
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish $project failed ($LASTEXITCODE)" }
}

New-Item -ItemType Directory -Force $Out | Out-Null
foreach ($dir in 'App', 'Tools') {
    $path = Join-Path $Out $dir
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
}

Publish 'src\Vault.App\Vault.App.csproj' (Join-Path $Out 'App') @('-p:Platform=x64', '--self-contained', 'true')
Publish 'src\Vault.Cli\Vault.Cli.csproj' (Join-Path $Out 'Tools') @('--self-contained', 'true', '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true')
# The launcher is Native AOT, which needs the MSVC linker; the SDK finds it through vswhere.exe.
$installer = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
if ((Test-Path $installer) -and -not ($env:PATH -split ';' -contains $installer)) { $env:PATH = "$installer;$env:PATH" }
try {
    Publish 'src\Vault.Launcher\Vault.Launcher.csproj' $work @()
}
catch {
    # No C++ build tools: a self-contained single file works too, it is just bigger.
    Write-Warning "Native launcher failed ($_); building a self-contained one instead."
    Publish 'src\Vault.Launcher\Vault.Launcher.csproj' $work @('-p:PublishAot=false', '--self-contained', 'true', '-p:PublishSingleFile=true', '-p:PublishTrimmed=true')
}
$launcherName = if ($Master) { 'The Movie Vault Master.exe' } else { 'The Movie Vault.exe' }
Copy-Item (Join-Path $work 'The Movie Vault.exe') (Join-Path $Out $launcherName) -Force
Remove-Item -LiteralPath $work -Recurse -Force

if (-not $NoFfmpeg) {
    foreach ($tool in 'ffmpeg', 'ffprobe') {
        $source = (Get-Command $tool -ErrorAction SilentlyContinue).Source
        if (-not $source) { Write-Warning "$tool not found on PATH: intro skip and codec checks need it in Tools\." ; continue }
        Copy-Item $source (Join-Path $Out 'Tools') -Force
    }
}

if ($Master) {
    New-Item -ItemType Directory -Force (Join-Path $Out 'Master') | Out-Null
    Copy-Item (Join-Path $repo 'docs\master-handoff.md') (Join-Path $Out 'HANDOFF.md') -Force
    $libvlc = Join-Path $Out 'App\libvlc\win-x64\libvlc.dll'
    if (-not (Test-Path -LiteralPath $libvlc)) { throw "LibVLC is missing from the published app ($libvlc)." }
    Get-ChildItem (Join-Path $Out 'App'), (Join-Path $Out 'Tools') -Recurse -Filter *.pdb | Remove-Item -Force
    @"
The Movie Vault · Master
========================
Start:      double-click "The Movie Vault Master.exe" (add --fullscreen to a shortcut for TV mode).
What:       every vault on every drive in one hub. Vaults are found by their vault-id.json on any drive (internal,
            USB, SD card), whatever its letter; unplugged vaults stay listed from their saved catalog.
Hub:        Left/Right picks a vault, A enters its wing, B comes back. Up reaches Tonight (Continue Watching from
            every vault). Y or typing searches every vault. Menu shows the phone remote's QR code.
Settings:   Master\master.json: "phoneRemote", "phoneRemotePort", "reduceMotion" (true on a slow PC).
Saved:      Master\vaults\ (each vault's catalog) and Master\art\ (small art copies). Safe to delete; rebuilt
            the next time the drives are found.
Vault TV:   the TV server (port 8766) streams every vault to the Vault TV app on the TV; pair it with the code on
            the phone panel (Menu). "tvServer": false in Master\master.json turns it off. API: docs/tv-api.md.
Progress:   written back into each vault's own database, so each vault's own app resumes there too.
Tools\:     vault.exe (makes and maintains vaults), ffmpeg.exe, ffprobe.exe. See HANDOFF.md.
The whole folder can be moved or copied to another drive or PC; nothing is stored outside it.
"@ | Set-Content (Join-Path $Out 'README.txt') -Encoding utf8
    $appMb = (Get-ChildItem (Join-Path $Out 'App') -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
    Write-Host ('Done (master): {0}  (App {1:N0} MB)' -f $Out, $appMb)
    return
}

foreach ($dir in 'Packs', 'Vault', 'Incoming') { New-Item -ItemType Directory -Force (Join-Path $Out $dir) | Out-Null }
foreach ($pack in $Packs) {
    $source = Join-Path $repo "packs\$pack"
    $target = Join-Path $Out "Packs\$pack"
    Get-ChildItem $source -Recurse -File | ForEach-Object {
        $relative = $_.FullName.Substring($source.Length + 1)
        $destination = Join-Path $target $relative
        if (-not (Test-Path -LiteralPath $destination)) {
            New-Item -ItemType Directory -Force (Split-Path $destination) | Out-Null
            Copy-Item $_.FullName $destination
        }
    }
    # Create the pack's own media folders. Folders outside the pack (media read in place, "../../Movies") are left alone.
    $manifest = Get-Content -Raw (Join-Path $target 'pack.json') | ConvertFrom-Json
    $folders = @($manifest.media.films) + @($manifest.media.series) | Where-Object { $_ }
    if (-not $folders) { $folders = @('Films', 'Series') }
    foreach ($media in $folders) {
        $dir = [System.IO.Path]::GetFullPath((Join-Path $target $media))
        if ($dir.StartsWith($target + [System.IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            New-Item -ItemType Directory -Force $dir | Out-Null
        }
    }
}

# vault-id.json: how the master app finds this vault on any drive. Kept when it exists (the id never changes).
& (Join-Path $Out 'Tools\vault.exe') --root $Out id
if ($LASTEXITCODE -ne 0) { throw "vault.exe id failed ($LASTEXITCODE)" }

# The player must travel with the app: without App\libvlc the vault would depend on the PC's codecs.
$libvlc = Join-Path $Out 'App\libvlc\win-x64\libvlc.dll'
if (-not (Test-Path -LiteralPath $libvlc)) { throw "LibVLC is missing from the published app ($libvlc)." }

Get-ChildItem (Join-Path $Out 'App'), (Join-Path $Out 'Tools') -Recurse -Filter *.pdb | Remove-Item -Force
@"
The Movie Vault
===============
Start:      double-click "The Movie Vault.exe" (add --fullscreen to a shortcut for TV mode).
Media:      each pack's pack.json names its media folders ("media"). They can be the pack's own Films\ and Series\,
            or folders elsewhere in this vault (e.g. Movies\, TV Shows\), which are read where they are, never changed.
Playback:   LibVLC is built in (App\libvlc): every common codec plays with nothing installed on the PC.
Easier:     drop files in Incoming\ while the app runs; they are recognised, renamed and filed.
Artwork:    put a free TMDB API key in Vault\config.json ("tmdbApiKey"), then run: Tools\vault.exe fetch
Intros:     found automatically in the background (or run Tools\vault.exe intros).
Controller: D-pad move, A select, B back, X audio, Y subtitles, LB/RB jump, Menu top bar, View full screen.
Phone:      Phone (home top bar) shows a QR code; scan it to use your phone as the controller (same Wi-Fi, nothing to install).
            The first time, Windows Firewall asks to allow the app on private networks: allow it. With a VPN on, turn on its
            "allow local network" option. Mouse and keyboard work too: wheel and arrows move, click opens.
The whole folder can be moved or copied to another drive or PC; nothing is stored outside it.
"@ | Set-Content (Join-Path $Out 'README.txt') -Encoding utf8

$appMb = (Get-ChildItem (Join-Path $Out 'App') -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
$vlcMb = (Get-ChildItem (Join-Path $Out 'App\libvlc') -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
$toolsMb = (Get-ChildItem (Join-Path $Out 'Tools') -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
Write-Host ('Done: {0}  (App {1:N0} MB incl. LibVLC {3:N0} MB, Tools {2:N0} MB)' -f $Out, $appMb, $toolsMb, $vlcMb)
