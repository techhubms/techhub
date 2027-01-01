#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Deploys TechHub Azure infrastructure (Phase 1 only).

.DESCRIPTION
    Deploys base platform infrastructure using Bicep templates: networking, identity, Key Vault,
    PostgreSQL, Azure AI Foundry, Azure Communication Services, monitoring, and governance.

    Does NOT deploy the API/Web App Service sites — use Deploy-Applications.ps1 for that.

    Can be run locally or from GitHub Actions workflows.

.PARAMETER Mode
    Deployment mode: validate (syntax check), whatif (preview changes), or deploy (apply changes).
    Defaults to 'whatif' for safety.

.PARAMETER Location
    Azure region for deployment metadata. Defaults to 'swedencentral'.

.EXAMPLE
    ./scripts/Deploy-Infrastructure.ps1 -Mode whatif
    Preview what changes would be made to production infrastructure.

.EXAMPLE
    ./scripts/Deploy-Infrastructure.ps1 -Mode deploy
    Deploy production infrastructure.

.EXAMPLE
    ./scripts/Deploy-Infrastructure.ps1 -Mode validate
    Validate the production Bicep template without making any changes.
#>

param(
    [Parameter(Mandatory = $false)]
    [ValidateSet('validate', 'whatif', 'deploy')]
    [string]$Mode = 'whatif',

    [Parameter(Mandatory = $false)]
    [string]$Location = 'swedencentral',

    [Parameter(Mandatory = $false)]
    [switch]$LinkEmailDomain
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

# ============================================================================
# CONFIGURATION
# ============================================================================

# Resolve workspace root (support running from scripts/ or repo root)
$workspaceRoot = if (Test-Path (Join-Path $PSScriptRoot "../infra")) {
    (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
} else {
    $PSScriptRoot
}

$infraTemplateFile = Join-Path $workspaceRoot "infra/infrastructure.bicep"
$infraParamsFile   = Join-Path $workspaceRoot "infra/parameters/prod-infrastructure.bicepparam"
$resourceGroup     = "rg-techhub-prod"

# ============================================================================
# HELPERS
# ============================================================================

function Write-Step {
    param([string]$Message)
    Write-Host ""
    Write-Host "=> $Message" -ForegroundColor Cyan
}

function Write-Ok {
    param([string]$Message)
    Write-Host "   [OK] $Message" -ForegroundColor Green
}

function Write-Warn {
    param([string]$Message)
    Write-Host "   [WARN] $Message" -ForegroundColor Yellow
}

function Write-Fail {
    param([string]$Message)
    Write-Host "   [FAIL] $Message" -ForegroundColor Red
}

function Write-Detail {
    param([string]$Message)
    Write-Host "   $Message" -ForegroundColor Gray
}

function Invoke-InfrastructureDeployment {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [ValidateSet('Test-AzDeployment', 'New-AzDeployment')]
        [string]$Command,

        [Parameter(Mandatory)]
        [hashtable]$Arguments,

        [Parameter()]
        [string]$ParameterContent
    )
    $temporaryDirectory = Join-Path $workspaceRoot '.tmp'
    New-Item -ItemType Directory -Path $temporaryDirectory -Force | Out-Null
    $temporaryFile = Join-Path $temporaryDirectory "infra-parameters-$([guid]::NewGuid().ToString('N')).bicepparam"
    $content = if ($PSBoundParameters.ContainsKey('ParameterContent')) { $ParameterContent } else {
        Get-Content $Arguments.TemplateParameterFile -Raw
    }
    $usingPattern = "(?m)^[ `t]*using[ `t]+'[^']+'[ `t]*`r?$"
    if ($content -notmatch $usingPattern) { throw 'Expected a local Bicep template reference in the infrastructure parameter file.' }
    $templatePath = [System.IO.Path]::GetRelativePath($temporaryDirectory, $Arguments.TemplateFile).Replace('\', '/')
    $content = $content -replace $usingPattern, "using '$templatePath'"
    try {
        Set-Content -LiteralPath $temporaryFile -Value $content
        $effectiveArguments = $Arguments.Clone()
        $effectiveArguments.TemplateParameterFile = $temporaryFile
        & $Command @effectiveArguments
    }
    finally {
        if (Test-Path -LiteralPath $temporaryFile) { Remove-Item -LiteralPath $temporaryFile -Force }
    }
}

function Write-DeploymentFailureDetails {
    param([string]$DeploymentName)
    # The top-level error only says "at least one resource deployment operation failed" —
    # it does not name the resource. List the operations so the actual failing resource
    # and its provider-reported message are visible in the logs, instead of only the
    # generic aggregate error (which can be a misleading/unhelpful message like
    # "Value cannot be null. Parameter name: format" for some resource types).
    try {
        Write-Detail "Listing deployment operations for '$DeploymentName' to find the failing resource(s):"
        $operations = Get-AzDeploymentOperation -DeploymentName $DeploymentName -ErrorAction Stop |
            Where-Object { $_.ProvisioningState -eq 'Failed' }
        foreach ($operation in $operations) {
            # TargetResource is a plain resource ID string in current Az versions, not an object.
            $target = [string]$operation.TargetResource
            Write-Fail "Resource: $target"
            Write-Detail "StatusCode: $($operation.StatusCode)"
            Write-Detail "StatusMessage: $($operation.StatusMessage | ConvertTo-Json -Depth 10 -Compress)"

            # Module deployments are nested resource-group deployments; drill into them for the real failing resource.
            if ($target -match '/resourceGroups/(?<rg>[^/]+)/providers/Microsoft\.Resources/deployments/(?<name>[^/]+)$') {
                Get-AzResourceGroupDeploymentOperation -ResourceGroupName $Matches['rg'] -DeploymentName $Matches['name'] -ErrorAction Stop |
                    Where-Object { $_.ProvisioningState -eq 'Failed' } |
                    ForEach-Object {
                        Write-Fail "  Nested resource: $([string]$_.TargetResource)"
                        Write-Detail "  StatusCode: $($_.StatusCode)"
                        Write-Detail "  StatusMessage: $($_.StatusMessage | ConvertTo-Json -Depth 10 -Compress)"
                    }
            }
        }
    } catch {
        Write-Warn "Could not list deployment operations for '$DeploymentName': $_"
    }
}

# ============================================================================
# BANNER
# ============================================================================

Write-Host ""
Write-Host "===============================================================" -ForegroundColor DarkCyan
Write-Host "  TechHub Infrastructure Deployment (Phase 1)" -ForegroundColor White
Write-Host "  Resource Group : $resourceGroup" -ForegroundColor Gray
Write-Host "  Mode           : $Mode" -ForegroundColor Gray
Write-Host "  Location       : $Location" -ForegroundColor Gray
Write-Host "  Template       : infra/infrastructure.bicep" -ForegroundColor Gray
Write-Host "===============================================================" -ForegroundColor DarkCyan

# ============================================================================
# PRE-FLIGHT CHECKS
# ============================================================================

Write-Step "Validating prerequisites"

# Check Azure PowerShell login
$context = Get-AzContext -ErrorAction SilentlyContinue
if (-not $context) {
    Write-Fail "Not logged in to Azure PowerShell. Run 'Connect-AzAccount' first."
    exit 1
}
Write-Ok "Azure PowerShell authenticated (subscription: $($context.Subscription.Name))"

# Secret sync uses Azure CLI, which selects its subscription independently.
if ($Mode -eq 'deploy') {
    $cliAccountJson = az account show -o json
    if ($LASTEXITCODE -ne 0) {
        Write-Fail "Not logged in to Azure CLI. Run 'az login' first."
        exit 1
    }
    $cliAccount = $cliAccountJson | ConvertFrom-Json
    if ($cliAccount.id -ine $context.Subscription.Id -or $cliAccount.tenantId -ine $context.Tenant.Id) {
        Write-Fail "Azure CLI and Azure PowerShell target a different tenant or subscription."
        Write-Detail "Run: az account set --subscription $($context.Subscription.Id)"
        exit 1
    }
    Write-Ok "Azure CLI targets the same subscription"
}

# Check template files exist
foreach ($f in @($infraTemplateFile, $infraParamsFile)) {
    if (-not (Test-Path $f)) {
        Write-Fail "File not found: $f"
        exit 1
    }
}
Write-Ok "Template files found"

# ADMIN_IP_ADDRESSES — required for PostgreSQL, Key Vault, and AI Foundry firewall rules.
# If not set, reads from the ADMIN_IP_ADDRESSES GitHub Actions variable.
if (-not $env:ADMIN_IP_ADDRESSES) {
    try {
        $ghIps = (gh variable get ADMIN_IP_ADDRESSES --repo techhubms/techhub 2>$null)
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($ghIps)) {
            $env:ADMIN_IP_ADDRESSES = $ghIps.Trim()
            Write-Ok "ADMIN_IP_ADDRESSES read from GitHub variable: $($env:ADMIN_IP_ADDRESSES)"
        }
    } catch {}
}

if (-not $env:ADMIN_IP_ADDRESSES) {
    if ($Mode -eq 'deploy') {
        Write-Fail "ADMIN_IP_ADDRESSES is not set and could not be read from GitHub variable."
        Write-Detail "Set it with: `$env:ADMIN_IP_ADDRESSES = '<ip1>,<ip2>'"
        exit 1
    }
    $env:ADMIN_IP_ADDRESSES = "0.0.0.0"
    Write-Warn "ADMIN_IP_ADDRESSES not set — using placeholder (acceptable for $Mode mode)"
}
else {
    Write-Ok "ADMIN_IP_ADDRESSES is set: $($env:ADMIN_IP_ADDRESSES)"
}

# POSTGRES_ADMIN_PASSWORD — required for production.
# If not set, reads from Key Vault secret 'techhub-prod-postgres-admin-password'.
if (-not $env:POSTGRES_ADMIN_PASSWORD) {
    Write-Detail "POSTGRES_ADMIN_PASSWORD not set — trying Key Vault..."
    try {
        $kvPassword = (az keyvault secret show `
            --vault-name kv-techhub-prod `
            --name techhub-prod-postgres-admin-password `
            --query value -o tsv 2>$null)
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($kvPassword)) {
            $env:POSTGRES_ADMIN_PASSWORD = $kvPassword
            Write-Ok "POSTGRES_ADMIN_PASSWORD read from Key Vault"
        }
    } catch {}
}

if (-not $env:POSTGRES_ADMIN_PASSWORD) {
    Write-Fail "POSTGRES_ADMIN_PASSWORD is not set and could not be read from Key Vault."
    Write-Detail "Set it with: `$env:POSTGRES_ADMIN_PASSWORD = '<password>'"
    Write-Detail "Or ensure kv-techhub-prod is accessible and contains 'techhub-prod-postgres-admin-password'."
    exit 1
}
else {
    Write-Ok "POSTGRES_ADMIN_PASSWORD is set"
}

# ============================================================================
# DEPLOYMENT
# ============================================================================

$deploymentName = "techhub-prod-infra-$(Get-Date -Format 'yyyyMMdd-HHmmss')"

# Step 1: Validate
if ($Mode -in @('validate', 'whatif', 'deploy')) {
    Write-Step "Validating Bicep template"

    $validationErrors = Invoke-InfrastructureDeployment -Command 'Test-AzDeployment' -Arguments @{
        Location = $Location
        TemplateFile = $infraTemplateFile
        TemplateParameterFile = $infraParamsFile
        SkipTemplateParameterPrompt = $true
    }
    if ($validationErrors) {
        $validationErrors | ForEach-Object { Write-Fail $_.Message }
        Write-Fail "Infrastructure template validation failed"
        exit 1
    }
    Write-Ok "Infrastructure template validation passed"
}

# Step 2: What-If
if ($Mode -eq 'whatif') {
    Write-Step "Running What-If: infrastructure"
    try {
        Invoke-InfrastructureDeployment -Command 'New-AzDeployment' -Arguments @{
            Location = $Location
            TemplateFile = $infraTemplateFile
            TemplateParameterFile = $infraParamsFile
            SkipTemplateParameterPrompt = $true
            WhatIf = $true
        }
    } catch {
        Write-Fail "What-If failed: $_"
        exit 1
    }
    Write-Ok "Infrastructure What-If completed"
}

# Step 3: Deploy
if ($Mode -eq 'deploy') {
    Write-Step "Deploying base infrastructure"

    $savedVerbose = $VerbosePreference
    $VerbosePreference = 'Continue'
    try {
        $paramsContent = Get-Content $infraParamsFile -Raw

        if ($LinkEmailDomain) {
            Write-Warn "LinkEmailDomain is set — domain will be linked to ACS. Only use this after DNS verification."
            $paramsContent = $paramsContent -replace 'param linkEmailDomain = (?:false|true)', 'param linkEmailDomain = true'
        }

        # Every PUT of the ACS email domain resets its DNS verification to NotStarted, which then makes
        # linking it to the Communication Service fail (DomainValidationError). Only create it once.
        $emailDomain = Get-AzResource -ResourceGroupName $resourceGroup `
            -ResourceType 'Microsoft.Communication/emailServices/domains' `
            -ResourceName 'eml-techhub-prod/mail.hub.ms' -ErrorAction SilentlyContinue
        if ($emailDomain) {
            Write-Detail "Email domain mail.hub.ms already exists — not re-deploying it (a PUT would reset its DNS verification)"
            $paramsContent += "`nparam createEmailDomain = false`n"
        }

        $deployParams = @{
            Name = $deploymentName
            Location = $Location
            TemplateFile = $infraTemplateFile
            TemplateParameterFile = $infraParamsFile
            SkipTemplateParameterPrompt = $true
        }
        Invoke-InfrastructureDeployment -Command 'New-AzDeployment' -Arguments $deployParams -ParameterContent $paramsContent -OutVariable infraResult | Out-Null
    } catch {
        # New-AzDeployment polls the ARM operation for the whole (long-running) deployment
        # duration; a transient network blip during that polling throws this generic HttpClient
        # error even though the deployment itself is often still running, or already finished,
        # in Azure. Reattach by polling the existing deployment by name instead of treating a
        # dropped connection as a hard failure.
        if ($_.Exception.Message -notmatch 'error occurred while sending the request') {
            Write-Fail "Infrastructure deployment failed: $_"
            Write-DeploymentFailureDetails -DeploymentName $deploymentName
            exit 1
        }

        Write-Warn "Lost connection while polling deployment status — reattaching to '$deploymentName'"
        $deployment = $null
        $maxReattachAttempts = 80
        for ($attempt = 1; $attempt -le $maxReattachAttempts; $attempt++) {
            Start-Sleep -Seconds 15
            try {
                $deployment = Get-AzDeployment -Name $deploymentName -ErrorAction Stop
                if ($deployment.ProvisioningState -in @('Succeeded', 'Failed', 'Canceled')) {
                    break
                }
            } catch {
                Write-Warn "Reattach check failed (attempt $attempt/$maxReattachAttempts): $_"
            }
        }

        if (-not $deployment -or $deployment.ProvisioningState -ne 'Succeeded') {
            $state = if ($deployment) { $deployment.ProvisioningState } else { 'unknown (could not reattach)' }
            Write-Fail "Infrastructure deployment failed: $state"
            Write-DeploymentFailureDetails -DeploymentName $deploymentName
            exit 1
        }

        Write-Ok "Reattached — deployment '$deploymentName' completed successfully"
        # OutVariable stays empty when New-AzDeployment threw; use the reattached deployment's outputs.
        $infraResult = @($deployment)
    } finally {
        $VerbosePreference = $savedVerbose
    }
    Write-Ok "Base infrastructure deployed successfully"

    # Store the ACS endpoint in Key Vault so Deploy-Applications.ps1 can reference it
    # without needing to read infrastructure deployment outputs.
    $acsEndpoint = $infraResult[0].Outputs["acsEndpoint"].Value
    Write-Detail "ACS Endpoint: $acsEndpoint"
    $env:NEWSLETTER_ACS_ENDPOINT = $acsEndpoint

    # Sync secrets now that the Key Vault exists.
    Write-Step "Syncing application secrets to Key Vault"
    $syncScript = Join-Path $PSScriptRoot 'Sync-KeyVaultSecrets.ps1'
    try {
        & $syncScript
    } catch {
        Write-Fail "Secret sync failed: $_"
        exit 1
    }
    Write-Ok "Secrets synced"
}

# ============================================================================
# SUMMARY
# ============================================================================

Write-Host ""
Write-Host "===============================================================" -ForegroundColor DarkCyan
Write-Host "  Infrastructure $($Mode.ToUpper()) Complete" -ForegroundColor Green
Write-Host "  Resource Group  : $resourceGroup" -ForegroundColor Gray
Write-Host "  Deployment      : $deploymentName" -ForegroundColor Gray
Write-Host "===============================================================" -ForegroundColor DarkCyan
Write-Host ""
