#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Deletes old container image versions from ghcr.io.

.DESCRIPTION
    Keeps, per package, the newest tagged images, every version created recently and the
    untagged manifests that the kept images consist of. Deletes everything else.

    An image can be a list of manifests that ghcr.io shows as separate, untagged versions.
    Deleting one of those breaks pulling the image, so each kept image is read from the
    registry first. Needs the GitHub CLI with package read and delete rights, and
    `docker login ghcr.io`.

.PARAMETER Organization
    GitHub organization that owns the packages.

.PARAMETER PackageName
    Container packages to clean up.

.PARAMETER KeepCount
    Number of newest tagged images to keep.

.PARAMETER KeepHours
    Everything created within this many hours is kept, because a deploy can start long after
    its image was built.

.EXAMPLE
    ./scripts/Remove-OldContainerImages.ps1 -WhatIf
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter()]
    [string]$Organization = 'techhubms',

    [Parameter()]
    [string[]]$PackageName = @('techhub-api', 'techhub-web'),

    [Parameter()]
    [ValidateRange(1, 1000)]
    [int]$KeepCount = 5,

    [Parameter()]
    [ValidateRange(0, 8760)]
    [int]$KeepHours = 24
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$cutoff = (Get-Date).ToUniversalTime().AddHours(-$KeepHours)
$failed = 0

foreach ($package in $PackageName) {
    $path = "/orgs/$Organization/packages/container/$package/versions"
    # Without --paginate only the newest 100 versions are seen and older ones stay forever.
    $lines = gh api --paginate "$($path)?per_page=100" --jq '.[]'
    if ($LASTEXITCODE -ne 0) { throw "Could not list the versions of $package." }
    $versions = @($lines | ForEach-Object { $_ | ConvertFrom-Json })

    $tagged = @($versions |
        Where-Object { @($_.metadata.container.tags).Count -gt 0 } |
        Sort-Object { ([datetime]$_.created_at).ToUniversalTime() } -Descending)
    # Recent untagged versions are read too: they can reuse manifests older than the cutoff.
    $keptVersions = @($tagged | Select-Object -First $KeepCount) +
        @($versions | Where-Object { ([datetime]$_.created_at).ToUniversalTime() -ge $cutoff })

    # A version's name is its manifest digest.
    $keptDigests = [System.Collections.Generic.HashSet[string]]::new()
    # A script block, because `ForEach-Object name` is skipped under -WhatIf.
    foreach ($digest in @($keptVersions | ForEach-Object { $_.name } | Sort-Object -Unique)) {
        [void]$keptDigests.Add($digest)
        $raw = docker buildx imagetools inspect --raw "ghcr.io/$Organization/$($package)@$digest"
        if ($LASTEXITCODE -ne 0) { throw "Could not read image $digest of $package, so nothing was deleted from it." }
        $manifest = ($raw -join "`n") | ConvertFrom-Json
        if ($manifest.PSObject.Properties['manifests']) {
            foreach ($child in $manifest.manifests) { [void]$keptDigests.Add($child.digest) }
        }
    }

    $obsolete = @($versions | Where-Object {
            -not $keptDigests.Contains($_.name) -and ([datetime]$_.created_at).ToUniversalTime() -lt $cutoff
        })
    Write-Host "$($package): $($versions.Count) versions, deleting $($obsolete.Count)"

    foreach ($version in $obsolete) {
        $tags = @($version.metadata.container.tags) -join ', '
        $label = if ($tags) { $tags } else { 'untagged' }
        if ($PSCmdlet.ShouldProcess("$package $label ($($version.name))", 'Delete')) {
            gh api --method DELETE "$path/$($version.id)" --silent
            if ($LASTEXITCODE -ne 0) {
                Write-Warning "Could not delete $package version $($version.id) ($label)"
                $failed++
            }
            # GitHub rejects bursts of more than about 80 changes a minute.
            Start-Sleep -Milliseconds 750
        }
    }
}

if ($failed -gt 0) { throw "$failed version(s) could not be deleted. Run the script again." }
