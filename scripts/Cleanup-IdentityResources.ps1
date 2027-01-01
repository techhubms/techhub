#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Removes explicitly identified obsolete identity assignments and resources after deployment.
.PARAMETER Phase
    Infrastructure removes the preview identity only after usage checks, and removes the orphan NSG.
    Applications removes the API's vault-wide grant after checking secret-scoped grants.
.PARAMETER EnableAcsEmailSenderRole
    Opt in to removing ACS Contributor after the replacement assignment exists.
#>
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Infrastructure', 'Applications')]
    [string]$Phase,

    [Parameter(Mandatory = $false)]
    [switch]$EnableAcsEmailSenderRole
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

function Assert-GraphApplicationReadPermission {
    $token = az account get-access-token --resource-type ms-graph --query accessToken -o tsv
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($token)) { throw 'Cannot obtain a Microsoft Graph token for inventory' }
    try {
        $parts = $token.Split('.')
        if ($parts.Count -ne 3) { throw 'Unexpected token format' }
        $payload = $parts[1].Replace('-', '+').Replace('_', '/')
        $payload = $payload.PadRight($payload.Length + ((4 - $payload.Length % 4) % 4), '=')
        $claims = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($payload)) | ConvertFrom-Json
        $permissions = @()
        $roles = $claims.PSObject.Properties['roles']
        $scopes = $claims.PSObject.Properties['scp']
        if ($roles) { $permissions += @($roles.Value) }
        if ($scopes) { $permissions += @(([string]$scopes.Value).Split(' ')) }
        if (-not ($permissions -contains 'Application.Read.All' -or $permissions -contains 'Application.ReadWrite.All')) {
            throw 'Microsoft Graph Application.Read.All permission is required for complete federation inventory'
        }
    } finally {
        $token = $null
    }
}

function Assert-PreviewIdentityUnused {
    param($Preview, [string]$VaultId, [string]$SecretsRole)

    if ([string]::IsNullOrWhiteSpace($env:TECHHUB_PREVIEW_INVENTORY_CONFIRMED) -or
        $env:TECHHUB_PREVIEW_INVENTORY_CONFIRMED.Trim() -ine $Preview.principalId) {
        throw 'Operator must attest complete tenant subscription inventory for the preview principal'
    }

    $identityFederation = @(Invoke-AzJson @('identity', 'federated-credential', 'list', '--resource-group', 'rg-techhub-prod', '--identity-name', 'id-techhub-pr'))
    if ($identityFederation.Count -gt 0) { throw 'Preview identity has federated credentials' }

    $account = Invoke-AzJson @('account', 'show')
    $accounts = @(Invoke-AzJson @('account', 'list', '--all'))
    $tenantAccounts = @($accounts | Where-Object { $_.tenantId -eq $account.tenantId })
    if (@($tenantAccounts | Where-Object { $_.state -ne 'Enabled' }).Count -gt 0) {
        throw 'Cannot inventory a tenant subscription that is not enabled'
    }
    $subscriptions = @($tenantAccounts | ForEach-Object { $_.id })
    if ($subscriptions.Count -eq 0 -or $account.id -notin $subscriptions) {
        throw 'Cannot determine accessible subscriptions for preview identity inventory'
    }

    foreach ($subscription in $subscriptions) {
        $roles = @(Invoke-AzJson @('role', 'assignment', 'list', '--all', '--subscription', $subscription, '--assignee-object-id', $Preview.principalId, '--fill-principal-name', 'false', '--fill-role-definition-name', 'false'))
        # --include-inherited requires a scoped query; --all is still needed for descendant grants.
        $roles += @(Invoke-AzJson @('role', 'assignment', 'list', '--subscription', $subscription, '--scope', "/subscriptions/$subscription", '--include-inherited', '--assignee-object-id', $Preview.principalId, '--fill-principal-name', 'false', '--fill-role-definition-name', 'false'))
        foreach ($role in $roles) {
            if ($role.scope -ine $VaultId -or $role.roleDefinitionId -inotmatch "/$SecretsRole$") {
                throw "Preview identity has an additional role assignment: $($role.id)"
            }
        }
    }

    $query = "Resources | where tostring(identity) contains '$($Preview.id)' or tostring(properties) contains '$($Preview.id)' or tostring(identity) contains '$($Preview.principalId)' or tostring(properties) contains '$($Preview.principalId)' | where id !~ '$($Preview.id)' | project id, type, name | limit 1"
    $body = @{ subscriptions = $subscriptions; query = $query; options = @{ resultFormat = 'objectArray' } } | ConvertTo-Json -Depth 5 -Compress
    $inventory = Invoke-AzJson @('rest', '--method', 'post', '--url', 'https://management.azure.com/providers/Microsoft.ResourceGraph/resources?api-version=2021-03-01', '--body', $body)
    if (-not $inventory.PSObject.Properties['data'] -or -not $inventory.PSObject.Properties['resultTruncated'] -or
        "$($inventory.resultTruncated)" -ine 'false') {
        throw 'Azure resource reference inventory is incomplete'
    }
    if (@($inventory.data | Where-Object { $_ }).Count -gt 0) { throw 'Preview identity is referenced by an Azure resource' }

    Assert-GraphApplicationReadPermission
    $next = 'https://graph.microsoft.com/v1.0/applications?$select=id&$top=999'
    while ($next) {
        if ($next -notmatch '^https://graph\.microsoft\.com/v1\.0/') { throw 'Unexpected Graph pagination URL' }
        $page = Invoke-AzJson @('rest', '--method', 'get', '--url', $next)
        if (-not $page.PSObject.Properties['value']) { throw 'Application inventory is incomplete' }
        foreach ($application in $page.value) {
            if ([string]::IsNullOrWhiteSpace($application.id)) { throw 'Application inventory returned an empty ID' }
            $credentialNext = "https://graph.microsoft.com/v1.0/applications/$($application.id)/federatedIdentityCredentials?`$select=id,subject&`$top=999"
            while ($credentialNext) {
                if ($credentialNext -notmatch '^https://graph\.microsoft\.com/v1\.0/') { throw 'Unexpected Graph pagination URL' }
                $credentials = Invoke-AzJson @('rest', '--method', 'get', '--url', $credentialNext)
                if (-not $credentials.PSObject.Properties['value']) { throw 'Federated credential inventory is incomplete' }
                foreach ($credential in $credentials.value) {
                    if ($credential.subject -ieq $Preview.principalId) { throw "Preview identity is trusted by application $($application.id)" }
                }
                $link = $credentials.PSObject.Properties['@odata.nextLink']
                $credentialNext = if ($link) { [string]$link.Value } else { $null }
            }
        }
        $link = $page.PSObject.Properties['@odata.nextLink']
        $next = if ($link) { [string]$link.Value } else { $null }
    }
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
        Assert-PreviewIdentityUnused $preview[0] $vaultId $secretsRole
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

    if ($EnableAcsEmailSenderRole) {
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
