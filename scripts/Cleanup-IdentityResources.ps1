#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Removes explicitly identified obsolete identity assignments and resources after deployment.
.PARAMETER Phase
    Infrastructure removes the preview identity, its vault grant, the orphan NSG, and the old
    ACS grant. Applications removes the API's vault-wide grant after checking secret-scoped grants.
#>
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Infrastructure', 'Applications')]
    [string]$Phase
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Invoke-AzJson {
    param([string[]]$Arguments)
    $result = az @Arguments -o json
    if ($LASTEXITCODE -ne 0) { throw "Azure CLI failed: az $($Arguments -join ' ')" }
    if ([string]::IsNullOrWhiteSpace(($result -join ''))) { throw 'Azure CLI returned empty JSON' }
    return ($result | ConvertFrom-Json)
}

function Remove-Assignment {
    param($Assignment)
    az role assignment delete --ids $Assignment.id
    if ($LASTEXITCODE -ne 0) { throw "Failed to remove role assignment $($Assignment.id)" }
}

function Get-Assignments {
    param([string]$PrincipalId, [string]$Scope)
    return @(Invoke-AzJson @('role', 'assignment', 'list', '--assignee-object-id', $PrincipalId, '--scope', $Scope, '--fill-principal-name', 'false', '--fill-role-definition-name', 'false'))
}

$group = 'rg-techhub-prod'
$secretsRole = '4633458b-17de-408a-b874-0445c86b69e6'
$contributorRole = 'b24988ac-6180-42a0-ab88-20f7382dd24c'
$identities = @(Invoke-AzJson @('identity', 'list', '--resource-group', $group))
$api = @($identities | Where-Object { $_.name -eq 'id-techhub-prod' })
if ($api.Count -ne 1) { throw 'Expected exactly one API identity' }
$vault = Invoke-AzJson @('keyvault', 'show', '--name', 'kv-techhub-prod', '--resource-group', $group)
$vaultId = $vault.id

if ($Phase -eq 'Infrastructure') {
    $preview = @($identities | Where-Object { $_.name -eq 'id-techhub-pr' })
    if ($preview.Count -gt 1) { throw 'Multiple preview identities found' }
    if ($preview.Count -eq 1) {
        $previewAssignments = @(Get-Assignments $preview[0].principalId $vaultId)
        foreach ($assignment in $previewAssignments) {
            if ($assignment.scope -ieq $vaultId -and $assignment.roleDefinitionId -imatch "/$secretsRole$") {
                Remove-Assignment $assignment
            }
        }
        az identity delete --ids $preview[0].id
        if ($LASTEXITCODE -ne 0) { throw 'Failed to remove preview identity' }
    }

    $nsgs = @(Invoke-AzJson @('network', 'nsg', 'list', '--resource-group', $group))
    $orphan = @($nsgs | Where-Object { $_.name -eq 'nsg-snet-private-endpoints' })
    if ($orphan.Count -gt 1) { throw 'Multiple matching NSGs found' }
    if ($orphan.Count -eq 1) {
        $nsg = $orphan[0]
        if (@($nsg.subnets | Where-Object { $_ }).Count -eq 0 -and
            @($nsg.networkInterfaces | Where-Object { $_ }).Count -eq 0) {
            az network nsg delete --ids $nsg.id
            if ($LASTEXITCODE -ne 0) { throw 'Failed to remove orphan NSG' }
        } else {
            Write-Host 'Keeping associated NSG nsg-snet-private-endpoints'
        }
    }

    $services = @(Invoke-AzJson @('resource', 'list', '--resource-group', $group, '--resource-type', 'Microsoft.Communication/communicationServices'))
    $acs = @($services | Where-Object { $_.name -eq 'acs-techhub-prod' })
    if ($acs.Count -ne 1) { throw 'Expected exactly one ACS resource' }
    $roles = @(Invoke-AzJson @('role', 'definition', 'list', '--name', 'TechHub ACS Email Sender', '--scope', $acs[0].id))
    if ($roles.Count -ne 1) { throw 'Expected exactly one ACS sender role definition' }
    $senderRoleId = $roles[0].name
    $assignments = @(Get-Assignments $api[0].principalId $acs[0].id)
    $sender = @($assignments | Where-Object { $_.scope -ieq $acs[0].id -and $_.roleDefinitionId -imatch "/$senderRoleId$" })
    if ($sender.Count -eq 0) { throw 'ACS sender role not found; keeping Contributor' }
    foreach ($assignment in $assignments) {
        if ($assignment.scope -ieq $acs[0].id -and $assignment.roleDefinitionId -imatch "/$contributorRole$") {
            Remove-Assignment $assignment
        }
    }
}
else {
    $web = @($identities | Where-Object { $_.name -eq 'id-techhub-web-prod' })
    if ($web.Count -ne 1) { throw 'Expected exactly one Web identity' }
    $apiAssignments = @(Get-Assignments $api[0].principalId $vaultId)
    foreach ($check in @(
        @{ PrincipalId = $api[0].principalId; Secrets = @('techhub-github-registry-token', 'techhub-prod-newsletter-acs-endpoint', 'techhub-prod-acs-sender-address', 'techhub-prod-newsletter-unsubscribe-secret') }
        @{ PrincipalId = $web[0].principalId; Secrets = @('techhub-github-registry-token', 'techhub-prod-e2e-bypass-token') }
    )) {
        foreach ($secret in $check.Secrets) {
            $secretScope = "$vaultId/secrets/$secret"
            $assignments = @(Get-Assignments $check.PrincipalId $secretScope)
            $match = @($assignments | Where-Object { $_.scope -ieq $secretScope -and $_.roleDefinitionId -imatch "/$secretsRole$" })
            if ($match.Count -eq 0) { throw "Missing secret-scoped role at $secretScope; keeping vault-wide access" }
        }
    }
    foreach ($assignment in $apiAssignments) {
        if ($assignment.scope -ieq $vaultId -and $assignment.roleDefinitionId -imatch "/$secretsRole$") {
            Remove-Assignment $assignment
        }
    }
}
