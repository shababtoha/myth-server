# Copy the headless rules slice from a myth checkout into vendor/godwoven.
# Usage: .\scripts\sync-rules.ps1 [-Myth "E:\Godwoven"]
param(
    [string]$Myth = $(if ($env:MYTH_ROOT) { $env:MYTH_ROOT } elseif (Test-Path "E:\Godwoven\Assets\Godwoven\Runtime") { "E:\Godwoven" } else { "" })
)
$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
if (-not $Myth -or -not (Test-Path (Join-Path $Myth "Assets\Godwoven\Runtime"))) {
    throw "Myth checkout not found. Pass -Myth `"E:\Godwoven`"."
}
$Csproj = Join-Path $Myth "tests\Godwoven.Rules.Tests\Godwoven.Rules.Tests.csproj"
$Stubs = Join-Path $Myth "tests\Godwoven.Rules.Tests\Stubs"
if (-not (Test-Path $Csproj) -or -not (Test-Path $Stubs)) {
    throw "Expected the client's rules test project at $Csproj."
}
$patterns = @()
foreach ($line in Get-Content $Csproj) {
    if ($line -match 'Compile Remove="[^"]*Runtime/([^"]+)"') { $patterns += $Matches[1] }
}
$dest = Join-Path $Root "vendor\godwoven\Runtime"
$stubDest = Join-Path $Root "vendor\godwoven\Stubs"
New-Item -ItemType Directory -Force -Path $dest, $stubDest | Out-Null
Get-ChildItem $dest -Filter *.cs | Remove-Item
$copied = 0
Get-ChildItem (Join-Path $Myth "Assets\Godwoven\Runtime") -Filter *.cs | Sort-Object Name | ForEach-Object {
    $skip = $false
    foreach ($pattern in $patterns) {
        if ($_.Name -like $pattern) { $skip = $true; break }
    }
    if (-not $skip) {
        Copy-Item $_.FullName (Join-Path $dest $_.Name)
        $copied++
    }
}
Get-ChildItem $stubDest -Filter *.cs | Remove-Item
Copy-Item (Join-Path $Stubs "*.cs") $stubDest
Copy-Item (Join-Path $Myth "Assets\Godwoven\Scripts\UI\Battle\BattleCardCatalog.cs") (Join-Path $Root "vendor\godwoven\BattleCardCatalog.cs")
$content = Join-Path $Root "vendor\godwoven\content\Assets\Godwoven"
if (Test-Path (Join-Path $Root "vendor\godwoven\content")) {
    Remove-Item (Join-Path $Root "vendor\godwoven\content") -Recurse -Force
}
$battleDest = Join-Path $content "Resources\Battle"
$cardsDest = Join-Path $content "Cards"
New-Item -ItemType Directory -Force -Path $battleDest, $cardsDest | Out-Null
Copy-Item (Join-Path $Myth "Assets\Godwoven\Resources\Battle\BattleCardCatalog.asset") $battleDest
$catalogMeta = Join-Path $Myth "Assets\Godwoven\Resources\Battle\BattleCardCatalog.asset.meta"
if (Test-Path $catalogMeta) { Copy-Item $catalogMeta $battleDest }
Get-ChildItem (Join-Path $Myth "Assets\Godwoven\Cards") -Recurse -File | Where-Object {
    $_.Name -like "*.asset" -or $_.Name -like "*.asset.meta"
} | ForEach-Object {
    $rel = $_.FullName.Substring((Join-Path $Myth "Assets\Godwoven\Cards").Length).TrimStart('\', '/')
    $target = Join-Path $cardsDest $rel
    New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
    Copy-Item $_.FullName $target
}
$commit = (git -C $Myth rev-parse HEAD).Trim()
$branch = (git -C $Myth rev-parse --abbrev-ref HEAD).Trim()
@(
    "repository=https://github.com/shababtoha/myth"
    "branch=$branch"
    "commit=$commit"
) | Set-Content (Join-Path $Root "vendor\godwoven\PIN") -Encoding ascii
$cards = (Get-ChildItem $cardsDest -Recurse -Filter *.asset).Count
Write-Host "Vendored $copied rules files and $cards card assets from $commit ($branch)."
