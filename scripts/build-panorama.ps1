<#
.SYNOPSIS
    Compiles the skin panel's Panorama files (panorama/) into the "matchdesk" CS2 addon.

.DESCRIPTION
    Needs CS2 Workshop Tools (resourcecompiler.exe) and the addon "matchdesk" created
    once in Workshop Tools (Create New Addon), which makes:
        <CS2>\content\csgo_addons\matchdesk   sources the compiler reads
        <CS2>\game\csgo_addons\matchdesk      compiled _c files, mounted by -addon and published to Workshop
    The compiled files are also copied to:
        client\panorama in this repo   shipped in the release next to the plugin; Matchdesk hands them
                                       to players' PCs (Matchdesk Player puts them into their CS2)
        <CS2>\game\csgo\panorama       so the client on this PC finds the layout without the addon
    Commit client\ after a run: CI has no Workshop Tools and ships what is in the repo.
#>
param(
    [string]$Cs2Root = 'C:\Program Files (x86)\Steam\steamapps\common\Counter-Strike Global Offensive',
    [string]$Addon = 'matchdesk',
    [switch]$SkipClient
)

$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot '..\panorama' | Resolve-Path
$compiler = Join-Path $Cs2Root 'game\bin\win64\resourcecompiler.exe'
$content = Join-Path $Cs2Root "content\csgo_addons\$Addon"
$game = Join-Path $Cs2Root "game\csgo_addons\$Addon"
$client = Join-Path $Cs2Root 'game\csgo'
$repoClient = Join-Path $PSScriptRoot '..\client'

if (-not (Test-Path $compiler)) { throw "No resourcecompiler.exe at '$compiler'. Install CS2 Workshop Tools in Steam or pass -Cs2Root." }
if (-not (Test-Path $content)) { throw "No addon folder '$content'. Create the addon '$Addon' in CS2 Workshop Tools first." }

# styles first: a layout's include must already be compiled
$files = Get-ChildItem $source -Recurse -File -Include *.vcss, *.vxml | Sort-Object { $_.Extension -ne '.vcss' }, FullName
$failed = 0
foreach ($file in $files) {
    $rel = $file.FullName.Substring($source.Path.Length + 1)
    $dest = Join-Path $content "panorama\$rel"
    New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
    Copy-Item $file.FullName $dest -Force

    # Continue here: in Windows PowerShell 5.1 a stderr line would stop the whole script before the FAIL report
    $out = & { $ErrorActionPreference = 'Continue'; & $compiler -f -i $dest 2>&1 } | ForEach-Object { "$_" }
    $compiled = Join-Path $game "panorama\$($rel)_c"
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $compiled)) {
        $failed++
        Write-Host "FAIL $rel" -ForegroundColor Red
        $out | Where-Object { $_ -match 'error|warn|fail' } | ForEach-Object { Write-Host "     $_" }
        continue
    }
    Write-Host "ok   $rel"

    $shipped = Join-Path $repoClient "panorama\$($rel)_c"
    New-Item -ItemType Directory -Force (Split-Path $shipped) | Out-Null
    Copy-Item $compiled $shipped -Force

    if (-not $SkipClient) {
        $copy = Join-Path $client "panorama\$($rel)_c"
        New-Item -ItemType Directory -Force (Split-Path $copy) | Out-Null
        Copy-Item $compiled $copy -Force
    }
}

if ($failed -gt 0) { throw "$failed file(s) failed to compile" }
Write-Host "Compiled into $game"
