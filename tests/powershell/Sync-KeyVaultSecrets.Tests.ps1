Describe "Sync-KeyVaultSecrets" {
    BeforeAll {
        $scriptPath = Join-Path $PSScriptRoot "../../scripts/Sync-KeyVaultSecrets.ps1"
    }

    BeforeEach {
        . $PSScriptRoot/Initialize-BeforeEach.ps1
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

        It "Should have a KeyVaultName parameter defaulting to kv-techhub-prod" {
            $param = $paramBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -eq "KeyVaultName" }
            $param | Should -Not -BeNullOrEmpty
            $param.DefaultValue.Value | Should -Be "kv-techhub-prod"
        }

        It "Should not have a PostgresHost parameter (connection string managed by Bicep)" {
            $param = $paramBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -eq "PostgresHost" }
            $param | Should -BeNullOrEmpty
        }
    }

    Context "Key Vault firewall IP management" {
        It "Should call Invoke-RestMethod to detect the current IP" {
            $content = Get-Content $scriptPath -Raw
            $content | Should -Match "Invoke-RestMethod"
        }

        It "Should reference checkip.amazonaws.com for IP detection" {
            $content = Get-Content $scriptPath -Raw
            $content | Should -Match "checkip\.amazonaws\.com"
        }

        It "Should add the current IP to the Key Vault firewall before writing secrets" {
            $content = Get-Content $scriptPath -Raw
            $content | Should -Match "az keyvault network-rule add"
        }

        It "Should use fallback IP providers if the primary one fails" {
            $content = Get-Content $scriptPath -Raw
            # Primary and fallback providers must all be referenced
            $content | Should -Match "checkip\.amazonaws\.com"
            $content | Should -Match "api\.ipify\.org"
            $content | Should -Match "icanhazip\.com"
        }

        It "Should validate the IP response is a valid IPv4 address" {
            $content = Get-Content $scriptPath -Raw
            $content | Should -Match '\\d\{1,3\}'
        }

        It "Should remove the current IP from the Key Vault firewall in a finally block" {
            $content = Get-Content $scriptPath -Raw
            $tokens = $null
            $errors = $null
            $ast = [System.Management.Automation.Language.Parser]::ParseInput($content, [ref]$tokens, [ref]$errors)
            $errors.Count | Should -Be 0
            # Find the specific TryStatementAst whose TryBlock contains both the firewall rule add
            # and Set-KvSecret calls, and whose Finally contains the firewall rule remove.
            # Using AST is more precise than grepping for 'finally' — the script already has a
            # finally block in Set-KvSecret for temp-file cleanup, which would cause a false pass.
            $firewallCleanupTry = $ast.FindAll({
                param($node)
                if ($node -isnot [System.Management.Automation.Language.TryStatementAst]) { return $false }
                # TryStatementAst.Body is the try block; TryBlock is not a valid property name.
                if ($null -eq $node.Finally -or $null -eq $node.Body) { return $false }
                $tryText = $node.Body.Extent.Text
                $finallyText = $node.Finally.Extent.Text
                return $tryText -match 'az keyvault network-rule add' -and
                    $tryText -match 'Set-KvSecret' -and
                    $finallyText -match 'az keyvault network-rule remove'
            }, $true)
            @($firewallCleanupTry).Count | Should -BeGreaterThan 0
        }

        It "Should only remove the IP if it was added by this script" {
            $content = Get-Content $scriptPath -Raw
            # The removal should be guarded by an explicit if ($ipWasAdded) check
            $guardMatch = [regex]::Match($content, 'if\s*\(\s*\$ipWasAdded\s*\)')
            $guardMatch.Success | Should -BeTrue
            # And the removal command must appear after the guard
            $removeIndex = $content.IndexOf('az keyvault network-rule remove')
            $removeIndex | Should -BeGreaterThan $guardMatch.Index
        }

        It "Should not throw if IP removal fails in the finally block" {
            $tokens = $null
            $parseErrors = $null
            $ast = [System.Management.Automation.Language.Parser]::ParseFile($scriptPath, [ref]$tokens, [ref]$parseErrors)

            $firewallCleanupTry = $ast.FindAll({
                param($node)

                $node -is [System.Management.Automation.Language.TryStatementAst] -and
                $null -ne $node.Finally -and
                $node.Finally.Extent.Text -match 'az keyvault network-rule remove'
            }, $true) | Select-Object -First 1

            $firewallCleanupTry | Should -Not -BeNullOrEmpty

            $finallyText = $firewallCleanupTry.Finally.Extent.Text
            $finallyText | Should -Match "Write-Warning"
            $finallyText | Should -Not -Match '\bthrow\b'
        }
    }

    Context "Secret writing" {
        It "Should not write the database connection string secret (replaced by managed identity auth)" {
            $content = Get-Content $scriptPath -Raw
            $content | Should -Not -Match 'Set-KvSecret\s+-Name\s+[''"]?techhub-prod-db-connection-string[''"]?'
        }

        It "Should not write the AI API key secret (replaced by Cognitive Services OpenAI User RBAC)" {
            $content = Get-Content $scriptPath -Raw
            $content | Should -Not -Match 'Set-KvSecret\s+-Name\s+[''"]?techhub-prod-ai-api-key[''"]?'
        }

        It "Should not write the AAD client secret (replaced by the managed identity)" {
            $content = Get-Content $scriptPath -Raw
            $content | Should -Not -Match 'Set-KvSecret\s+-Name\s+[''"]?techhub-prod-aad-client-secret[''"]?'
            $content | Should -Not -Match 'AZURE_AD_CLIENT_SECRET'
        }

        It "Should write the GitHub Container Registry PAT" {
            $content = Get-Content $scriptPath -Raw
            $content | Should -Match "techhub-github-registry-token"
            $content | Should -Match "GHCR_PAT"
        }

        It "Should write the E2E rate-limit bypass token" {
            $content = Get-Content $scriptPath -Raw
            $content | Should -Match "techhub-prod-e2e-bypass-token"
            $content | Should -Match "E2E_BYPASS_TOKEN"
        }

        It "Should write the wildcard-hub-ms TLS certificate" {
            $content = Get-Content $scriptPath -Raw
            $content | Should -Match "wildcard-hub-ms"
            $content | Should -Match "WILDCARD_CERT_HUB_MS"
        }

        It "Should write the wildcard-xebia-ms TLS certificate" {
            $content = Get-Content $scriptPath -Raw
            $content | Should -Match "wildcard-xebia-ms"
            $content | Should -Match "WILDCARD_CERT_XEBIA_MS"
        }

        It "Should use a temp file to write secret values (prevents exposure in process args)" {
            $content = Get-Content $scriptPath -Raw
            $content | Should -Match "GetTempFileName"
            $content | Should -Match "--file"
        }
    }
}
