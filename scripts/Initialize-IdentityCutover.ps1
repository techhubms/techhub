#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Prepares the production application identity cutover before merging the deployment PR.
.DESCRIPTION
    Checks Azure CLI and Azure PowerShell against the GitHub deployment configuration.
    Defaults to a Phase 1 what-if. Deploy mode performs guarded preview cleanup through
    Deploy-Infrastructure.ps1, repairs Web federation through Manage-EntraId.ps1, then
    independently verifies the trust before publishing the Web principal release gate.
    Existing credentials are read locally and restored after execution. No CI Graph
    permissions, cleanup attestation variables, application sites or PR merges are changed.
.PARAMETER Mode
    whatif previews Phase 1 only. deploy applies Phase 1, federation and the GitHub Web gate.
.PARAMETER ConfirmTenantInventory
    Attests that the operator independently confirmed access to every tenant subscription,
    checked references outside Resource Graph and froze preview identity attachments.
    Required in deploy mode while the preview identity exists.
.PARAMETER ConfirmGraphApplicationRead
    Attests tenant-wide Graph Application.Read.All or Application.ReadWrite.All for the
    Azure CLI account running cleanup. An owned-only listing is not sufficient evidence.
    Required in deploy mode while the preview identity exists.
.EXAMPLE
    ./scripts/Initialize-IdentityCutover.ps1
    Checks the deployment context and previews Phase 1 without changing production.
.EXAMPLE
    ./scripts/Initialize-IdentityCutover.ps1 -Mode deploy -ConfirmTenantInventory -ConfirmGraphApplicationRead
    After independent inventory confirmation, prompts before applying the cutover bootstrap.
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [Parameter(Mandatory = $false)]
    [ValidateSet('whatif', 'deploy')]
    [string]$Mode = 'whatif',

    [Parameter(Mandatory = $false)]
    [switch]$ConfirmTenantInventory,

    [Parameter(Mandatory = $false)]
    [switch]$ConfirmGraphApplicationRead
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = 'techhubms/techhub'
$group = 'rg-techhub-prod'
$workspaceRoot = Split-Path $PSScriptRoot -Parent
$temporaryRoot = $null
$savedEnvironment = @{}
foreach ($name in @('ADMIN_IP_ADDRESSES', 'POSTGRES_ADMIN_PASSWORD', 'NEWSLETTER_ACS_ENDPOINT', 'TECHHUB_PREVIEW_INVENTORY_CONFIRMED',
        'TECHHUB_GRAPH_APPLICATION_INVENTORY_CONFIRMED', 'TEMP', 'TMPDIR')) {
    $savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
}

function Invoke-CutoverCli {
    param([ValidateSet('az', 'gh')][string]$Tool, [string[]]$Arguments)
    $result = & $Tool @Arguments
    if ($LASTEXITCODE -ne 0) {
        $label = if ($Tool -eq 'az') { 'Azure CLI' } else { 'GitHub CLI' }
        $login = if ($Tool -eq 'az') { 'az login' } else { 'gh auth login' }
        throw "$label failed (exit $LASTEXITCODE): $Tool $($Arguments -join ' '). Check '$login' and the required permissions."
    }
    return ($result -join "`n")
}

function Get-CutoverGitHubVariable {
    param([string]$Name)
    $value = (Invoke-CutoverCli gh @('variable', 'get', $Name, '--repo', $repository)).Trim()
    if ([string]::IsNullOrWhiteSpace($value)) { throw "GitHub repository variable $Name is empty." }
    return $value
}

function Get-ProductionIdentitySetting {
    param([ValidateSet('azureAdTenantId', 'azureAdClientId')][string]$Name)
    $parameters = Get-Content (Join-Path $workspaceRoot 'infra/parameters/prod-applications.bicepparam') -Raw
    if ($parameters -notmatch "(?m)^\s*param\s+$Name\s*=\s*'(?<id>[^']+)'\s*$") {
        throw "Cannot read $Name from production application parameters."
    }
    return ([guid]$Matches['id']).ToString()
}

try {
    Write-Host 'Checking production deployment logins and configuration...' -ForegroundColor Cyan
    $tenantId = ([guid](Get-CutoverGitHubVariable 'AZURE_TENANT_ID')).ToString()
    $subscriptionId = ([guid](Get-CutoverGitHubVariable 'AZURE_SUBSCRIPTION_ID')).ToString()
    if ((Get-ProductionIdentitySetting 'azureAdTenantId') -ine $tenantId) {
        throw 'GitHub deployment tenant does not match the production application configuration.'
    }
    $clientId = Get-ProductionIdentitySetting 'azureAdClientId'
    $account = Invoke-CutoverCli az @('account', 'show', '-o', 'json') | ConvertFrom-Json
    if ($account.tenantId -ine $tenantId -or $account.id -ine $subscriptionId) {
        throw "Azure CLI targets a different tenant or subscription. Run 'az login --tenant $tenantId' and 'az account set --subscription $subscriptionId'."
    }
    $context = Get-AzContext -ErrorAction Stop
    if (-not $context -or $context.Tenant.Id -ine $tenantId -or $context.Subscription.Id -ine $subscriptionId) {
        throw "Azure PowerShell targets a different tenant or subscription. Run 'Connect-AzAccount -Tenant $tenantId -Subscription $subscriptionId'."
    }
    Write-Host "Both Azure logins target tenant $tenantId, subscription $subscriptionId."
    $subscriptions = @(Invoke-CutoverCli az @('account', 'list', '--all', '-o', 'json') | ConvertFrom-Json |
        Where-Object { $_.tenantId -ieq $tenantId })
    if ($subscriptions.Count -eq 0 -or $subscriptionId -notin @($subscriptions.id) -or
        @($subscriptions | Where-Object { $_.state -ne 'Enabled' }).Count -gt 0) {
        throw 'Cannot inventory the visible tenant subscriptions. Resolve missing or disabled subscription access first.'
    }
    Write-Host 'Visible tenant subscriptions (this does not prove complete tenant coverage):'
    foreach ($subscription in $subscriptions) { Write-Host "  $($subscription.id)" }
    $applications = @(Invoke-CutoverCli az @('ad', 'app', 'list', '--display-name', 'TechHub Production', '-o', 'json') | ConvertFrom-Json)
    if ($applications.Count -ne 1 -or $applications[0].displayName -cne 'TechHub Production' -or
        $applications[0].appId -ine $clientId) {
        throw 'Expected exactly one TechHub Production application matching the configured client ID. Resolve this before changing federation.'
    }
    $identities = @(Invoke-CutoverCli az @('identity', 'list', '--resource-group', $group, '-o', 'json') | ConvertFrom-Json)
    $preview = @($identities | Where-Object { $_.name -eq 'id-techhub-pr' })
    if ($preview.Count -gt 1) { throw 'Multiple preview identities found.' }
    if ($preview.Count -eq 1) {
        $previewPrincipal = ([guid]$preview[0].principalId).ToString()
        Write-Host "Preview principal to inventory: $previewPrincipal"
        Write-Host 'Before deploying, independently confirm ALL tenant subscriptions, non-ARG references and frozen identity attachments.'
        Write-Host 'Also verify tenant-wide Graph Application.Read.All or Application.ReadWrite.All for this Azure CLI account.'
        Write-Host 'An empty/owned-only listing does not establish either prerequisite.'
    }

    if (($Mode -eq 'deploy' -or $WhatIfPreference) -and
        -not $PSCmdlet.ShouldProcess("$group and $repository",
            'Deploy Phase 1, run guarded obsolete-resource cleanup, repair Web federation and publish its verified principal ID')) {
        Write-Host 'No production changes were made.'
        return
    }
    if ($Mode -eq 'deploy' -and $preview.Count -eq 1) {
        if (-not $ConfirmTenantInventory) {
            throw 'Complete the independent tenant inventory, freeze identity attachments and pass -ConfirmTenantInventory. Visible subscriptions alone are insufficient.'
        }
        if (-not $ConfirmGraphApplicationRead) {
            throw 'Verify tenant-wide Graph application-read permission for the cleanup account and pass -ConfirmGraphApplicationRead. Owned-only access is insufficient.'
        }
        $env:TECHHUB_PREVIEW_INVENTORY_CONFIRMED = $previewPrincipal
        $env:TECHHUB_GRAPH_APPLICATION_INVENTORY_CONFIRMED = $previewPrincipal
    }
    if ([string]::IsNullOrWhiteSpace($env:ADMIN_IP_ADDRESSES)) {
        $env:ADMIN_IP_ADDRESSES = Get-CutoverGitHubVariable 'ADMIN_IP_ADDRESSES'
    }
    if ([string]::IsNullOrWhiteSpace($env:POSTGRES_ADMIN_PASSWORD)) {
        Write-Host 'Reading the existing PostgreSQL admin password from Key Vault (value is not displayed).'
        $env:POSTGRES_ADMIN_PASSWORD = Invoke-CutoverCli az @('keyvault', 'secret', 'show',
            '--vault-name', 'kv-techhub-prod', '--name', 'techhub-prod-postgres-admin-password', '--query', 'value', '-o', 'tsv')
        if ([string]::IsNullOrWhiteSpace($env:POSTGRES_ADMIN_PASSWORD)) {
            throw 'Key Vault returned an empty POSTGRES_ADMIN_PASSWORD. No placeholder or new password will be used.'
        }
    }
    $temporaryRoot = Join-Path $workspaceRoot ".tmp/identity-cutover-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $temporaryRoot -Force | Out-Null
    $env:TEMP = $temporaryRoot
    $env:TMPDIR = $temporaryRoot
    Write-Host "Running Phase 1 in $Mode mode..." -ForegroundColor Cyan
    $global:LASTEXITCODE = 0
    & (Join-Path $PSScriptRoot 'Deploy-Infrastructure.ps1') -Mode $Mode
    if ($LASTEXITCODE -ne 0) { throw 'Phase 1 failed. Some infrastructure changes may already have applied; resolve the reported error and rerun.' }
    if ($Mode -eq 'whatif') {
        Write-Host 'Preview complete. No federation or GitHub variables were changed.' -ForegroundColor Green
        Write-Host 'After reviewing the diff and independently verifying the prerequisites, rerun with -Mode deploy -ConfirmTenantInventory -ConfirmGraphApplicationRead.'
        return
    }

    $identities = @(Invoke-CutoverCli az @('identity', 'list', '--resource-group', $group, '-o', 'json') | ConvertFrom-Json)
    if (@($identities | Where-Object { $_.name -eq 'id-techhub-pr' }).Count -gt 0) {
        throw 'Preview identity still exists after Phase 1. Resolve cleanup before proceeding.'
    }
    $web = @($identities | Where-Object { $_.name -eq 'id-techhub-web-prod' })
    if ($web.Count -ne 1) { throw 'Expected exactly one Web identity after Phase 1.' }
    $webPrincipal = ([guid]$web[0].principalId).ToString()
    Write-Host 'Creating or repairing production Web federation...' -ForegroundColor Cyan
    $global:LASTEXITCODE = 0
    & (Join-Path $PSScriptRoot 'Manage-EntraId.ps1') -Environment production
    if ($LASTEXITCODE -ne 0) { throw 'Production federation setup failed. No Web release gate was published.' }
    $credentials = @(Invoke-CutoverCli az @('ad', 'app', 'federated-credential', 'list', '--id', $clientId, '-o', 'json') | ConvertFrom-Json)
    $trust = @($credentials | Where-Object { $_.name -ceq 'techhub-web-identity-v2' })
    if ($trust.Count -ne 1 -or $trust[0].issuer -cne "https://login.microsoftonline.com/$tenantId/v2.0" -or
        $trust[0].subject -cne $webPrincipal -or @($trust[0].audiences).Count -ne 1 -or
        $trust[0].audiences[0] -cne 'api://AzureADTokenExchange') {
        throw 'Web federation verification failed (name, issuer, subject or audience). No Web release gate was published.'
    }
    Write-Host "Verified Web federation for principal $webPrincipal."
    Invoke-CutoverCli gh @('variable', 'set', 'TECHHUB_WEB_FEDERATED_PRINCIPAL_ID', '--repo', $repository, '--body', $webPrincipal)
    Write-Host 'Identity cutover bootstrap completed.' -ForegroundColor Green
    Write-Host 'Wait for PR CI to pass before merging. The merge triggers production CD; verify its deployment and E2E tests before proceeding to the network PR.'
    Write-Host 'Do not grant CI broad Graph permissions or set repository cleanup attestations: the preview identity is already absent.'
}
catch {
    Write-Host "Identity cutover bootstrap failed: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host 'Do not merge the deployment PR until the bootstrap succeeds. Correct the reported prerequisite or failure, then rerun.'
    exit 1
}
finally {
    foreach ($name in $savedEnvironment.Keys) { [Environment]::SetEnvironmentVariable($name, $savedEnvironment[$name]) }
    if ($temporaryRoot -and (Test-Path -LiteralPath $temporaryRoot)) {
        Remove-Item -LiteralPath $temporaryRoot -Recurse -Force
    }
}
