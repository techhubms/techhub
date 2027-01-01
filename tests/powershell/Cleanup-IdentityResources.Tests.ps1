Describe 'Cleanup-IdentityResources' {
    BeforeAll {
        . $PSScriptRoot/TestHelpers.ps1
        $scriptPath = Join-Path $PSScriptRoot '../../scripts/Cleanup-IdentityResources.ps1'
        $vault = '/subscriptions/test/resourceGroups/rg-techhub-prod/providers/Microsoft.KeyVault/vaults/kv-techhub-prod'
        $acs = '/subscriptions/test/resourceGroups/rg-techhub-prod/providers/Microsoft.Communication/communicationServices/acs-techhub-prod'
        $secretsRole = '4633458b-17de-408a-b874-0445c86b69e6'
        $contributorRole = 'b24988ac-6180-42a0-ab88-20f7382dd24c'
        function New-TestAssignment($id, $scope, $role) {
            [pscustomobject]@{ id = $id; scope = $scope; roleDefinitionId = "/providers/Microsoft.Authorization/roleDefinitions/$role" }
        }
    }

    BeforeEach {
        $savedEnv = Save-EnvironmentVariable @('TECHHUB_PREVIEW_INVENTORY_CONFIRMED', 'TECHHUB_GRAPH_APPLICATION_INVENTORY_CONFIRMED')
        $env:TECHHUB_PREVIEW_INVENTORY_CONFIRMED = 'preview'
        $env:TECHHUB_GRAPH_APPLICATION_INVENTORY_CONFIRMED = 'preview'
        $cli = New-CliFake
        Mock az { Invoke-CliFake -Fake $cli -Command 'az' -Arguments $args }
        Add-CliRule $cli 'az' '^az account show' '{"id":"subscription","tenantId":"tenant"}'
        Add-CliRule $cli 'az' '^az account list' '[{"id":"subscription","tenantId":"tenant","state":"Enabled"}]'
        Add-CliRule $cli 'az' '^az identity federated-credential list' '[]'
        Add-CliRule $cli 'az' '^az rest --method post --url https://management\.azure\.com/providers/Microsoft\.ResourceGraph' '{"data":[],"resultTruncated":"false"}'
        Add-CliRule $cli 'az' '^az rest --method get --url https://graph\.microsoft\.com/v1\.0/applications' '{"value":[]}'
        $identities = @(
            @{ name = 'id-techhub-prod'; principalId = 'api'; id = '/identity/api' }
            @{ name = 'id-techhub-web-prod'; principalId = 'web'; id = '/identity/web' }
            @{ name = 'id-techhub-pr'; principalId = 'preview'; id = '/identity/preview' }
        )
        Add-CliRule $cli 'az' '^az identity list' (ConvertTo-Json -InputObject $identities -Depth 10)
        Add-CliRule $cli 'az' '^az keyvault show' (ConvertTo-Json @{ id = $vault })
        # Azure CLI omits subnets and networkInterfaces entirely when an NSG has none.
        Add-CliRule $cli 'az' '^az network nsg list' '[{"name":"nsg-snet-private-endpoints","id":"/nsg/orphan"},{"name":"nsg-techhub-api-egress","id":"/nsg/active","subnets":[{"id":"/subnet"}]}]'
        Add-CliRule $cli 'az' '^az resource list' (ConvertTo-Json -InputObject @(@{ name = 'acs-techhub-prod'; id = $acs }))
        Add-CliRule $cli 'az' '^az role definition list' '[{"name":"custom-role"}]'
        $previewAssignments = @((New-TestAssignment '/assign/preview-vault' $vault $secretsRole))
        $apiAssignments = @(
            (New-TestAssignment '/assign/acs-new' $acs 'custom-role')
            (New-TestAssignment '/assign/acs-old' $acs $contributorRole)
            (New-TestAssignment '/assign/api-vault' $vault $secretsRole)
        )
        foreach ($name in @('techhub-github-registry-token', 'techhub-prod-newsletter-acs-endpoint', 'techhub-prod-acs-sender-address', 'techhub-prod-newsletter-unsubscribe-secret')) {
            $apiAssignments += New-TestAssignment "/assign/api-$name" "$vault/secrets/$name" $secretsRole
        }
        $webAssignments = @()
        foreach ($name in @('techhub-github-registry-token', 'techhub-prod-e2e-bypass-token')) {
            $webAssignments += New-TestAssignment "/assign/web-$name" "$vault/secrets/$name" $secretsRole
        }
        Add-CliRule $cli 'az' '^az role assignment list .*--assignee-object-id preview' (ConvertTo-Json -InputObject $previewAssignments)
        Add-CliRule $cli 'az' '^az role assignment list .*--assignee-object-id api' (ConvertTo-Json -InputObject $apiAssignments)
        Add-CliRule $cli 'az' '^az role assignment list .*--assignee-object-id web' (ConvertTo-Json -InputObject $webAssignments)
        Add-CliRule $cli 'az' '^az role assignment list (?=.*--scope /subscriptions/[^/ ]+(?: |$))(?=.*--include-inherited)' '[]' -First
    }

    AfterEach { Restore-EnvironmentVariable $savedEnv }

    It 'Deletes only the named orphan, preview identity and its vault grant, and superseded ACS role' {
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }
        $result.Error | Should -BeNullOrEmpty
        @(Get-CliCalls $cli '^az role assignment delete') | Should -HaveCount 2
        @(Get-CliCalls $cli '^az role assignment delete --ids /assign/preview-vault') | Should -HaveCount 1
        @(Get-CliCalls $cli '^az role assignment delete --ids /assign/acs-old') | Should -HaveCount 1
        @(Get-CliCalls $cli '^az network nsg delete --ids /nsg/orphan') | Should -HaveCount 1
        @(Get-CliCalls $cli '^az identity delete --ids /identity/preview') | Should -HaveCount 1
        @(Get-CliCalls $cli '^az .*delete.*(/assign/other|/nsg/active)') | Should -BeNullOrEmpty
    }

    It 'Refuses to touch anything when Azure CLI targets another <Field> than was deployed' -TestCases @(
        @{ Field = 'subscription'; Target = @{ TenantId = 'tenant'; SubscriptionId = 'other' } }
        @{ Field = 'tenant'; Target = @{ TenantId = 'other'; SubscriptionId = 'subscription' } }
    ) {
        param($Field, $Target)
        $result = Invoke-ScriptUnderTest $scriptPath (@{ Phase = 'Applications' } + $Target)
        $result.Error.Exception.Message | Should -Match 'does not target the deployed'
        @(Get-CliCalls $cli '^az (?!account show)') | Should -BeNullOrEmpty
    }

    It 'Scopes resource queries to the deployed subscription' {
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Applications'; TenantId = 'tenant'; SubscriptionId = 'subscription' }
        $result.Error | Should -BeNullOrEmpty
        $queries = @(Get-CliCalls $cli '^az (identity|keyvault|role assignment list)')
        $queries | Should -Not -BeNullOrEmpty
        $queries | Where-Object { $_ -notmatch '--subscription subscription' } | Should -BeNullOrEmpty
    }

    It 'Does nothing with ACS roles once Contributor is gone' {
        Add-CliRule $cli 'az' '^az role assignment list .*--assignee-object-id api' (ConvertTo-Json -InputObject @((New-TestAssignment '/assign/acs-new' $acs 'custom-role'))) -First
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }
        $result.Error | Should -BeNullOrEmpty
        @(Get-CliCalls $cli '^az role assignment delete --ids /assign/acs') | Should -BeNullOrEmpty
        @(Get-CliCalls $cli '^az role definition list') | Should -BeNullOrEmpty
    }

    It 'Refuses to delete an identity referenced by an Azure resource' {
        Add-CliRule $cli 'az' '^az rest --method post --url https://management\.azure\.com/providers/Microsoft\.ResourceGraph' '{"data":[{"id":"/active-resource"}],"resultTruncated":"false"}' -First
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }
        $result.Error | Should -Not -BeNullOrEmpty
        @(Get-CliCalls $cli '^az (identity delete|role assignment delete)') | Should -BeNullOrEmpty
    }

    It 'Refuses to delete an identity referenced only by its principal ID in resource properties' {
        $previewPrincipalId = '51e27522-c65c-44ae-b01a-94e411e7dba0'
        $env:TECHHUB_PREVIEW_INVENTORY_CONFIRMED = $previewPrincipalId
        $identities = @(
            @{ name = 'id-techhub-prod'; principalId = 'api'; id = '/identity/api' }
            @{ name = 'id-techhub-pr'; principalId = $previewPrincipalId; id = '/identity/preview' }
        )
        Add-CliRule $cli 'az' '^az identity list' (ConvertTo-Json -InputObject $identities) -First
        $assignments = @((New-TestAssignment '/assign/preview-vault' $vault $secretsRole))
        Add-CliRule $cli 'az' "^az role assignment list --all .*--assignee-object-id $previewPrincipalId" (ConvertTo-Json -InputObject $assignments) -First
        $reference = @{
            data = @(@{ id = '/other-vault'; properties = @{ accessPolicies = @(@{ objectId = $previewPrincipalId }) } })
            resultTruncated = 'false'
        }
        Add-CliRule $cli 'az' "^az rest --method post --url https://management\.azure\.com/providers/Microsoft\.ResourceGraph.*tostring\(properties\) contains '$previewPrincipalId'" (ConvertTo-Json $reference -Depth 10 -Compress) -First

        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }

        $result.Error | Should -Not -BeNullOrEmpty
        $result.Error.Exception.Message | Should -Be 'Preview identity is referenced by an Azure resource'
        @(Get-CliCalls $cli '^az (identity delete|role assignment delete)') | Should -BeNullOrEmpty
    }

    It 'Does not mistake the production identity for the preview identity sharing its ARM ID prefix' {
        $previewId = '/identity/id-techhub-pr'
        $identities = @(
            @{ name = 'id-techhub-prod'; principalId = 'api'; id = '/identity/id-techhub-prod' }
            @{ name = 'id-techhub-pr'; principalId = 'preview'; id = $previewId }
        )
        Add-CliRule $cli 'az' '^az identity list' (ConvertTo-Json -InputObject $identities) -First
        $reference = @{
            data = @(@{ id = '/production-api'; properties = @{ keyVaultReferenceIdentity = '/identity/id-techhub-prod' } })
            resultTruncated = 'false'
        }
        Add-CliRule $cli 'az' "^az rest --method post --url https://management\.azure\.com/providers/Microsoft\.ResourceGraph.*contains '$previewId'" (ConvertTo-Json $reference -Depth 5 -Compress) -First

        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }

        $result.Error | Should -BeNullOrEmpty
        @(Get-CliCalls $cli '^az identity delete --ids /identity/id-techhub-pr$') | Should -HaveCount 1
        @(Get-CliCalls $cli '^az identity delete --ids /identity/id-techhub-prod$') | Should -BeNullOrEmpty
    }

    It 'Refuses to delete an identity with its own federated credentials' {
        Add-CliRule $cli 'az' '^az identity federated-credential list' '[{"name":"active"}]' -First
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }
        $result.Error | Should -Not -BeNullOrEmpty
        @(Get-CliCalls $cli '^az (identity delete|role assignment delete)') | Should -BeNullOrEmpty
    }

    It 'Refuses to delete an identity with other role assignments' {
        $other = @(New-TestAssignment '/assign/other' '/other' $secretsRole)
        Add-CliRule $cli 'az' '^az role assignment list .*--assignee-object-id preview' (ConvertTo-Json -InputObject $other) -First
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }
        $result.Error | Should -Not -BeNullOrEmpty
        @(Get-CliCalls $cli '^az (identity delete|role assignment delete)') | Should -BeNullOrEmpty
    }

    It 'Refuses to delete an identity with an inherited management-group assignment' {
        $assignments = @((New-TestAssignment '/assign/management-group' '/providers/Microsoft.Management/managementGroups/platform' $contributorRole))
        Add-CliRule $cli 'az' '^az role assignment list (?=.*--scope /subscriptions/subscription(?: |$))(?=.*--include-inherited)(?=.*--assignee-object-id preview(?: |$))(?!.*--all(?: |$))' (ConvertTo-Json -InputObject $assignments) -First

        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }

        $result.Error | Should -Not -BeNullOrEmpty
        $result.Error.Exception.Message | Should -Be 'Preview identity has an additional role assignment: /assign/management-group'
        @(Get-CliCalls $cli '^az (identity delete|role assignment delete)') | Should -BeNullOrEmpty
    }

    It 'Refuses to delete an identity trusted by an app registration' {
        Add-CliRule $cli 'az' '^az rest --method get --url https://graph\.microsoft\.com/v1\.0/applications/app1/federatedIdentityCredentials' '{"value":[{"subject":"preview"}]}' -First
        Add-CliRule $cli 'az' '^az rest --method get --url https://graph\.microsoft\.com/v1\.0/applications\?' '{"value":[{"id":"app1"}]}' -First
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }
        $result.Error | Should -Not -BeNullOrEmpty
        @(Get-CliCalls $cli '^az (identity delete|role assignment delete)') | Should -BeNullOrEmpty
    }

    It 'Checks later application pages for federation' {
        Add-CliRule $cli 'az' '^az rest --method get --url https://graph\.microsoft\.com/v1\.0/applications\?\$select' '{"value":[],"@odata.nextLink":"https://graph.microsoft.com/v1.0/applications?$skiptoken=page2"}' -First
        Add-CliRule $cli 'az' '^az rest --method get --url https://graph\.microsoft\.com/v1\.0/applications\?\$skiptoken' '{"value":[{"id":"app2"}]}' -First
        Add-CliRule $cli 'az' '^az rest --method get --url https://graph\.microsoft\.com/v1\.0/applications/app2/federatedIdentityCredentials' '{"value":[{"subject":"preview"}]}' -First
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }
        $result.Error | Should -Not -BeNullOrEmpty
        @(Get-CliCalls $cli '^az (identity delete|role assignment delete)') | Should -BeNullOrEmpty
    }

    It 'Does not inspect Graph access tokens after explicit permission attestation' {
        Add-CliRule $cli 'az' '^az account get-access-token' 'opaque-graph-access-token' -First

        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }

        $result.Error | Should -BeNullOrEmpty
        @(Get-CliCalls $cli '^az account get-access-token') | Should -BeNullOrEmpty
        @(Get-CliCalls $cli '^az rest --method get --url https://graph\.microsoft\.com/v1\.0/applications') | Should -HaveCount 1
        @(Get-CliCalls $cli '^az identity delete --ids /identity/preview') | Should -HaveCount 1
    }

    It 'Fails closed without matching tenant-wide Graph permission attestation (<Case>)' -ForEach @(
        @{ Case = 'missing'; Attestation = $null }
        @{ Case = 'different identity'; Attestation = 'other' }
    ) {
        $env:TECHHUB_GRAPH_APPLICATION_INVENTORY_CONFIRMED = $Attestation

        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }

        $result.Error | Should -Not -BeNullOrEmpty
        $result.Error.Exception.Message | Should -Match 'TECHHUB_GRAPH_APPLICATION_INVENTORY_CONFIRMED'
        @(Get-CliCalls $cli '^az rest --method get --url https://graph\.microsoft\.com/v1\.0/applications') | Should -BeNullOrEmpty
        @(Get-CliCalls $cli '^az (identity delete|role assignment delete)') | Should -BeNullOrEmpty
    }

    It 'Fails closed when Graph denies inventory despite permission attestation' {
        Add-CliRule $cli 'az' '^az rest --method get --url https://graph\.microsoft\.com/v1\.0/applications' 'denied' -ExitCode 1 -First

        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }

        $result.Error | Should -Not -BeNullOrEmpty
        $result.Error.Exception.Message | Should -Match 'Azure CLI failed: az rest'
        @(Get-CliCalls $cli '^az (identity delete|role assignment delete)') | Should -BeNullOrEmpty
    }

    It 'Fails closed if role-assignment inventory cannot be read' {
        Add-CliRule $cli 'az' '^az role assignment list --all --subscription' 'denied' -ExitCode 1 -First
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }
        $result.Error | Should -Not -BeNullOrEmpty
        @(Get-CliCalls $cli '^az (identity delete|role assignment delete)') | Should -BeNullOrEmpty
    }

    It 'Fails closed when a visible tenant subscription is not enabled' {
        Add-CliRule $cli 'az' '^az account list' '[{"id":"subscription","tenantId":"tenant","state":"Enabled"},{"id":"inactive","tenantId":"tenant","state":"Disabled"}]' -First
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }
        $result.Error | Should -Not -BeNullOrEmpty
        @(Get-CliCalls $cli '^az (identity delete|role assignment delete)') | Should -BeNullOrEmpty
    }

    It 'Fails closed when Azure reference inventory fails' {
        Add-CliRule $cli 'az' '^az rest --method post --url https://management\.azure\.com/providers/Microsoft\.ResourceGraph' 'denied' -ExitCode 1 -First
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }
        $result.Error | Should -Not -BeNullOrEmpty
        @(Get-CliCalls $cli '^az (identity delete|role assignment delete)') | Should -BeNullOrEmpty
    }

    It 'Requires explicit tenant-wide inventory attestation for the current identity' {
        $env:TECHHUB_PREVIEW_INVENTORY_CONFIRMED = 'other'
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }
        $result.Error | Should -Not -BeNullOrEmpty
        @(Get-CliCalls $cli '^az (identity delete|role assignment delete)') | Should -BeNullOrEmpty
    }

    It 'Keeps an NSG associated with a subnet' {
        Add-CliRule $cli 'az' '^az network nsg list' '[{"name":"nsg-snet-private-endpoints","id":"/nsg/orphan","subnets":[{"id":"/subnet"}]}]' -First
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }
        $result.Error | Should -BeNullOrEmpty
        @(Get-CliCalls $cli '^az network nsg delete') | Should -BeNullOrEmpty
    }

    It 'Keeps an NSG associated with a NIC' {
        Add-CliRule $cli 'az' '^az network nsg list' '[{"name":"nsg-snet-private-endpoints","id":"/nsg/orphan","networkInterfaces":[{"id":"/nic"}]}]' -First
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }
        $result.Error | Should -BeNullOrEmpty
        @(Get-CliCalls $cli '^az network nsg delete') | Should -BeNullOrEmpty
    }

    It 'Is safe to rerun after preview identity and NSG are absent' {
        $env:TECHHUB_GRAPH_APPLICATION_INVENTORY_CONFIRMED = $null
        Add-CliRule $cli 'az' '^az identity list' '[{"name":"id-techhub-prod","principalId":"api","id":"/identity/api"}]' -First
        Add-CliRule $cli 'az' '^az network nsg list' '[]' -First
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }
        $result.Error | Should -BeNullOrEmpty
        @(Get-CliCalls $cli '^az identity delete') | Should -BeNullOrEmpty
        @(Get-CliCalls $cli '^az network nsg delete') | Should -BeNullOrEmpty
    }

    It 'Does not delete Contributor when the narrower assignment is missing' {
        Add-CliRule $cli 'az' '^az role assignment list .*--assignee-object-id api' (ConvertTo-Json -InputObject @((New-TestAssignment '/assign/acs-old' $acs $contributorRole))) -First
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }
        $result.Error | Should -Not -BeNullOrEmpty
        @(Get-CliCalls $cli '^az role assignment delete --ids /assign/acs-old') | Should -BeNullOrEmpty
    }

    It 'Stops when preview role deletion fails' {
        Add-CliRule $cli 'az' '^az role assignment delete --ids /assign/preview-vault' '' -ExitCode 1 -First
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }
        $result.Error | Should -Not -BeNullOrEmpty
        @(Get-CliCalls $cli '^az identity delete') | Should -BeNullOrEmpty
    }

    It 'Stops when the NSG inventory cannot be read' {
        Add-CliRule $cli 'az' '^az network nsg list' 'denied' -ExitCode 1 -First
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }
        $result.Error | Should -Not -BeNullOrEmpty
        @(Get-CliCalls $cli '^az network nsg delete') | Should -BeNullOrEmpty
        @(Get-CliCalls $cli '^az role assignment delete --ids /assign/acs-old') | Should -BeNullOrEmpty
    }

    It 'Removes the API vault-wide grant only after all secret grants exist' {
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Applications' }
        $result.Error | Should -BeNullOrEmpty
        @(Get-CliCalls $cli '^az role assignment delete --ids /assign/api-vault') | Should -HaveCount 1
        @(Get-CliCalls $cli '^az role assignment delete') | Should -HaveCount 1
    }

    It 'Keeps the vault-wide grant when a secret assignment is missing' {
        Add-CliRule $cli 'az' '^az role assignment list .*--assignee-object-id web' '[]' -First
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Applications' }
        $result.Error | Should -Not -BeNullOrEmpty
        @(Get-CliCalls $cli '^az role assignment delete') | Should -BeNullOrEmpty
    }
}
