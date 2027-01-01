Describe 'Set-DatabaseLeastPrivilege' {
    BeforeAll {
        . $PSScriptRoot/TestHelpers.ps1
        $scriptPath = Join-Path $PSScriptRoot '../../scripts/Set-DatabaseLeastPrivilege.ps1'

        function New-State([string]$Role = 'true', [string]$Administrator = 'false', [string]$Flag = 'false', [string]$Create = 'true', [string]$Others = '0') {
            @("role=$Role", "administrator=$Administrator", "adminFlag=$Flag", "schemaCreate=$Create", "otherOwners=$Others")
        }

        function Start-Privilege([hashtable]$Parameters = @{}) {
            $arguments = @{ EntraUser = 'db-admins' }
            foreach ($name in $Parameters.Keys) { $arguments[$name] = $Parameters[$name] }
            Invoke-ScriptUnderTest $scriptPath $arguments
        }
    }

    BeforeEach {
        $savedEnv = Save-EnvironmentVariable @('PGPASSWORD', 'PGSSLMODE', 'PGSSLROOTCERT')
        $env:PGPASSWORD = 'original'
        $cli = New-CliFake
        Add-CliRule $cli 'az' '^az account get-access-token' 'token'
        Add-CliRule $cli 'az' '^az identity show' '11111111-1111-1111-1111-111111111111'
        # Each state query consumes the next state; the last one repeats.
        $db = [pscustomobject]@{
            States     = [System.Collections.Generic.Queue[object]]::new()
            Statements = [System.Collections.Generic.List[object]]::new()
            FailOn     = $null
        }
        Mock az { Invoke-CliFake -Fake $cli -Command 'az' -Arguments $args }
        # A plain function rather than a Pester mock, so the SQL piped into psql is visible.
        function psql {
            $sql = "$($input | Out-String)"
            $db.Statements.Add([pscustomobject]@{ Sql = $sql; Arguments = "$args"; Password = $env:PGPASSWORD; SslMode = $env:PGSSLMODE })
            if ($db.FailOn -and $sql -match $db.FailOn) { $global:LASTEXITCODE = 3; return }
            $global:LASTEXITCODE = 0
            if ($sql -match "SELECT 'role='") {
                if ($db.States.Count -gt 1) { $db.States.Dequeue() } else { $db.States.Peek() }
            }
        }
    }

    AfterEach { Restore-EnvironmentVariable $savedEnv }

    It 'Only reads by default, over verified TLS with the caller token, and restores the environment' {
        $db.States.Enqueue((New-State -Administrator 'true' -Flag 'true' -Others '14'))

        $result = Start-Privilege

        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'Least privilege is not in place'
        @($db.Statements) | Should -HaveCount 1
        $db.Statements[0].Sql | Should -Not -Match 'ALTER|GRANT|REVOKE|SECURITY LABEL'
        $db.Statements[0].Password | Should -Be 'token'
        $db.Statements[0].SslMode | Should -Be 'verify-full'
        $env:PGPASSWORD | Should -Be 'original'
    }

    It 'Applies ownership, revocation and the administrator flag in one transaction' {
        $db.States.Enqueue((New-State -Administrator 'true' -Flag 'true' -Create 'false' -Others '14'))
        $db.States.Enqueue((New-State))

        $result = Start-Privilege @{ Mode = 'apply'; Confirm = $false }

        $result.ExitCode | Should -Be 0
        $changes = @($db.Statements | Where-Object { $_.Sql -match 'BEGIN;' })
        $changes | Should -HaveCount 1
        $sql = $changes[0].Sql
        # Ownership can only move to a role that already has CREATE on the schema.
        $sql.IndexOf('GRANT CREATE ON SCHEMA public') | Should -BeLessThan $sql.IndexOf('OWNER TO')
        foreach ($part in 'OWNER TO', 'REVOKE azure_pg_admin', 'NOCREATEDB NOCREATEROLE', 'SECURITY LABEL', 'COMMIT;') {
            $sql | Should -Match $part
        }
        $sql | Should -Not -Match 'DROP '
        @(Get-CliCalls $cli '^az identity show') | Should -BeNullOrEmpty
    }

    It 'Creates a missing role from the managed identity before applying' {
        $db.States.Enqueue((New-State -Role 'false'))
        $db.States.Enqueue((New-State))

        $result = Start-Privilege @{ Mode = 'apply'; Confirm = $false }

        $result.ExitCode | Should -Be 0
        $create = @($db.Statements | Where-Object { $_.Sql -match 'pgaadauth_create_principal_with_oid' })
        $create | Should -HaveCount 1
        $create[0].Arguments | Should -Match '-d postgres'
        $create[0].Arguments | Should -Match 'oid=11111111-1111-1111-1111-111111111111'
        $create[0].Sql | Should -Match "'service', false, false"
    }

    It 'Fails when the role is still privileged afterwards (<Case>)' -ForEach @(
        @{ Case = 'administrator'; After = @{ Administrator = 'true' } }
        @{ Case = 'admin flag'; After = @{ Flag = 'true' } }
        @{ Case = 'foreign objects'; After = @{ Others = '1' } }
    ) {
        $db.States.Enqueue((New-State -Administrator 'true'))
        $db.States.Enqueue((New-State @After))

        $result = Start-Privilege @{ Mode = 'apply'; Confirm = $false }

        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match 'still not least privileged'
    }

    It 'Rollback restores administrator rights without moving ownership back' {
        $db.States.Enqueue((New-State))
        $db.States.Enqueue((New-State -Administrator 'true' -Flag 'true'))

        $result = Start-Privilege @{ Mode = 'rollback'; Confirm = $false }

        $result.ExitCode | Should -Be 0
        $sql = @($db.Statements | Where-Object { $_.Sql -match 'BEGIN;' })[0].Sql
        $sql | Should -Match 'GRANT azure_pg_admin'
        $sql | Should -Match 'CREATEDB CREATEROLE'
        $sql | Should -Not -Match 'OWNER TO'
    }

    It 'Changes nothing with WhatIf' {
        $db.States.Enqueue((New-State -Administrator 'true'))

        $result = Start-Privilege @{ Mode = 'apply'; WhatIf = $true }

        $result.ExitCode | Should -Be 0
        @($db.Statements) | Should -HaveCount 1
    }

    It 'Reports a failed statement and restores the environment' {
        $db.States.Enqueue((New-State -Administrator 'true'))
        $db.FailOn = 'BEGIN;'

        $result = Start-Privilege @{ Mode = 'apply'; Confirm = $false }

        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match 'psql failed'
        $env:PGPASSWORD | Should -Be 'original'
    }

    It 'Refuses to use the application role as its own administrator' {
        $result = Start-Privilege @{ EntraUser = 'id-techhub-prod' }

        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match 'independent'
        @($db.Statements) | Should -BeNullOrEmpty
    }

    It 'Fails without a database token' {
        Add-CliRule $cli 'az' '^az account get-access-token' -ExitCode 1 -First

        $result = Start-Privilege

        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match 'az login'
        @($db.Statements) | Should -BeNullOrEmpty
    }
}
