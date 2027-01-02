[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

function Get-MarkdownWithoutCode {
    param([string]$FilePath)

    (Get-Content $FilePath -Raw) -replace '(?ms)^\s*(`{3,}|~{3,}).*?^\s*\1[^\n]*$', ''
}

# Heading anchors the way GitHub generates them
function Get-MarkdownAnchors {
    param([string]$FilePath)

    $anchors = @{}

    foreach ($match in [regex]::Matches((Get-MarkdownWithoutCode $FilePath), '(?m)^#{1,6}\s+(.+?)\s*$')) {
        $heading = $match.Groups[1].Value -replace '\[([^\]]*)\]\([^)]*\)', '$1'
        $anchor = ($heading.ToLowerInvariant() -replace '[^\p{L}\p{Nd}_\- ]', '') -replace ' ', '-'

        $uniqueAnchor = $anchor
        for ($counter = 1; $anchors.ContainsKey($uniqueAnchor); $counter++) {
            $uniqueAnchor = "$anchor-$counter"
        }
        $anchors[$uniqueAnchor] = $true
    }

    return $anchors.Keys
}

# Find the repository root
$root = $PSScriptRoot
while ($root -and -not (Test-Path (Join-Path $root "TechHub.slnx"))) {
    $root = Split-Path $root -Parent
}

if (-not $root) {
    throw "Could not find repository root (TechHub.slnx)"
}

Write-Host "Documentation Review" -ForegroundColor Cyan
Write-Host "====================`n" -ForegroundColor Cyan

# Site content and test fixtures are data, not documentation
$excluded = '(^|/)(collections|Fixtures|TestCollections|Resources)/|^\.github/skills/.*/templates/'
$docs = @(git -C $root ls-files --cached --others --exclude-standard -- '*.md' |
        Where-Object { $_ -notmatch $excluded -and (Test-Path (Join-Path $root $_)) })

if ($LASTEXITCODE -ne 0 -or $docs.Count -eq 0) {
    throw "Could not list the documentation files with git"
}

Write-Host "Documentation files: $($docs.Count)" -ForegroundColor Cyan

Write-Host "`n📎 Checking for Broken Links:" -ForegroundColor Cyan
$brokenLinks = @()

foreach ($doc in $docs) {
    $docPath = Join-Path $root $doc
    $content = (Get-MarkdownWithoutCode $docPath) -replace '`[^`\n]*`', ''

    foreach ($match in [regex]::Matches($content, '\[([^\]]*)\]\(([^)\s]+)(?:\s+(?:"[^"]*"|''[^'']*''))?\s*\)')) {
        $linkText = $match.Groups[1].Value
        $linkPath = $match.Groups[2].Value

        # Skip external and site-absolute links
        if ($linkPath -match '^([a-z][a-z0-9+.-]*:|/)') {
            continue
        }

        $target, $anchor = $linkPath -split '#', 2
        $targetPath = if ($target) {
            [System.IO.Path]::GetFullPath((Join-Path (Split-Path $docPath -Parent) $target))
        }
        else {
            $docPath
        }

        if (-not (Test-Path $targetPath)) {
            $brokenLinks += "$doc`: [$linkText]($linkPath) → file not found"
        }
        elseif ($anchor -and $targetPath -like '*.md' -and @(Get-MarkdownAnchors $targetPath) -notcontains $anchor) {
            $brokenLinks += "$doc`: [$linkText]($linkPath) → anchor not found"
        }
    }
}

if ($brokenLinks.Count -gt 0) {
    Write-Host "  Found $($brokenLinks.Count) broken link(s):" -ForegroundColor Yellow
    $brokenLinks | ForEach-Object { Write-Host "    ❌ $_" -ForegroundColor Red }
}
else {
    Write-Host "  ✓ All internal links appear valid" -ForegroundColor Green
}

# Check for missing AGENTS.md in code directories
Write-Host "`n📁 Checking for Missing AGENTS.md:" -ForegroundColor Cyan
$missingAgents = @()

$codeDirs = @(
    "src",
    "src/TechHub.Api",
    "src/TechHub.Web",
    "src/TechHub.Core",
    "src/TechHub.Infrastructure",
    "tests",
    "tests/TechHub.Api.Tests",
    "tests/TechHub.Web.Tests",
    "tests/TechHub.Core.Tests",
    "tests/TechHub.Infrastructure.Tests",
    "tests/TechHub.E2E.Tests",
    "tests/powershell",
    "scripts",
    "docs"
)

foreach ($dir in $codeDirs) {
    $dirPath = Join-Path $root $dir
    $agentsPath = Join-Path $dirPath "AGENTS.md"

    if ((Test-Path $dirPath) -and -not (Test-Path $agentsPath)) {
        $missingAgents += $dir
    }
}

if ($missingAgents.Count -gt 0) {
    Write-Host "  Found $($missingAgents.Count) director(ies) missing AGENTS.md:" -ForegroundColor Yellow
    $missingAgents | ForEach-Object {
        Write-Host "    ❌ $_/AGENTS.md" -ForegroundColor Red
    }
}
else {
    Write-Host "  ✓ All code directories have AGENTS.md" -ForegroundColor Green
}

Write-Host "`nLinks only prove that targets exist. Compare what the documentation says with the code in Step 6b." -ForegroundColor Gray

exit 0
