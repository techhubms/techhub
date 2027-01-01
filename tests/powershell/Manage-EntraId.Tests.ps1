Describe "Manage-EntraId" {
    BeforeAll {
        . $PSScriptRoot/TestHelpers.ps1
        $scriptPath = Join-Path $PSScriptRoot "../../scripts/Manage-EntraId.ps1"
    }

    Context "Script structure" {
        It "Should exist as a PowerShell script" {
            Test-Path $scriptPath | Should -BeTrue
        }

        It "Should have a valid script block" {
            $content = Get-Content $scriptPath -Raw
            $errors = $null
            [System.Management.Automation.Language.Parser]::ParseInput($content, [ref]$null, [ref]$errors)
            $errors.Count | Should -Be 0
        }

        It "Should set ErrorActionPreference to Stop" {
            $content = Get-Content $scriptPath -Raw
            $content | Should -Match '\$ErrorActionPreference\s*=\s*"Stop"'
        }

        It "Should set StrictMode" {
            $content = Get-Content $scriptPath -Raw
            $content | Should -Match 'Set-StrictMode\s+-Version\s+Latest'
        }
    }

    Context "Parameters" {
        BeforeAll {
            $ast = [System.Management.Automation.Language.Parser]::ParseFile(
                $scriptPath, [ref]$null, [ref]$null
            )
            $paramBlock = $ast.ParamBlock
        }

        It "Should have a mandatory Environment parameter" {
            $param = $paramBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -eq "Environment" }
            $param | Should -Not -BeNullOrEmpty
            $mandatory = $param.Attributes | Where-Object {
                $_.TypeName.Name -eq "Parameter" -and
                ($_.NamedArguments | Where-Object { $_.ArgumentName -eq "Mandatory" -and $_.Argument.Extent.Text -eq '$true' })
            }
            $mandatory | Should -Not -BeNullOrEmpty
        }

        It "Should validate Environment to localhost and production" {
            $param = $paramBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -eq "Environment" }
            $validateSet = $param.Attributes | Where-Object { $_.TypeName.Name -eq "ValidateSet" }
            $validateSet | Should -Not -BeNullOrEmpty
            $values = $validateSet.PositionalArguments | ForEach-Object { $_.Value }
            $values | Should -Be @("localhost", "production")
        }

        It "Should have an optional DisplayName parameter" {
            $param = $paramBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -eq "DisplayName" }
            $param | Should -Not -BeNullOrEmpty
        }

        It "Should have a WebPort parameter defaulting to 5003" {
            $param = $paramBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -eq "WebPort" }
            $param | Should -Not -BeNullOrEmpty
            $param.DefaultValue.Value | Should -Be 5003
        }

        It "Should have a SkipUserAssignment switch parameter" {
            $param = $paramBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -eq "SkipUserAssignment" }
            $param | Should -Not -BeNullOrEmpty
            $param.StaticType.Name | Should -Be "SwitchParameter"
        }

        It "Should have a RemoveExpired switch parameter" {
            $param = $paramBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -eq "RemoveExpired" }
            $param | Should -Not -BeNullOrEmpty
            $param.StaticType.Name | Should -Be "SwitchParameter"
        }
    }

    Context "Idempotent app registration" {
        BeforeAll {
            $content = Get-Content $scriptPath -Raw
        }

        It "Should check for existing app registrations before creating" {
            $content | Should -Match 'az ad app list'
        }

        It "Should reuse existing app registration when found" {
            # The script should look up existing apps and skip creation
            $content | Should -Match 'Found existing app registration'
        }

        It "Should only create a new app registration when none exists" {
            $content | Should -Match 'No existing app registration found'
            $content | Should -Match 'az ad app create'
        }
    }

    Context "Redirect URIs per environment" {
        BeforeAll {
            $content = Get-Content $scriptPath -Raw
        }

        It "Should configure localhost redirect URI with port" {
            $content | Should -Match 'localhost.*signin-oidc'
        }

        It "Should configure production redirect URIs for both domains" {
            $content | Should -Match 'tech\.hub\.ms/signin-oidc'
            $content | Should -Match 'tech\.xebia\.ms/signin-oidc'
        }
    }

    Context "Security requirements" {
        BeforeAll {
            $content = Get-Content $scriptPath -Raw
        }

        It "Should check Azure CLI authentication before proceeding" {
            $content | Should -Match 'az account show'
        }

        It "Should create service principal with assignment required" {
            $content | Should -Match 'appRoleAssignmentRequired.*true'
        }

        It "Should use single-tenant audience" {
            $content | Should -Match 'AzureADMyOrg'
        }

        It "Should expose an Admin.Access API scope" {
            $content | Should -Match 'Admin\.Access'
        }

        It "Should clean up temporary files used for JSON payloads" {
            $content | Should -Match 'Remove-Item.*-Force'
        }
    }

    Context "Localhost" {
        BeforeEach {
            $cli = New-CliFake
            Mock az { Invoke-CliFake -Fake $cli -Command 'az' -Arguments $args }

            Add-CliRule $cli 'az' '^az account show' '{"tenantId":"tenant-123","id":"subscription-123"}'
            Add-CliRule $cli 'az' '^az ad app list' '[{"appId":"client-123","id":"object-123"}]'
            Add-CliRule $cli 'az' '^az ad app credential list' '[]'
        }

        It "Creates no client secret or trust, and points at Setup-UserSecrets.ps1" {
            $result = Invoke-ScriptUnderTest $scriptPath @{ Environment = 'localhost' }

            $result.Error | Should -BeNullOrEmpty
            $result.ExitCode | Should -Be 0
            @(Get-CliCalls $cli '^az ad app (credential reset|federated-credential)') | Should -BeNullOrEmpty
            $result.Output | Should -Match 'Setup-UserSecrets\.ps1'
        }
    }

    Context "Production trusts the managed identity" {
        BeforeEach {
            $cli = New-CliFake
            $capturedParameters = @{ Json = $null }
            Mock az {
                if ("$args" -match 'federated-credential (create|update)') {
                    $capturedParameters.Json = Get-Content $args[$args.IndexOf('--parameters') + 1] -Raw | ConvertFrom-Json
                }
                Invoke-CliFake -Fake $cli -Command 'az' -Arguments $args
            }
            Mock gh { Invoke-CliFake -Fake $cli -Command 'gh' -Arguments $args }

            Add-CliRule $cli 'az' '^az account show' '{"tenantId":"tenant-123","id":"subscription-123"}'
            Add-CliRule $cli 'az' '^az ad app list' '[{"appId":"client-123","id":"object-123"}]'
            Add-CliRule $cli 'az' '^az identity show' 'principal-123'
            Add-CliRule $cli 'az' '^az ad app credential list' '[{"keyId":"old-key","displayName":"Old","endDateTime":"2020-01-01T00:00:00Z"},{"keyId":"valid-key","displayName":"Valid","endDateTime":"2099-01-01T00:00:00Z"}]'
            Add-CliRule $cli 'az' '^az ad app federated-credential list' '[]'
        }

        It "Creates the trust and no client secret" {
            $result = Invoke-ScriptUnderTest $scriptPath @{ Environment = 'production' }

            $result.Error | Should -BeNullOrEmpty
            $result.ExitCode | Should -Be 0
            @(Get-CliCalls $cli '^az identity show --name id-techhub-web-prod --resource-group rg-techhub-prod') | Should -HaveCount 1
            @(Get-CliCalls $cli '^az ad app federated-credential create --id client-123') | Should -HaveCount 1
            $capturedParameters.Json.name | Should -Be 'techhub-web-identity-v2'
            $capturedParameters.Json.issuer | Should -Be 'https://login.microsoftonline.com/tenant-123/v2.0'
            $capturedParameters.Json.subject | Should -Be 'principal-123'
            $capturedParameters.Json.audiences | Should -Be @('api://AzureADTokenExchange')
            @(Get-CliCalls $cli '^az ad app credential reset') | Should -BeNullOrEmpty
            @(Get-CliCalls $cli '^gh') | Should -BeNullOrEmpty
        }

        It "Changes nothing when the identity is already trusted" {
            Add-CliRule $cli 'az' '^az ad app federated-credential list' '[{"name":"techhub-web-identity-v2","issuer":"https://login.microsoftonline.com/tenant-123/v2.0","subject":"principal-123","audiences":["api://AzureADTokenExchange"]}]' -First

            $result = Invoke-ScriptUnderTest $scriptPath @{ Environment = 'production' }

            $result.ExitCode | Should -Be 0
            @(Get-CliCalls $cli '^az ad app federated-credential (create|update)') | Should -BeNullOrEmpty
        }

        It "Preserves the old trust while creating the new trust" {
            Add-CliRule $cli 'az' '^az ad app federated-credential list' '[{"name":"techhub-web-managed-identity","issuer":"https://login.microsoftonline.com/tenant-123/v2.0","subject":"old-principal","audiences":["api://AzureADTokenExchange"]}]' -First
            $result = Invoke-ScriptUnderTest $scriptPath @{ Environment = 'production' }
            $result.ExitCode | Should -Be 0
            @(Get-CliCalls $cli '^az ad app federated-credential create') | Should -HaveCount 1
            @(Get-CliCalls $cli '^az ad app federated-credential (update|delete)') | Should -BeNullOrEmpty
        }

        It "Updates the trust when its <Field> is wrong" -ForEach @(
            @{ Field = 'subject'; Trust = '{"name":"techhub-web-identity-v2","issuer":"https://login.microsoftonline.com/tenant-123/v2.0","subject":"old-principal","audiences":["api://AzureADTokenExchange"]}' }
            @{ Field = 'issuer'; Trust = '{"name":"techhub-web-identity-v2","issuer":"https://login.microsoftonline.com/other/v2.0","subject":"principal-123","audiences":["api://AzureADTokenExchange"]}' }
            @{ Field = 'audience'; Trust = '{"name":"techhub-web-identity-v2","issuer":"https://login.microsoftonline.com/tenant-123/v2.0","subject":"principal-123","audiences":["api://other"]}' }
        ) {
            Add-CliRule $cli 'az' '^az ad app federated-credential list' "[$Trust]" -First

            $result = Invoke-ScriptUnderTest $scriptPath @{ Environment = 'production' }

            $result.ExitCode | Should -Be 0
            @(Get-CliCalls $cli '^az ad app federated-credential update --id client-123 --federated-credential-id techhub-web-identity-v2') | Should -HaveCount 1
            $capturedParameters.Json.issuer | Should -Be 'https://login.microsoftonline.com/tenant-123/v2.0'
            $capturedParameters.Json.subject | Should -Be 'principal-123'
            $capturedParameters.Json.audiences | Should -Be @('api://AzureADTokenExchange')
        }

        It "Removes only expired client secrets with -RemoveExpired" {
            $result = Invoke-ScriptUnderTest $scriptPath @{ Environment = 'production'; RemoveExpired = $true }

            $result.ExitCode | Should -Be 0
            $deleted = @(Get-CliCalls $cli '^az ad app credential delete')
            $deleted | Should -HaveCount 1
            $deleted[0] | Should -Match 'old-key'
        }

        It "Exits 1 when <Step> fails" -ForEach @(
            @{ Step = 'the identity lookup'; Match = '^az identity show'; Message = "Could not find managed identity 'id-techhub-web-prod'" }
            @{ Step = 'listing the trust'; Match = '^az ad app federated-credential list'; Message = 'Failed to list federated credentials' }
            @{ Step = 'creating the trust'; Match = '^az ad app federated-credential create'; Message = 'Failed to save federated credential' }
        ) {
            Add-CliRule $cli 'az' $Match 'denied' -ExitCode 1 -First

            $result = Invoke-ScriptUnderTest $scriptPath @{ Environment = 'production' }

            $result.ExitCode | Should -Be 1
            $result.Output | Should -Match $Message
        }
    }
}
