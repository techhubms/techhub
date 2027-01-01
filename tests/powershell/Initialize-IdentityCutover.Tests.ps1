Describe 'Initialize-IdentityCutover' {
    BeforeAll {
        . $PSScriptRoot/TestHelpers.ps1
        $envNames = @('ADMIN_IP_ADDRESSES', 'POSTGRES_ADMIN_PASSWORD', 'NEWSLETTER_ACS_ENDPOINT', 'TECHHUB_PREVIEW_INVENTORY_CONFIRMED',
            'TECHHUB_GRAPH_APPLICATION_INVENTORY_CONFIRMED', 'TECHHUB_WEB_FEDERATED_PRINCIPAL_ID', 'TEMP', 'TMPDIR')
        $tenantId = '11111111-1111-1111-1111-111111111111'
        $subscriptionId = '22222222-2222-2222-2222-222222222222'
        $previewPrincipal = '33333333-3333-3333-3333-333333333333'
        $webPrincipal = '44444444-4444-4444-4444-444444444444'
        $clientId = '55555555-5555-5555-5555-555555555555'
        $deployParameters = @{ Mode = 'deploy'; ConfirmTenantInventory = $true; ConfirmGraphApplicationRead = $true; Confirm = $false }

        function Start-IdentityCutover {
            param([hashtable]$Parameters = @{}, [int]$InfrastructureExitCode = 0, [int]$FederationExitCode = 0)
            $infrastructureStub = @"
Add-Content -Path (Join-Path `$PSScriptRoot 'stub-calls.log') -Value ("Deploy-Infrastructure.ps1 " + (`$args -join ' '))
@{
    Inventory = `$env:TECHHUB_PREVIEW_INVENTORY_CONFIRMED
    Graph = `$env:TECHHUB_GRAPH_APPLICATION_INVENTORY_CONFIRMED
    HasPassword = -not [string]::IsNullOrWhiteSpace(`$env:POSTGRES_ADMIN_PASSWORD)
    AdminIps = `$env:ADMIN_IP_ADDRESSES
} | ConvertTo-Json | Set-Content (Join-Path `$PSScriptRoot 'deployment-state.json')
if ((`$args -join ' ') -match '-Mode deploy') { `$env:NEWSLETTER_ACS_ENDPOINT = 'https://new.example.test' }
exit $InfrastructureExitCode
"@
            $root = New-ScriptSandbox -Scripts @('Initialize-IdentityCutover.ps1') -StubScripts @{
                'Deploy-Infrastructure.ps1' = $infrastructureStub
                'Manage-EntraId.ps1' = (New-RecordingStubScript -ExitCode $FederationExitCode)
            } -Files @{
                'infra/parameters/prod-applications.bicepparam' = "param azureAdTenantId = '$tenantId'`nparam azureAdClientId = '$clientId'`n"
            }
            $sandboxes.Add($root)
            $result = Invoke-ScriptUnderTest (Join-Path $root 'scripts/Initialize-IdentityCutover.ps1') $Parameters
            $result | Add-Member -NotePropertyName Sandbox -NotePropertyValue $root -PassThru
        }
    }

    BeforeEach {
        $savedEnv = Save-EnvironmentVariable $envNames
        $env:ADMIN_IP_ADDRESSES = $null
        $env:POSTGRES_ADMIN_PASSWORD = $null
        $env:NEWSLETTER_ACS_ENDPOINT = 'https://original.example.test'
        $env:TECHHUB_PREVIEW_INVENTORY_CONFIRMED = 'original-inventory'
        $env:TECHHUB_GRAPH_APPLICATION_INVENTORY_CONFIRMED = 'original-graph'
        $env:TECHHUB_WEB_FEDERATED_PRINCIPAL_ID = 'original-web'
        $sandboxes = [System.Collections.Generic.List[string]]::new()
        $cli = New-CliFake
        $state = [pscustomobject]@{
            Context = [pscustomobject]@{ Tenant = [pscustomobject]@{ Id = $tenantId }; Subscription = [pscustomobject]@{ Id = $subscriptionId } }
            PreviewPresent = $true
            PreviewStillPresent = $false
            IdentityReads = 0
            Trust = [pscustomobject]@{
                name = 'techhub-web-identity-v2'
                issuer = "https://login.microsoftonline.com/$tenantId/v2.0"
                subject = $webPrincipal
                audiences = @('api://AzureADTokenExchange')
            }
        }
        Add-CliRule $cli -Command gh -Match '^gh variable get AZURE_TENANT_ID ' -Output $tenantId
        Add-CliRule $cli -Command gh -Match '^gh variable get AZURE_SUBSCRIPTION_ID ' -Output $subscriptionId
        Add-CliRule $cli -Command gh -Match '^gh variable get ADMIN_IP_ADDRESSES ' -Output '1.2.3.4'
        Add-CliRule $cli -Command az -Match '^az account show ' -Output (@{ id = $subscriptionId; tenantId = $tenantId } | ConvertTo-Json)
        Add-CliRule $cli -Command az -Match '^az account list ' -Output (@(@{ id = $subscriptionId; tenantId = $tenantId; state = 'Enabled' }) | ConvertTo-Json -AsArray)
        Add-CliRule $cli -Command az -Match '^az ad app list ' -Output (@(@{ appId = $clientId; displayName = 'TechHub Production' }) | ConvertTo-Json -AsArray)
        Add-CliRule $cli -Command az -Match '^az keyvault secret show ' -Output 'not-a-real-password'
        $identityRule = @{ Command = 'az'; Match = '^az identity list '; Output = $null; ExitCode = 0; Action = $null }
        $trustRule = @{ Command = 'az'; Match = '^az ad app federated-credential list '; Output = $null; ExitCode = 0; Action = $null }
        $cli.Rules.Add($identityRule)
        $cli.Rules.Add($trustRule)
        Mock Get-AzContext { $state.Context }
        Mock az {
            if (($args -join ' ') -match '^identity list ') {
                $state.IdentityReads++
                $preview = @{ name = 'id-techhub-pr'; principalId = $previewPrincipal }
                $web = @{ name = 'id-techhub-web-prod'; principalId = $webPrincipal }
                $identities = if ($state.PreviewPresent -and ($state.IdentityReads -eq 1 -or $state.PreviewStillPresent)) { @($preview, $web) } else { @($web) }
                $identityRule.Output = ConvertTo-Json -InputObject $identities -Compress
            }
            $trustRule.Output = ConvertTo-Json -InputObject @($state.Trust) -Depth 5 -Compress
            Invoke-CliFake -Fake $cli -Command az -Arguments $args
        }
        Mock gh { Invoke-CliFake -Fake $cli -Command gh -Arguments $args }
    }

    AfterEach {
        Restore-EnvironmentVariable $savedEnv
        foreach ($root in $sandboxes) { Remove-ScriptSandbox $root }
    }

    It 'Defaults to infrastructure preview without federation, repository changes or persistent secret values' {
        $result = Start-IdentityCutover

        $result.ExitCode | Should -Be 0
        @(Get-StubScriptCalls $result.Sandbox) | Should -Be @('Deploy-Infrastructure.ps1 -Mode whatif')
        @(Get-CliCalls $cli '^gh variable set ') | Should -HaveCount 0
        $result.Output | Should -Not -Match 'not-a-real-password'
        $env:POSTGRES_ADMIN_PASSWORD | Should -BeNullOrEmpty
        $env:ADMIN_IP_ADDRESSES | Should -BeNullOrEmpty
        $env:TECHHUB_PREVIEW_INVENTORY_CONFIRMED | Should -Be 'original-inventory'
        $env:TECHHUB_GRAPH_APPLICATION_INVENTORY_CONFIRMED | Should -Be 'original-graph'
    }

    It 'Stops before deploying when Azure CLI targets another tenant' {
        Add-CliRule $cli -Command az -Match '^az account show ' -Output (@{ id = $subscriptionId; tenantId = $clientId } | ConvertTo-Json) -First
        $result = Start-IdentityCutover $deployParameters

        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match 'Azure CLI.*tenant|Azure CLI.*subscription'
        @(Get-StubScriptCalls $result.Sandbox) | Should -HaveCount 0
    }

    It 'Stops before deploying when Azure PowerShell targets another <Field>' -TestCases @(
        @{ Field = 'Tenant' }, @{ Field = 'Subscription' }
    ) {
        param($Field)
        $state.Context.$Field.Id = $clientId
        $result = Start-IdentityCutover $deployParameters

        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match 'Connect-AzAccount'
        @(Get-StubScriptCalls $result.Sandbox) | Should -HaveCount 0
    }

    It 'Reports failed Azure CLI authentication instead of attempting deployment' {
        Add-CliRule $cli -Command az -Match '^az account show ' -ExitCode 1 -First
        $result = Start-IdentityCutover $deployParameters

        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match 'az login'
        @(Get-StubScriptCalls $result.Sandbox) | Should -HaveCount 0
    }

    It 'Prints the production login command when Azure PowerShell has no context' {
        $state.Context = $null
        $result = Start-IdentityCutover

        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match "Connect-AzAccount -Tenant $tenantId -Subscription $subscriptionId"
        @(Get-StubScriptCalls $result.Sandbox) | Should -HaveCount 0
    }

    It 'Requires both independent inventory confirmations when preview exists (<Missing>)' -TestCases @(
        @{ Missing = 'ConfirmTenantInventory' }, @{ Missing = 'ConfirmGraphApplicationRead' }
    ) {
        param($Missing)
        $parameters = $deployParameters.Clone()
        $parameters[$Missing] = $false
        $result = Start-IdentityCutover $parameters

        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match $Missing
        @(Get-StubScriptCalls $result.Sandbox) | Should -HaveCount 0
        @(Get-CliCalls $cli '^az keyvault secret show ') | Should -HaveCount 0
    }

    It 'Honors common WhatIf without invoking deployment, reading secrets or publishing variables' {
        $parameters = $deployParameters.Clone()
        $parameters.WhatIf = $true
        $result = Start-IdentityCutover $parameters

        $result.ExitCode | Should -Be 0
        @(Get-StubScriptCalls $result.Sandbox) | Should -HaveCount 0
        @(Get-CliCalls $cli '^az keyvault secret show |^gh variable set ') | Should -HaveCount 0
        $result.Output | Should -Not -Match 'cutover bootstrap completed'
    }

    It 'Deploys infrastructure with local attestations, repairs federation, verifies it and then publishes only the Web gate' {
        $result = Start-IdentityCutover $deployParameters

        $result.ExitCode | Should -Be 0
        @(Get-StubScriptCalls $result.Sandbox) | Should -Be @('Deploy-Infrastructure.ps1 -Mode deploy', 'Manage-EntraId.ps1 -Environment production')
        $deployment = Get-Content (Join-Path $result.Sandbox 'scripts/deployment-state.json') -Raw | ConvertFrom-Json
        $deployment.Inventory | Should -Be $previewPrincipal
        $deployment.Graph | Should -Be $previewPrincipal
        $deployment.HasPassword | Should -BeTrue
        $deployment.AdminIps | Should -Be '1.2.3.4'
        @(Get-CliCalls $cli '^gh variable set ') | Should -Be @("gh variable set TECHHUB_WEB_FEDERATED_PRINCIPAL_ID --repo techhubms/techhub --body $webPrincipal")
        $verification = $cli.Calls.FindIndex([Predicate[string]]{ param($line) $line -match '^az ad app federated-credential list ' })
        $publication = $cli.Calls.FindIndex([Predicate[string]]{ param($line) $line -match '^gh variable set ' })
        $publication | Should -BeGreaterThan $verification
        $result.Output | Should -Not -Match 'not-a-real-password'
        $env:POSTGRES_ADMIN_PASSWORD | Should -BeNullOrEmpty
        $env:TECHHUB_PREVIEW_INVENTORY_CONFIRMED | Should -Be 'original-inventory'
        $env:TECHHUB_GRAPH_APPLICATION_INVENTORY_CONFIRMED | Should -Be 'original-graph'
        $env:TECHHUB_WEB_FEDERATED_PRINCIPAL_ID | Should -Be 'original-web'
        $env:NEWSLETTER_ACS_ENDPOINT | Should -Be 'https://original.example.test'
        $env:TEMP | Should -Be $savedEnv.TEMP
        $env:TMPDIR | Should -Be $savedEnv.TMPDIR
        @(Get-ChildItem (Join-Path $result.Sandbox '.tmp') -Directory) | Should -HaveCount 0
    }

    It 'Stops after a failed infrastructure deployment and restores local configuration' {
        $result = Start-IdentityCutover $deployParameters -InfrastructureExitCode 1

        $result.ExitCode | Should -Be 1
        @(Get-StubScriptCalls $result.Sandbox) | Should -Be @('Deploy-Infrastructure.ps1 -Mode deploy')
        @(Get-CliCalls $cli '^gh variable set ') | Should -HaveCount 0
        $env:POSTGRES_ADMIN_PASSWORD | Should -BeNullOrEmpty
        $env:TECHHUB_PREVIEW_INVENTORY_CONFIRMED | Should -Be 'original-inventory'
        $env:TECHHUB_GRAPH_APPLICATION_INVENTORY_CONFIRMED | Should -Be 'original-graph'
        $result.Output | Should -Not -Match 'cutover bootstrap completed'
    }

    It 'Does not publish a gate when federation setup fails' {
        $result = Start-IdentityCutover $deployParameters -FederationExitCode 1

        $result.ExitCode | Should -Be 1
        @(Get-CliCalls $cli '^gh variable set ') | Should -HaveCount 0
        $result.Output | Should -Not -Match 'cutover bootstrap completed'
    }

    It 'Rejects a mismatched federation <Field> before publishing' -TestCases @(
        @{ Field = 'issuer' }, @{ Field = 'subject' }, @{ Field = 'audiences' }
    ) {
        param($Field)
        $state.Trust.$Field = if ($Field -eq 'audiences') { @('incorrect-audience') } else { 'incorrect-value' }
        $result = Start-IdentityCutover $deployParameters

        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match 'federation'
        @(Get-CliCalls $cli '^gh variable set ') | Should -HaveCount 0
    }

    It 'Fails explicitly when GitHub refuses the verified Web gate update' {
        Add-CliRule $cli -Command gh -Match '^gh variable set ' -ExitCode 1
        $result = Start-IdentityCutover $deployParameters

        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match 'GitHub CLI'
        $result.Output | Should -Not -Match 'cutover bootstrap completed'
    }

    It 'Allows a rerun without preview attestations once the preview identity is absent' {
        $state.PreviewPresent = $false
        $result = Start-IdentityCutover @{ Mode = 'deploy'; Confirm = $false }

        $result.ExitCode | Should -Be 0
        @(Get-CliCalls $cli '^gh variable set ') | Should -HaveCount 1
    }

    It 'Does not claim cleanup success if preview still exists after Phase 1' {
        $state.PreviewStillPresent = $true
        $result = Start-IdentityCutover $deployParameters

        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match 'Preview identity still exists'
        @(Get-StubScriptCalls $result.Sandbox) | Should -Be @('Deploy-Infrastructure.ps1 -Mode deploy')
        @(Get-CliCalls $cli '^gh variable set ') | Should -HaveCount 0
    }

    It 'Rejects an application registration that does not match production configuration' {
        Add-CliRule $cli -Command az -Match '^az ad app list ' -Output (@(@{ appId = $webPrincipal; displayName = 'TechHub Production' }) | ConvertTo-Json -AsArray) -First
        $result = Start-IdentityCutover $deployParameters

        $result.ExitCode | Should -Be 1
        @(Get-StubScriptCalls $result.Sandbox) | Should -HaveCount 0
    }

    It 'Rejects ambiguous prefix matches before the legacy federation lookup can choose the wrong app' {
        $applications = @(
            @{ appId = $clientId; displayName = 'TechHub Production' }
            @{ appId = $webPrincipal; displayName = 'TechHub Production Other' }
        )
        Add-CliRule $cli -Command az -Match '^az ad app list ' -Output (ConvertTo-Json -InputObject $applications) -First
        $result = Start-IdentityCutover $deployParameters

        $result.ExitCode | Should -Be 1
        @(Get-StubScriptCalls $result.Sandbox) | Should -HaveCount 0
    }

    It 'Fails without fallback credentials when the existing password cannot be read' {
        Add-CliRule $cli -Command az -Match '^az keyvault secret show ' -ExitCode 1 -First
        $result = Start-IdentityCutover $deployParameters

        $result.ExitCode | Should -Be 1
        @(Get-StubScriptCalls $result.Sandbox) | Should -HaveCount 0
        $result.Output | Should -Match 'POSTGRES_ADMIN_PASSWORD|Key Vault'
    }

    It 'Preserves explicitly configured credentials and admin IPs without fetching replacements' {
        $env:POSTGRES_ADMIN_PASSWORD = 'operator-test-password'
        $env:ADMIN_IP_ADDRESSES = '5.6.7.8'
        $result = Start-IdentityCutover $deployParameters

        $result.ExitCode | Should -Be 0
        @(Get-CliCalls $cli '^az keyvault secret show |^gh variable get ADMIN_IP_ADDRESSES ') | Should -HaveCount 0
        $env:POSTGRES_ADMIN_PASSWORD | Should -Be 'operator-test-password'
        $env:ADMIN_IP_ADDRESSES | Should -Be '5.6.7.8'
        $result.Output | Should -Not -Match 'operator-test-password'
    }
}
