using module ../../scripts/TechHubRunner.psm1

Describe "AppHost startup diagnostics" {
    InModuleScope TechHubRunner {
        BeforeEach {
            $state = [pscustomobject]@{
                ScriptBlock = $null
                ArgumentList = $null
                DotnetExitCode = 0
                SuppressCliRunHook = $null
            }
            Mock Start-Job {
                param($Name, $ScriptBlock, $ArgumentList)
                $state.ScriptBlock = $ScriptBlock
                $state.ArgumentList = $ArgumentList
                return 'watcher-job'
            }
            Mock dotnet {
                $state.SuppressCliRunHook = $env:ASPIRE_SUPPRESS_CLI_RUN_HOOK
                $global:LASTEXITCODE = $state.DotnetExitCode
                'AppHost test output'
            }
        }

        It "launches the watcher directly and records its output and exit code" {
            $logPath = Join-Path $TestDrive 'console.log'
            $previousHook = $env:ASPIRE_SUPPRESS_CLI_RUN_HOOK
            try {
                $job = Start-AppHostWatch -WorkingDirectory $TestDrive -Project 'AppHost.csproj' `
                    -LaunchProfile Development -Configuration Debug -LogPath $logPath
                $job | Should -Be 'watcher-job'
                $arguments = $state.ArgumentList

                & $state.ScriptBlock @arguments

                $state.SuppressCliRunHook | Should -Be 'true'
                $log = Get-Content $logPath -Raw
                $log | Should -Match 'AppHost test output'
                $log | Should -Match 'exited with code 0'
            }
            finally {
                $env:ASPIRE_SUPPRESS_CLI_RUN_HOOK = $previousHook
            }
        }

        It "records nonzero watcher exits and fails the job" {
            $logPath = Join-Path $TestDrive 'console.log'
            $state.DotnetExitCode = 7
            $previousHook = $env:ASPIRE_SUPPRESS_CLI_RUN_HOOK
            try {
                Start-AppHostWatch -WorkingDirectory $TestDrive -Project 'AppHost.csproj' `
                    -LaunchProfile Development -Configuration Debug -LogPath $logPath
                $arguments = $state.ArgumentList

                { & $state.ScriptBlock @arguments } | Should -Throw '*exited with code 7*'

                Get-Content $logPath -Raw | Should -Match 'exited with code 7'
            }
            finally {
                $env:ASPIRE_SUPPRESS_CLI_RUN_HOOK = $previousHook
            }
        }

        It "saves failed job reasons and prints complete console logs before cleanup" {
            $logPath = Join-Path $TestDrive 'console.log'
            Set-Content $logPath "first startup line`nlast startup line"
            $job = [pscustomobject]@{
                Id = 42
                State = 'Failed'
                JobStateInfo = [pscustomobject]@{ Reason = 'AppHost crashed' }
                ChildJobs = @([pscustomobject]@{ Error = @('child job error') })
            }
            Mock Write-Host { }

            Write-StartupDiagnostics -LogDirectory $TestDrive -StartupJobs @($job)

            $diagnostics = Get-Content (Join-Path $TestDrive 'startup-diagnostics.log') -Raw
            $diagnostics | Should -Match 'Failed'
            $diagnostics | Should -Match 'AppHost crashed'
            $diagnostics | Should -Match 'child job error'
            $diagnostics | Should -Match 'first startup line'
            $diagnostics | Should -Match 'last startup line'
            Should -Invoke Write-Host -ParameterFilter { $Object -eq 'last startup line' }
        }
    }
}

Describe "Start-PostgresContainer" {
    BeforeEach {
        $state = [pscustomobject]@{
            UpCalls = 0
            RemoveCalls = 0
            Failure = ''
            RemoveExitCode = 0
        }
        Mock docker -ModuleName TechHubRunner {
            if ($args[0] -eq 'inspect') {
                $global:LASTEXITCODE = 0
                return 'running healthy'
            }
            if ($args[1] -eq 'rm') {
                $state.RemoveCalls++
                $global:LASTEXITCODE = $state.RemoveExitCode
                return
            }
            $state.UpCalls++
            if ($state.UpCalls -eq 1) {
                $global:LASTEXITCODE = 1
                return $state.Failure
            }
            $global:LASTEXITCODE = 0
        }
    }

    It "does not remove the container after an unrelated Compose failure" {
        $state.Failure = 'failed to pull image: network unavailable'

        $result = Start-PostgresContainer

        $result | Should -BeFalse
        $state.UpCalls | Should -Be 1
        $state.RemoveCalls | Should -Be 0
    }

    It "recreates the container after the recognized RWLayer failure" {
        $state.Failure = 'RWLayer of container abc is unexpectedly nil'

        $result = Start-PostgresContainer

        $result | Should -BeTrue
        $state.UpCalls | Should -Be 2
        $state.RemoveCalls | Should -Be 1
    }

    It "does not retry startup when removal fails" {
        $state.Failure = 'RWLayer of container abc is unexpectedly nil'
        $state.RemoveExitCode = 1

        $result = Start-PostgresContainer

        $result | Should -BeFalse
        $state.UpCalls | Should -Be 1
        $state.RemoveCalls | Should -Be 1
    }
}
