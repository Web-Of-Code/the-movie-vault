<#
.SYNOPSIS
  Generates packs/series/pack.json and themes.json from the list of real file names (Phase 72).

.DESCRIPTION
  The Series vault (franchise-collection-vault on MOVIE-VAULT) holds franchise films as <Genre>/<franchise>-vault/<file>.
  Each film becomes one entry: title and year from the file name, its genre collection and its franchise collection,
  "era" = genre. Orderings: by franchise (franchises A-Z, each in release order), release, and A-Z.
  Input is tests/Vault.Tests/Fixtures/series-files.txt (one relative path per line) and tools/series-tmdb.tsv (TMDB id
  and title per entry id, from the vault's first `fetch`, Phase 73). With a TMDB row, an entry shows TMDB's title
  (with its colons) and keeps the file name's title as an alias, so the file still matches. Entry ids always come from
  the file name, so they do not change. Re-running overwrites pack.json: make lasting changes here, not in pack.json.
#>
param(
    [string]$Repo = (Split-Path $PSScriptRoot -Parent),
    # A franchise gets its own shelf (collection) only with this many films. The app (build of 2026-10-23) crashes
    # building its home page with about 139 shelves (Phase 73: 135 opened, 139 did not), so the two-film franchises
    # have no shelf; the "By franchise" ordering still keeps every franchise together. Lower it to 1 once the home
    # page builds shelves lazily.
    [int]$MinFilmsForShelf = 3
)
$ErrorActionPreference = 'Stop'
$files = Get-Content (Join-Path $Repo 'tests/Vault.Tests/Fixtures/series-files.txt') -Encoding utf8 | Where-Object { $_.Trim() }

$genres = [ordered]@{
    'Action'           = @{ id = 'action';         description = 'Cops, killers, spies and soldiers, film after film.' }
    'Classic Horror'   = @{ id = 'classic-horror'; description = 'Freddy, Jason, Michael Myers, Chucky, Pinhead, Carrie, The Thing and the Overlook Hotel.' }
    'Comedy'           = @{ id = 'comedy';         description = 'Sequels, spoofs, trilogies and Dave Chappelle.' }
    'Crime'            = @{ id = 'crime';          description = 'Heists, crews and the streets.' }
    'Drama'            = @{ id = 'drama';          description = 'Rocky Balboa, from Philadelphia to the end.' }
    'Horror'           = @{ id = 'horror';         description = 'Hauntings, slashers, creatures and the things that come back.' }
    'Sci-Fi & Fantasy' = @{ id = 'scifi';          description = 'Other worlds, time travel and things that should not exist.' }
    'Thriller'         = @{ id = 'thriller';       description = 'Killers, magicians, detectives and the end of the world.' }
}

# Franchise names where the folder name does not say it well. Others: folder name without "-vault", in title case.
$names = @{
    '47-ronin' = '47 Ronin'; '48-hrs' = '48 Hrs.'; 'dollars-trilogy-man-with-no-name' = 'The Dollars Trilogy'
    'gi-joe' = 'G.I. Joe'; 'ip-man' = 'Ip Man'; 'ripd' = 'R.I.P.D.'; 'sherlock-holmes-guy-ritchie' = 'Sherlock Holmes'
    "smokin-aces" = "Smokin' Aces"; 'the-hitmans-bodyguard' = "The Hitman's Bodyguard"; 'the-meg' = 'The Meg'
    'a-nightmare-on-elm-street' = 'A Nightmare on Elm Street'; 'childs-play-chucky' = "Child's Play"
    'friday-the-13th' = 'Friday the 13th'; 'from-dusk-till-dawn' = 'From Dusk Till Dawn'
    'almighty-bruce-and-evan' = 'Bruce and Evan Almighty'; 'bill-and-ted' = 'Bill & Ted'
    'dave-chappelle' = 'Dave Chappelle: Stand-up'; 'dumb-and-dumber' = 'Dumb and Dumber'; 'friday' = 'Friday'
    'harold-and-kumar' = 'Harold & Kumar'; 'jump-street' = 'Jump Street'; 'meet-the-parents' = 'Meet the Parents'
    'the-whole-nine-yards' = 'The Whole Nine Yards'; 'three-flavours-cornetto-trilogy' = 'The Three Flavours Cornetto Trilogy'
    'waynes-world' = "Wayne's World"; "weekend-at-bernies" = "Weekend at Bernie's"
    'den-of-thieves' = 'Den of Thieves'; 'oceans-trilogy' = "Ocean's Trilogy"
    '28-days-later' = '28 Days Later'; 'a-quiet-place' = 'A Quiet Place'; 'dont-breathe' = "Don't Breathe"
    'five-nights-at-freddys' = "Five Nights at Freddy's"; 'it' = 'It'; 'tales-from-the-crypt' = 'Tales from the Crypt'
    'the-black-phone' = 'The Black Phone'; 'the-conjuring-universe' = 'The Conjuring Universe'
    'back-to-the-future' = 'Back to the Future'; 'clash-of-the-titans' = 'Clash of the Titans'
    'escape-from-snake-plissken' = 'Escape from New York and L.A.'; 'men-in-black' = 'Men in Black'
    'hannibal-lecter' = 'Hannibal Lecter'; 'now-you-see-me' = 'Now You See Me'
    'teenage-mutant-ninja-turtles' = 'Teenage Mutant Ninja Turtles'; 'beverly-hills-cop' = 'Beverly Hills Cop'
    'jason-bourne' = 'Jason Bourne'; 'mad-max' = 'Mad Max'; 'the-expendables' = 'The Expendables'
}
# Files with no year in their name: the year of the film, so matching and TMDB search find it.
$years = @{ 'Men In Black' = 1997; 'Men in Black International' = 2019 }
# TMDB titles too long for a tile: shown as the file names have them.
$shortTitles = @{ 'borat' = 'Borat'; 'borat-subsequent-moviefilm' = 'Borat Subsequent Moviefilm' }

$tmdb = @{}
$tmdbFile = Join-Path $Repo 'tools/series-tmdb.tsv'
if (Test-Path $tmdbFile) {
    foreach ($line in (Get-Content $tmdbFile -Encoding utf8 | Where-Object { $_ -and -not $_.StartsWith('#') })) {
        $cols = $line -split "`t"
        $tmdb[$cols[0]] = @{ Id = [int]$cols[1]; Title = $cols[2] }
    }
}

function Get-Slug([string]$s) {
    $s = $s.ToLowerInvariant() -replace "['’]", '' -replace '&', ' and ' -replace '[^a-z0-9]+', '-'
    $s.Trim('-')
}
function Get-SortKey([string]$s) { ($s -replace '^(The|A|An) ', '').ToLowerInvariant() }
function Get-TitleCase([string]$slug) {
    $small = 'a', 'an', 'and', 'at', 'by', 'for', 'from', 'in', 'of', 'on', 'the', 'to', 'with'
    $i = 0
    (($slug -split '-') | ForEach-Object {
        $w = if ($i -gt 0 -and $small -contains $_) { $_ } else { $_.Substring(0, 1).ToUpperInvariant() + $_.Substring(1) }
        $i++; $w
    }) -join ' '
}

$films = foreach ($path in $files) {
    $parts = $path -split '/'
    $genre = $parts[0]; $folder = $parts[1] -replace '-vault$', ''; $stem = [IO.Path]::GetFileNameWithoutExtension($parts[2])
    $year = $null; $title = $stem
    if ($stem -match '^(?<t>.+?) \((?<y>(19|20)\d\d)\)$') { $title = $Matches.t; $year = [int]$Matches.y }
    elseif ($stem -match '^(?<t>.+?)[ .](?<y>(19|20)\d\d)( UNRATED)?$') { $title = $Matches.t; $year = [int]$Matches.y }
    $title = ($title -replace '\.', ' ' -replace '\s{2,}', ' ').Trim()
    if ($title -match '^Men In Black( II| 3)?$') { $title = $title -replace '^Men In Black', 'Men in Black' }
    if (-not $year -and $years.ContainsKey($stem)) { $year = $years[$stem] }
    [pscustomobject]@{
        Path = $path; Genre = $genre; Franchise = $folder; Title = $title; Year = $year
        FranchiseName = if ($names.ContainsKey($folder)) { $names[$folder] } else { Get-TitleCase $folder }
    }
}

# Entry ids: the title's slug, with the year when two films share a title (Hellboy 2004 and 2019).
$dupes = $films | Group-Object { Get-Slug $_.Title } | Where-Object Count -gt 1 | ForEach-Object Name
foreach ($f in $films) {
    $slug = Get-Slug $f.Title
    $f | Add-Member Id $(if ($dupes -contains $slug -and $f.Year) { "$slug-$($f.Year)" } else { $slug })
}
$ids = $films | Group-Object Id | Where-Object Count -gt 1
if ($ids) { throw "Duplicate entry ids: $($ids.Name -join ', ')" }

# Shown title: TMDB's where known (or a short form of it); the file name's title stays as an alias.
foreach ($f in $films) {
    $shown = if ($shortTitles.ContainsKey($f.Id)) { $shortTitles[$f.Id] } elseif ($tmdb.ContainsKey($f.Id)) { $tmdb[$f.Id].Title } else { $f.Title }
    $f | Add-Member FileTitle $f.Title
    $f.Title = $shown
    $f | Add-Member TmdbId $(if ($tmdb.ContainsKey($f.Id)) { $tmdb[$f.Id].Id } else { $null })
}

# Positions go up in tens. A film with no year sorts last in its franchise and has no release position.
$byYear = { if ($_.Year) { $_.Year } else { 9999 } }
$pos = 10; $franchiseOrder = @{}
foreach ($group in ($films | Group-Object Franchise | Sort-Object { Get-SortKey $_.Group[0].FranchiseName })) {
    foreach ($f in ($group.Group | Sort-Object $byYear, { Get-SortKey $_.Title })) { $franchiseOrder[$f.Id] = $pos; $pos += 10 }
}
$pos = 10; $releaseOrder = @{}
foreach ($f in ($films | Where-Object Year | Sort-Object Year, { Get-SortKey $_.Title })) { $releaseOrder[$f.Id] = $pos; $pos += 10 }
$pos = 10; $azOrder = @{}
foreach ($f in ($films | Sort-Object { Get-SortKey $_.Title }, $byYear)) { $azOrder[$f.Id] = $pos; $pos += 10 }

# Windows PowerShell writes ' & < > as ' and so on: valid JSON, but hard to read, so they are put back.
function ConvertTo-JsonString([string]$s) {
    ($s | ConvertTo-Json -Compress) -replace '\\u0027', "'" -replace '\\u0026', '&' -replace '\\u003c', '<' -replace '\\u003e', '>'
}

$out = New-Object System.Text.StringBuilder
[void]$out.AppendLine('{')
[void]$out.AppendLine('  // The Series vault pack: franchise films, read in place from the vault''s genre folders, one folder per franchise')
[void]$out.AppendLine('  // (<Genre>\<franchise>-vault\<file>; never copied or renamed). Generated by tools/make-series-pack.ps1 (Phase 72)')
[void]$out.AppendLine('  // from tests/Vault.Tests/Fixtures/series-files.txt. Each entry belongs to its genre collection and its franchise')
[void]$out.AppendLine('  // collection; "era" (theme) is the genre. Year from the file name; title and TMDB id from the first fetch')
[void]$out.AppendLine('  // (tools/series-tmdb.tsv), with the file name''s title as an alias where it differs. "franchise" keeps each franchise')
[void]$out.AppendLine('  // together in release order, franchises A-Z. Positions go up in tens so films can be slotted in later. Big franchises')
[void]$out.AppendLine('  // with a story order of their own are vaults of their own beside this one (the-series-vault-app\<name>-vault).')
[void]$out.AppendLine("  // Only franchises with $MinFilmsForShelf or more films have a shelf: the app crashes with about 139 shelves (Phase 73).")
[void]$out.AppendLine('  "schema": 1,')
[void]$out.AppendLine('  "id": "series",')
[void]$out.AppendLine('  "name": "Series",')
[void]$out.AppendLine('  "description": "Franchise films, each series together: sequels, trilogies, remakes and spin-offs across every genre.",')
[void]$out.AppendLine('  "version": "0.1.0",')
[void]$out.AppendLine('  "media": {"films": "../.."},')
[void]$out.AppendLine('  "orderings": [')
[void]$out.AppendLine('    {"id": "franchise", "name": "By franchise", "description": "Each franchise together, in the order its films came out; franchises A-Z."},')
[void]$out.AppendLine('    {"id": "release", "name": "Release order", "description": "Every film in the order it came out."},')
[void]$out.AppendLine('    {"id": "az", "name": "A-Z", "description": "Every film by title, ignoring a leading The, A or An."}')
[void]$out.AppendLine('  ],')
[void]$out.AppendLine('  "collections": [')
$collections = New-Object System.Collections.Generic.List[string]
foreach ($g in $genres.Keys) {
    $collections.Add(('    {{"id": "{0}", "name": {1}, "description": {2}}}' -f $genres[$g].id, (ConvertTo-JsonString $g), (ConvertTo-JsonString $genres[$g].description)))
}
$shelved = @($films | Group-Object Franchise | Where-Object Count -ge $MinFilmsForShelf | ForEach-Object Name)
foreach ($group in ($films | Group-Object Franchise | Where-Object { $shelved -contains $_.Name } | Sort-Object { Get-SortKey $_.Group[0].FranchiseName })) {
    $first = $group.Group[0]
    $count = $group.Count
    $desc = if ($count -eq 1) { '1 film.' } else { "$count films." }
    $collections.Add(('    {{"id": "{0}", "name": {1}, "description": {2}}}' -f $first.Franchise, (ConvertTo-JsonString $first.FranchiseName), (ConvertTo-JsonString "$($first.Genre). $desc")))
}
[void]$out.AppendLine(($collections -join ",`n"))
[void]$out.AppendLine('  ],')
[void]$out.AppendLine('  "entries": [')
$entries = foreach ($f in ($films | Sort-Object Id)) {
    $order = '"franchise": {0}' -f $franchiseOrder[$f.Id]
    if ($releaseOrder.ContainsKey($f.Id)) { $order += ', "release": {0}' -f $releaseOrder[$f.Id] }
    $order += ', "az": {0}' -f $azOrder[$f.Id]
    $year = if ($f.Year) { ', "year": {0}' -f $f.Year } else { '' }
    if ($f.TmdbId) { $year += ', "tmdbId": {0}' -f $f.TmdbId }
    $aliases = if ($f.FileTitle -cne $f.Title) { ConvertTo-JsonString $f.FileTitle } else { '' }
    $shelf = if ($shelved -contains $f.Franchise) { ', "{0}"' -f $f.Franchise } else { '' }
    '    {{"id": "{0}", "kind": "Film", "title": {1}{2}, "aliases": [{6}], "order": {{{3}}}, "collections": ["{4}"{5}], "era": "{4}"}}' -f `
        $f.Id, (ConvertTo-JsonString $f.Title), $year, $order, $genres[$f.Genre].id, $shelf, $aliases
}
[void]$out.AppendLine(($entries -join ",`n"))
[void]$out.AppendLine('  ]')
[void]$out.Append('}')

$packDir = Join-Path $Repo 'packs/series'
New-Item -ItemType Directory -Force $packDir | Out-Null
$utf8 = New-Object Text.UTF8Encoding $false
[IO.File]::WriteAllText((Join-Path $packDir 'pack.json'), ($out.ToString() -replace "`r`n", "`n") + "`n", $utf8)

$themes = @'
{
  // Genre palettes, the same as the Standalone vault's (without Family: those films went to Amber Movies, Phase 93),
  // plus Classic Horror. Each entry's "era" (its genre) picks one; franchise shelves take the colours of each film's genre.
  "schema": 1,
  "eras": {
    "action":         { "name": "Action", "accent": "#FF5A1F", "accent2": "#FFC93C", "tint": "#1C0A04" },
    "classic-horror": { "name": "Classic Horror", "accent": "#8B0000", "accent2": "#E0A526", "tint": "#120404" },
    "comedy":         { "name": "Comedy", "accent": "#FFD23F", "accent2": "#3EC1D3", "tint": "#1A1606" },
    "crime":          { "name": "Crime", "accent": "#2EAD6B", "accent2": "#C9A227", "tint": "#06160E" },
    "drama":          { "name": "Drama", "accent": "#C77DBA", "accent2": "#E8B04A", "tint": "#160A14" },
    "horror":         { "name": "Horror", "accent": "#B3122E", "accent2": "#7A3FA0", "tint": "#140406" },
    "scifi":          { "name": "Sci-Fi & Fantasy", "accent": "#8C6CFF", "accent2": "#00E5FF", "tint": "#0C0820" },
    "thriller":       { "name": "Thriller", "accent": "#6F8FA8", "accent2": "#D64545", "tint": "#0A1016" }
  }
}
'@
[IO.File]::WriteAllText((Join-Path $packDir 'themes.json'), ($themes -replace "`r`n", "`n"), $utf8)
"Wrote $($films.Count) entries, $($collections.Count) collections to $packDir"
