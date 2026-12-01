using module ../../scripts/TechHubRunner.psm1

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
