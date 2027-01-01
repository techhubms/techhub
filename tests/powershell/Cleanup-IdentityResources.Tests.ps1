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
        $cli = New-CliFake
        Mock az { Invoke-CliFake -Fake $cli -Command 'az' -Arguments $args }
        $identities = @(
            @{ name = 'id-techhub-prod'; principalId = 'api'; id = '/identity/api' }
            @{ name = 'id-techhub-web-prod'; principalId = 'web'; id = '/identity/web' }
            @{ name = 'id-techhub-pr'; principalId = 'preview'; id = '/identity/preview' }
        )
        Add-CliRule $cli 'az' '^az identity list' (ConvertTo-Json -InputObject $identities -Depth 10)
        Add-CliRule $cli 'az' '^az keyvault show' (ConvertTo-Json @{ id = $vault })
        Add-CliRule $cli 'az' '^az network nsg list' '[{"name":"nsg-snet-private-endpoints","id":"/nsg/orphan","subnets":[],"networkInterfaces":[]},{"name":"nsg-techhub-api-egress","id":"/nsg/active","subnets":[],"networkInterfaces":[]}]'
        Add-CliRule $cli 'az' '^az resource list' (ConvertTo-Json -InputObject @(@{ name = 'acs-techhub-prod'; id = $acs }))
        Add-CliRule $cli 'az' '^az role definition list' '[{"name":"custom-role"}]'
        $previewAssignments = @(
            (New-TestAssignment '/assign/preview-vault' $vault $secretsRole)
            (New-TestAssignment '/assign/other' '/other' $secretsRole)
        )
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
    }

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

    It 'Keeps an NSG associated with a subnet' {
        Add-CliRule $cli 'az' '^az network nsg list' '[{"name":"nsg-snet-private-endpoints","id":"/nsg/orphan","subnets":[{"id":"/subnet"}],"networkInterfaces":[]}]' -First
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }
        $result.Error | Should -BeNullOrEmpty
        @(Get-CliCalls $cli '^az network nsg delete') | Should -BeNullOrEmpty
    }

    It 'Keeps an NSG associated with a NIC' {
        Add-CliRule $cli 'az' '^az network nsg list' '[{"name":"nsg-snet-private-endpoints","id":"/nsg/orphan","subnets":[],"networkInterfaces":[{"id":"/nic"}]}]' -First
        $result = Invoke-ScriptUnderTest $scriptPath @{ Phase = 'Infrastructure' }
        $result.Error | Should -BeNullOrEmpty
        @(Get-CliCalls $cli '^az network nsg delete') | Should -BeNullOrEmpty
    }

    It 'Is safe to rerun after preview identity and NSG are absent' {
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
