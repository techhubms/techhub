Describe 'Remove-OldContainerImages' {
    BeforeAll {
        . $PSScriptRoot/TestHelpers.ps1
        $scriptPath = Join-Path $PSScriptRoot '../../scripts/Remove-OldContainerImages.ps1'

        function New-Version {
            param([int]$Id, [string]$Name, [double]$AgeHours, [string[]]$Tags = @())
            @{
                id         = $Id
                name       = $Name
                created_at = (Get-Date).ToUniversalTime().AddHours(-$AgeHours).ToString('o')
                metadata   = @{ container = @{ tags = @($Tags) } }
            } | ConvertTo-Json -Depth 5 -Compress
        }

        function Add-Manifest {
            param($Fake, [string]$Name, [string[]]$Children)
            $manifest = @{ manifests = @($Children | ForEach-Object { @{ digest = $_ } }) } | ConvertTo-Json -Depth 5
            Add-CliRule $Fake -Command 'docker' -Match "@$($Name)$" -Output $manifest -First
        }

        function Get-DeletedIds {
            param($Fake)
            @(Get-CliCalls $Fake '--method DELETE' | ForEach-Object { [int]($_ -replace '^.*/versions/(\d+).*$', '$1') } | Sort-Object)
        }
    }

    BeforeEach {
        $cli = New-CliFake
        Mock gh { Invoke-CliFake -Fake $cli -Command 'gh' -Arguments $args }
        Mock docker { Invoke-CliFake -Fake $cli -Command 'docker' -Arguments $args }
        Mock Start-Sleep { }
        Add-CliRule $cli -Command 'docker' -Match 'inspect' -Output '{}'
    }

    It 'Keeps old manifests that a recent untagged list still points to' {
        Add-CliRule $cli -Command 'gh' -Match '--paginate' -Output @(
            New-Version 1 'sha256:untagged-list' 1
            New-Version 2 'sha256:reused' 100
            New-Version 3 'sha256:orphan' 100
        )
        Add-Manifest $cli 'sha256:untagged-list' @('sha256:reused')

        Invoke-ScriptUnderTest $scriptPath @{ PackageName = 'app' } | Out-Null

        Get-DeletedIds $cli | Should -Be @(3)
    }

    It 'Deletes old images and orphaned manifests but keeps what the newest images consist of' {
        Add-CliRule $cli -Command 'gh' -Match '--paginate' -Output @(
            New-Version 1 'sha256:old' 100 @('t1')
            New-Version 2 'sha256:old-child' 100
            New-Version 3 'sha256:new' 50 @('t3')
            New-Version 4 'sha256:new-child' 50
            New-Version 5 'sha256:middle' 70 @('t2')
            New-Version 6 'sha256:middle-child' 70
            New-Version 7 'sha256:orphan' 60
        )
        Add-Manifest $cli 'sha256:new' @('sha256:new-child')
        Add-Manifest $cli 'sha256:middle' @('sha256:middle-child')

        $result = Invoke-ScriptUnderTest $scriptPath @{ PackageName = 'app'; KeepCount = 2 }

        $result.Error | Should -BeNullOrEmpty
        Get-DeletedIds $cli | Should -Be @(1, 2, 7)
    }

    It 'Keeps everything created recently, beyond the newest count' {
        Add-CliRule $cli -Command 'gh' -Match '--paginate' -Output @(
            New-Version 1 'sha256:a' 1 @('t3')
            New-Version 2 'sha256:b' 2 @('t2')
            New-Version 3 'sha256:b-child' 2
            New-Version 4 'sha256:c' 30 @('t1')
        )
        Add-Manifest $cli 'sha256:a' @()
        Add-Manifest $cli 'sha256:b' @('sha256:b-child')

        Invoke-ScriptUnderTest $scriptPath @{ PackageName = 'app'; KeepCount = 1 } | Out-Null

        Get-DeletedIds $cli | Should -Be @(4)
    }

    It 'Deletes nothing when a kept image cannot be read' {
        Add-CliRule $cli -Command 'gh' -Match '--paginate' -Output @(
            New-Version 1 'sha256:new' 50 @('t2')
            New-Version 2 'sha256:old' 100 @('t1')
        )
        Add-CliRule $cli -Command 'docker' -Match 'inspect' -ExitCode 1 -First

        $result = Invoke-ScriptUnderTest $scriptPath @{ PackageName = 'app'; KeepCount = 1 }

        $result.Error.Exception.Message | Should -Match 'Could not read image'
        Get-DeletedIds $cli | Should -BeNullOrEmpty
    }

    It 'Still reads the kept images with -WhatIf, and deletes nothing' {
        Add-CliRule $cli -Command 'gh' -Match '--paginate' -Output @(
            New-Version 1 'sha256:new' 50 @('t2')
            New-Version 2 'sha256:old' 100 @('t1')
        )
        Add-Manifest $cli 'sha256:new' @()

        Invoke-ScriptUnderTest $scriptPath @{ PackageName = 'app'; KeepCount = 1; WhatIf = $true } | Out-Null

        @(Get-CliCalls $cli 'inspect .*@sha256:new$') | Should -HaveCount 1
        Get-DeletedIds $cli | Should -BeNullOrEmpty
    }

    It 'Fails after trying every version when a deletion is refused' {
        Add-CliRule $cli -Command 'gh' -Match '--paginate' -Output @(
            New-Version 1 'sha256:new' 50 @('t3')
            New-Version 2 'sha256:old' 100 @('t2')
            New-Version 3 'sha256:older' 200 @('t1')
        )
        Add-Manifest $cli 'sha256:new' @()
        Add-CliRule $cli -Command 'gh' -Match '--method DELETE' -ExitCode 1

        $result = Invoke-ScriptUnderTest $scriptPath @{ PackageName = 'app'; KeepCount = 1 }

        $result.Error.Exception.Message | Should -Match '2 version\(s\) could not be deleted'
        Get-DeletedIds $cli | Should -Be @(2, 3)
    }
}
