#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Tech Hub PowerShell Module - Provides the Run and Stop-Servers functions for easy development workflow.

.DESCRIPTION
    This module exports the 'Run' and 'Stop-Servers' functions which provide a convenient way to build, test,
    and run the Tech Hub .NET application. It wraps the functionality into
    reusable PowerShell functions that auto-load in terminal sessions.

.NOTES
    Author: Tech Hub Team
    Requires: .NET 11 SDK, PowerShell 7+
#>

# ============================================================================
# MODULE-LEVEL EXPORTED FUNCTIONS
# ============================================================================

# Stop all servers and clean up ports
function Stop-Servers {
    <#
    .SYNOPSIS
        Stops all servers (both dotnet processes and Docker containers) but preserves PostgreSQL.
    
    .DESCRIPTION
        Comprehensive cleanup function that stops everything except PostgreSQL:
        - Kills any processes using server ports (5001, 5003)
        - Stops Docker containers for api/web (preserves postgres)
        Always safe to call.
    
    .PARAMETER Silent
        Suppress output messages
    
    .EXAMPLE
        Stop-Servers
        Stop all running servers and containers (postgres stays running)
    
    .EXAMPLE
        Stop-Servers -Silent
        Stop all running servers without output messages
    #>
    param(
        [switch]$Silent
    )
    
    # Color output helpers (module-level)
    $writeInfo = {
        param([string]$Message)
        Write-Host "  $Message" -ForegroundColor Gray
    }
    
    $writeSuccess = {
        param([string]$Message)
        Write-Host "✓ $Message" -ForegroundColor Green
    }

    Stop-OrphanedTestProcesses -Silent:$Silent
    
    # Stop Docker app containers but preserve postgres (safe to call even if not running)
    docker compose stop api web 2>&1 | Out-Null
    docker compose rm -f api web 2>&1 | Out-Null

    # Kill any processes on our ports
    $ports = @(5001, 5003)
    $stoppedAny = $false
    
    foreach ($port in $ports) {
        $processIds = lsof -ti ":$port" 2>$null
        if ($processIds) {
            $stoppedAny = $true
            foreach ($pidToKill in $processIds) {
                if (-not $Silent) {
                    & $writeInfo "  Killing process on port $port (PID: $pidToKill)"
                }
                kill -9 $pidToKill 2>$null
            }
        }
    }
    
    # Kill Aspire AppHost/Api/Web processes (dotnet watch/run wrappers and native apphosts) that
    # may survive a previous session and keep holding ports such as the Aspire dashboard (18891)
    # Only processes that belong to this checkout are stopped, so another running checkout is left alone.
    $repoRoot = (Split-Path $PSScriptRoot -Parent).TrimEnd('/') + '/'
    $isInThisRepo = {
        param([int]$ProcessId, [string]$CommandArgs)
        if ($CommandArgs.Contains($repoRoot)) { return $true }
        foreach ($link in "/proc/$ProcessId/cwd", "/proc/$ProcessId/exe") {
            $target = readlink -f $link 2>$null
            if ($target -and "$target/".StartsWith($repoRoot)) { return $true }
        }
        return $false
    }

    $serverPids = @()
    foreach ($line in (ps -eo 'pid=,comm=,args=')) {
        if ($line -notmatch '^\s*(\d+)\s+(\S+)\s+(.*)$') { continue }
        $procId = [int]$Matches[1]
        $comm = $Matches[2]
        $cmdArgs = $Matches[3]
        if ($procId -eq $PID -or $cmdArgs -match 'vscode-server') { continue }
        if (($comm -match '^TechHub\.(AppHost|Api|Web)$' -or
            ($comm -eq 'dotnet' -and $cmdArgs -match '--project\s+\S*/src/TechHub\.(AppHost|Api|Web)/')) -and
            (& $isInThisRepo $procId $cmdArgs)) {
            $serverPids += $procId
        }
    }

    if ($serverPids.Count -gt 0) {
        $stoppedAny = $true
        foreach ($pidToKill in $serverPids) {
            if (-not $Silent) {
                & $writeInfo "  Killing server process (PID: $pidToKill)"
            }
            kill -TERM $pidToKill 2>$null
        }
        Start-Sleep -Milliseconds 1500
        foreach ($pidToKill in $serverPids) {
            if (Test-Path "/proc/$pidToKill") {
                kill -9 $pidToKill 2>$null
            }
        }
    }

    if ($stoppedAny) {
        # Brief wait to ensure ports are released
        Start-Sleep -Milliseconds 300
        if (-not $Silent) {
            & $writeSuccess "Server cleanup completed"
        }
    }
}

function Start-McpInspector {
    <#
    .SYNOPSIS
        Starts the MCP Inspector to test the local Tech Hub MCP server.

    .DESCRIPTION
        Runs 'npx @modelcontextprotocol/inspector@2.10.1' (pinned for reproducible runs) with the local
        dev certificate trusted and without auto-opening a browser. Both environment variables are
        restored when the inspector exits so they don't leak into the terminal session.

    .EXAMPLE
        Start-McpInspector
    #>
    param()

    $previousExtraCaCerts = $env:NODE_EXTRA_CA_CERTS
    $previousAutoOpen = $env:MCP_AUTO_OPEN_ENABLED

    try {
        $env:NODE_EXTRA_CA_CERTS = "/usr/local/share/ca-certificates/aspnet/https.crt"
        $env:MCP_AUTO_OPEN_ENABLED = "false"
        npx @modelcontextprotocol/inspector@2.10.1
    }
    finally {
        $env:NODE_EXTRA_CA_CERTS = $previousExtraCaCerts
        $env:MCP_AUTO_OPEN_ENABLED = $previousAutoOpen
    }
}

function Start-AppHostWatch {
    param(
        [Parameter(Mandatory)][string]$WorkingDirectory,
        [Parameter(Mandatory)][string]$Project,
        [Parameter(Mandatory)][string]$LaunchProfile,
        [Parameter(Mandatory)][string]$Configuration,
        [Parameter(Mandatory)][string]$LogPath
    )

    Start-Job -Name TechHub-AppHost -ScriptBlock {
        param($dir, $project, $launchProfile, $config, $logPath)
        $ErrorActionPreference = 'Stop'
        Set-StrictMode -Version Latest
        & {
            try {
                Set-Location $dir
                # Keep watch attached to AppHost instead of a CLI waiting for a second process.
                $env:ASPIRE_SUPPRESS_CLI_RUN_HOOK = 'true'
                $started = [TimeZoneInfo]::ConvertTimeBySystemTimeZoneId([DateTimeOffset]::Now, 'Europe/Brussels')
                Write-Output "[$($started.ToString('o'))] Starting AppHost directly under dotnet watch (CLI run hook disabled)."
                Write-Output "Project: $project; profile: $launchProfile; configuration: $config"
                Write-Output "Watcher job PID: $PID; working directory: $dir"
                & dotnet watch --project $project --no-restore --launch-profile $launchProfile --configuration $config
                $exitCode = $LASTEXITCODE
                Write-Output "AppHost watcher exited with code $exitCode."
                if ($exitCode -ne 0) {
                    throw "AppHost watcher exited with code $exitCode."
                }
            }
            catch {
                Write-Output "AppHost watcher failed: $($_.Exception)"
                Write-Output $_.ScriptStackTrace
                throw
            }
        } *> $logPath
    } -ArgumentList $WorkingDirectory, $Project, $LaunchProfile, $Configuration, $LogPath
}

function Write-StartupDiagnostics {
    param(
        [Parameter(Mandatory)][string]$LogDirectory,
        [Parameter()][object[]]$StartupJobs = @()
    )

    & {
        $now = [TimeZoneInfo]::ConvertTimeBySystemTimeZoneId([DateTimeOffset]::Now, 'Europe/Brussels')
        Write-Output "Startup diagnostics ($($now.ToString('o')))"
        foreach ($job in $StartupJobs) {
            Write-Output "Job $($job.Id): $($job.State)"
            if ($job.JobStateInfo.Reason) {
                Write-Output "Failure: $($job.JobStateInfo.Reason)"
            }
            foreach ($child in $job.ChildJobs) {
                foreach ($jobError in $child.Error) {
                    Write-Output "Job error: $jobError"
                }
            }
        }
        foreach ($name in 'console.log', 'api-console.log', 'web-console.log') {
            $path = Join-Path $LogDirectory $name
            if (Test-Path $path) {
                Write-Output "--- $path ---"
                Get-Content $path
            }
        }
        Write-Output 'Aspire CLI diagnostics (if invoked) are also available in ~/.aspire/logs/.'
    } | Tee-Object -FilePath (Join-Path $LogDirectory 'startup-diagnostics.log') |
        ForEach-Object { Write-Host $_ -ForegroundColor Gray }
}

function Start-PostgresContainer {
    <#
    .SYNOPSIS
        Starts the local docker-compose PostgreSQL container and waits until it is healthy.

    .DESCRIPTION
        Ensures the bind-mounted data directory (.databases/postgres) exists, runs
        'docker compose up -d postgres' and polls the container health status until it is
        healthy. Safe to call when the container is already running.

        When the dev container stops, its Docker-in-Docker daemon is killed without stopping
        PostgreSQL. After that, Docker can fail to start the old container with
        "RWLayer of container ... is unexpectedly nil". For that error only, the container is
        removed and recreated once. This is safe because the data lives in the bind mount.

    .PARAMETER TimeoutSeconds
        Maximum number of seconds to wait for the container to become healthy (default 30).

    .OUTPUTS
        [bool] $true when PostgreSQL is healthy, $false when it did not become healthy in time.

    .EXAMPLE
        Start-PostgresContainer
    #>
    param(
        [int]$TimeoutSeconds = 30
    )

    $workspaceRoot = Split-Path $PSScriptRoot -Parent
    $postgresDir = Join-Path (Join-Path $workspaceRoot ".databases") "postgres"
    if (-not (Test-Path $postgresDir)) {
        New-Item -Path $postgresDir -ItemType Directory -Force | Out-Null
    }

    Write-Host "  Ensuring PostgreSQL container is running..." -ForegroundColor Gray
    $composeOutput = docker compose up -d postgres 2>&1
    if ($LASTEXITCODE -ne 0) {
        if (($composeOutput -join "`n") -notmatch 'RWLayer of container .+ is unexpectedly nil') {
            Write-Host "✗ Failed to start the PostgreSQL container:" -ForegroundColor Red
            $composeOutput | ForEach-Object { Write-Host "    $_" -ForegroundColor Red }
            return $false
        }

        Write-Host "  Could not start the existing PostgreSQL container, recreating it (data is kept):" -ForegroundColor Yellow
        $composeOutput | ForEach-Object { Write-Host "    $_" -ForegroundColor Gray }
        $removeOutput = docker compose rm --force --stop postgres 2>&1
        if ($LASTEXITCODE -ne 0) {
            Write-Host "✗ Failed to remove the PostgreSQL container:" -ForegroundColor Red
            $removeOutput | ForEach-Object { Write-Host "    $_" -ForegroundColor Red }
            return $false
        }
        $removeOutput | ForEach-Object { Write-Host "    $_" -ForegroundColor Gray }
        $composeOutput = docker compose up -d postgres 2>&1
        if ($LASTEXITCODE -ne 0) {
            Write-Host "✗ Failed to start the PostgreSQL container:" -ForegroundColor Red
            $composeOutput | ForEach-Object { Write-Host "    $_" -ForegroundColor Red }
            return $false
        }
    }

    for ($attempt = 1; $attempt -le $TimeoutSeconds; $attempt++) {
        $state = docker inspect --format='{{.State.Status}} {{.State.Health.Status}}' techhub-postgres 2>$null
        if ($state -eq "running healthy") {
            Write-Host "  PostgreSQL is ready" -ForegroundColor Gray
            return $true
        }
        if ($state -match '^(exited|dead) ') {
            Write-Host "✗ PostgreSQL container stopped while starting ($state). Last log lines:" -ForegroundColor Red
            docker logs --tail 20 techhub-postgres 2>&1 | ForEach-Object { Write-Host "    $_" -ForegroundColor Gray }
            return $false
        }
        Start-Sleep -Seconds 1
    }

    Write-Host "✗ PostgreSQL container failed to become healthy within ${TimeoutSeconds}s. Last log lines:" -ForegroundColor Red
    docker logs --tail 20 techhub-postgres 2>&1 | ForEach-Object { Write-Host "    $_" -ForegroundColor Gray }
    return $false
}
# Stop all orphaned test-related processes (browsers, test runners)
function Stop-AllOrphanedProcesses {
    param(
        [switch]$Silent
    )
    
    $cleanedAny = $false
    
    # Kill orphaned Playwright/Chromium processes
    # Use simpler name-based matching to avoid CommandLine hangs
    $playwrightProcesses = Get-Process -Name "chromium", "chrome", "headless_shell" -ErrorAction SilentlyContinue
    if ($playwrightProcesses) {
        if (-not $Silent) {
            Write-Host "  Killing orphaned browser processes:" -ForegroundColor Gray
        }
        $playwrightProcesses | ForEach-Object { 
            if (-not $Silent) {
                Write-Host ("    - PID {0}: {1}" -f $_.Id, $_.ProcessName) -ForegroundColor Gray
            }
            try { Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue } catch { }
        }
        $cleanedAny = $true
    }
    
    # Kill orphaned vstest/testhost processes
    $testProcesses = Get-Process -Name "testhost", "vstest" -ErrorAction SilentlyContinue
    if ($testProcesses) {
        if (-not $Silent) {
            Write-Host "  Killing orphaned test processes:" -ForegroundColor Gray
        }
        $testProcesses | ForEach-Object { 
            if (-not $Silent) {
                Write-Host ("    - PID {0}: {1}" -f $_.Id, $_.ProcessName) -ForegroundColor Gray
            }
            try { Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue } catch { }
        }
        $cleanedAny = $true
    }
    
    # Kill orphaned TEST processes only (vstest, testhost in command line)
    # DO NOT kill MSBuild workers - they might be from active dotnet watch/build!
    # SKIP VS Code extension processes (parent is ServiceHost/Controller/LanguageServer)
    $dotnetProcesses = Get-Process -Name "dotnet" -ErrorAction SilentlyContinue
    if ($dotnetProcesses) {
        foreach ($proc in $dotnetProcesses) {
            try {
                # Get command line to check if it's a test process
                $cmdLine = cat "/proc/$($proc.Id)/cmdline" 2>$null | tr '\0' ' '
                
                # Skip VS Code processes
                if ($cmdLine -match "vscode-server|csdevkit|csharp") {
                    continue
                }
                
                # ONLY kill if it's a test-related process (vstest, testhost, dotnet test)
                # DO NOT kill MSBuild workers, build processes, or watch processes
                if ($cmdLine -match "vstest|testhost|dotnet.*test|TechHub\..*\.Tests") {
                    if (-not $Silent) {
                        $parentPid = ps -o ppid= -p $proc.Id 2>$null | ForEach-Object { $_.Trim() }
                        Write-Host ("  Killing orphaned test process: PID {0} (Parent: {1})" -f $proc.Id, $parentPid) -ForegroundColor Gray
                    }
                    kill -9 $proc.Id 2>$null
                    $cleanedAny = $true
                }
            }
            catch {
                # Process might have already exited - that's OK
            }
        }
    }
    
    return $cleanedAny
}

# Stop orphaned test processes (browsers, testhost, vstest)
# Call at start to clean up from previous runs, and for cleanup between test iterations
# Does NOT touch server processes - those are managed by Stop-Servers
function Stop-OrphanedTestProcesses {
    param(
        [switch]$Silent
    )
    
    if (-not $Silent) {
        Write-Host "`n==> Cleaning up orphaned test processes" -ForegroundColor Cyan
    }
    
    $cleanedAny = $false
    
    # Note: Log files are NOT cleaned up here
    # They are only removed when servers are actually (re)started in Start-AppHost
    
    # Kill orphaned processes by name/command (browsers, test runners)
    # DO NOT kill server processes - smart restart logic handles that
    if (Stop-AllOrphanedProcesses -Silent:$Silent) {
        $cleanedAny = $true
    }
    
    # Brief pause to let OS release resources
    if ($cleanedAny) {
        Start-Sleep -Milliseconds 300
    }
    
    if (-not $Silent) {
        if ($cleanedAny) {
            Write-Host "✓ Cleanup completed" -ForegroundColor Green
        }
        else {
            Write-Host "  No orphaned processes found" -ForegroundColor Gray
        }
    }
}


function Run {
    <#
    .SYNOPSIS
        Runs the Tech Hub application (API + Web) with various options.

    .DESCRIPTION
        This function provides a convenient way to build, test, and run the Tech Hub .NET application
        from the command line. It supports cleaning, building, testing, and running both the API
        and Web projects. Uses .NET Aspire for orchestration, service discovery, and observability.

    .PARAMETER Clean
        Explicitly clean build artifacts (bin/obj directories) before building.
        By default, Run does NOT clean - only use when dependencies change.

    .PARAMETER WithoutTests
        Skip all tests and start servers directly (for debugging or interactive development).

    .PARAMETER BuildOnly
        Build only, then exit (don't run tests or start servers).

    .PARAMETER TestProject
        Scope tests to a specific project (e.g., "TechHub.Web.Tests", "TechHub.Api.Tests", "E2E.Tests", "powershell", "javascript").
        E2E tests run Playwright browser tests against local servers.
        Can be combined with -TestName to further filter tests.

    .PARAMETER TestName
        Scope tests by name pattern (e.g., "SectionCard", "Repository").
        Uses dotnet test --filter with FullyQualifiedName~pattern.
        Can be combined with -TestProject to scope to specific project.

    .PARAMETER Environment
        The ASP.NET Core environment to use (Development, Production, Staging).
        Defaults to Development.
        
        Production/Staging mode:
        - Runs 'dotnet publish' to create optimized deployment artifacts
        - Executes from published DLLs (same as real production deployment)
        - Tests bundled/minified CSS, optimized assemblies, trimmed code
        - Published output stored in .tmp/publish/ (excluded from git)
        - Mimics actual Azure App Service deployment

    .EXAMPLE
        Run
        Default: Build (no clean), run all tests, then start servers for development.

    .EXAMPLE
        Run -Clean
        Clean build: Remove bin/obj, build, run all tests, then start servers.

    .EXAMPLE
        Run -WithoutTests
        Build and start servers without running tests (for debugging or quick start).

    .EXAMPLE
        Run -TestProject TechHub.Web.Tests
        Build, run only Web component tests, then keep servers running.

    .EXAMPLE
        Run -TestName SectionCard
        Build, run all tests matching "SectionCard" pattern, then keep servers running.

    .EXAMPLE
        Run -TestProject TechHub.E2E.Tests -TestName Navigation
        Build, run Playwright tests matching "Navigation" pattern against local servers.

    .PARAMETER RepeatTests
        Run the selected tests N times without rebuilding or restarting servers between runs (default: 1).
        Useful for investigating flaky tests: build and start servers once, then repeat the test suite.
        Each run reports pass/fail individually; a final summary shows total runs passed/failed.
        Works with -TestProject and -TestName to target specific tests.

    .PARAMETER NetworkProfile
        Apply a network throttle profile to E2E tests without having to set environment variables manually.
        Sets E2E_NETWORK_THROTTLE for the duration of the run, then restores the previous value.
        Valid values: fast3g, slow3g, regular4g, ci, wan.
          fast3g     = Fast 3G (562 Kbps down, 150ms latency)
          slow3g     = Slow 3G (400 Kbps down, 400ms latency)
          regular4g  = Regular 4G (4 Mbps down, 20ms latency)
          ci         = CI runner conditions (CPU throttle only, no network throttle)
          wan        = Remote deployment latency (150ms latency, unlimited bandwidth) — closest to PR preview E2E
        Only applies to E2E tests. Has no effect on unit/integration tests.

    .EXAMPLE
        Run -Environment Production -WithoutTests
        Publish and run in Production mode (tests real deployment artifacts).

    .EXAMPLE
        Run -TestProject E2E -TestName BackNavigation -RepeatTests 5
        Build once, start servers once, then run the BackNavigation E2E tests 5 times.

    .EXAMPLE
        Run -TestProject E2E -NetworkProfile slow3g
        Run all E2E tests with Slow 3G network throttling.

    .EXAMPLE
        Run -TestProject E2E -TestName BackNavigation -NetworkProfile slow3g -RepeatTests 5
        Run the BackNavigation E2E tests 5 times with Slow 3G throttling.
    #>
    
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $false)]
        [switch]$Help,

        [Parameter(Mandatory = $false)]
        [switch]$Clean,
    
        [Parameter(Mandatory = $false)]
        [switch]$WithoutTests,
    
        [Parameter(Mandatory = $false)]
        [switch]$BuildOnly,

        [Parameter(Mandatory = $false)]
        [string]$TestProject,

        [Parameter(Mandatory = $false)]
        [string]$TestName,

        [Parameter(Mandatory = $false)]
        [ValidateSet("Development", "Production", "Staging")]
        [string]$Environment = "Development",

        [Parameter(Mandatory = $false)]
        [switch]$Docker,

        [Parameter(Mandatory = $false)]
        [int]$RepeatTests = 1,

        [Parameter(Mandatory = $false)]
        [ValidateSet("fast3g", "slow3g", "regular4g", "ci", "wan", "")]
        [string]$NetworkProfile = ""
    )

    # Disable progress bars for performance (prevents slowdown from file operations)
    $ProgressPreference = 'SilentlyContinue'

    # Show help if requested
    if ($Help) {
        Write-Host "`n╔════════════════════════════════════════╗" -ForegroundColor Cyan
        Write-Host "║      Tech Hub Development Runner       ║" -ForegroundColor Cyan
        Write-Host "╚════════════════════════════════════════╝`n" -ForegroundColor Cyan
        
        Write-Host "USAGE:" -ForegroundColor Yellow
        Write-Host "  Run [options]`n" -ForegroundColor White
        
        Write-Host "OPTIONS:" -ForegroundColor Yellow
        Write-Host "  -Help          Show this help message" -ForegroundColor White
        Write-Host "  -Clean         Clean build artifacts before building (use when dependencies change)" -ForegroundColor White
        Write-Host "  -WithoutTests  Skip all tests, start servers directly (for debugging)" -ForegroundColor White
        Write-Host "  -TestProject   Scope tests to specific project (e.g., TechHub.Web.Tests, E2E.Tests, powershell, javascript)" -ForegroundColor White
        Write-Host "                 E2E tests = Playwright browser tests against local servers" -ForegroundColor White
        Write-Host "  -TestName      Scope tests by name pattern (e.g., SectionCard)" -ForegroundColor White
        Write-Host "  -Docker        Run ALL services via docker compose (production-like containers)" -ForegroundColor White
        Write-Host "  -RepeatTests   Run tests N times without rebuilding (default: 1)" -ForegroundColor White
        Write-Host "  -NetworkProfile  Throttle E2E network: fast3g, slow3g, regular4g, ci, wan`n" -ForegroundColor White
        
        Write-Host "EXAMPLES:" -ForegroundColor Yellow
        Write-Host "  Run                                              Build + all tests + servers (default)" -ForegroundColor Gray
        Write-Host "  Run -Clean                                       Clean build + all tests + servers" -ForegroundColor Gray
        Write-Host "  Run -WithoutTests                                Build + servers (no tests, for debugging)" -ForegroundColor Gray
        Write-Host "  Run -TestProject powershell                      Run only PowerShell tests" -ForegroundColor Gray
        Write-Host "  Run -TestProject javascript                      Run only JavaScript tests" -ForegroundColor Gray
        Write-Host "  Run -TestProject Web.Tests                       Run only Web tests" -ForegroundColor Gray
        Write-Host "  Run -TestName SectionCard                        Run tests matching 'SectionCard'" -ForegroundColor Gray
        Write-Host "  Run -TestProject E2E -TestName Nav               Run Playwright tests matching 'Nav'" -ForegroundColor Gray
        Write-Host "  Run -TestProject E2E -NetworkProfile slow3g      Run all E2E tests with Slow 3G throttling" -ForegroundColor Gray
        Write-Host "  Run -TestProject E2E -TestName Nav -NetworkProfile slow3g -RepeatTests 5" -ForegroundColor Gray
        Write-Host "                                                   Run 'Nav' 5x with Slow 3G" -ForegroundColor Gray
        Write-Host "  Run -Docker                                      Build + tests + servers via Docker (production-like)`n" -ForegroundColor Gray
        
        Write-Host "COMMON WORKFLOWS:" -ForegroundColor Yellow
        Write-Host "  Development mode:          Run" -ForegroundColor Gray
        Write-Host "  TDD (test-driven dev):     Run (auto-detects changes)" -ForegroundColor Gray
        Write-Host "  Debug/explore:             Run -WithoutTests" -ForegroundColor Gray
        Write-Host "  Fix dependencies:          Run -Clean`n" -ForegroundColor Gray
        
        Write-Host "SERVICES:" -ForegroundColor Yellow
        Write-Host "  API:       https://localhost:5001 (Swagger: /swagger)" -ForegroundColor Gray
        Write-Host "  Web:       https://localhost:5003" -ForegroundColor Gray
        Write-Host "  Dashboard: http://localhost:18888 (Aspire Dashboard)`n" -ForegroundColor Gray
        
        Write-Host "For detailed help: " -NoNewline -ForegroundColor White
        Write-Host "Get-Help Run -Full`n" -ForegroundColor Cyan
        
        return
    }

    # Use Continue to allow error handling to work properly
    # Stop causes the entire script to terminate on any error (including test failures)
    # which kills the terminal with exit code -1
    $ErrorActionPreference = "Continue"
    Set-StrictMode -Version Latest

    # Apply -NetworkProfile: set E2E_NETWORK_THROTTLE for the duration of the run.
    # Capture the previous value so the finally block can restore it exactly.
    $previousNetworkProfile = $env:E2E_NETWORK_THROTTLE
    if ($NetworkProfile) {
        $env:E2E_NETWORK_THROTTLE = $NetworkProfile
    }

    # Determine workspace root - navigate up from scripts directory
    $workspaceRoot = Split-Path $PSScriptRoot -Parent

    # Solution file path
    $solutionPath = Join-Path $workspaceRoot "TechHub.slnx"

    # Project paths - for running/watching specific projects
    $appHostProjectPath = Join-Path $workspaceRoot "src/TechHub.AppHost/TechHub.AppHost.csproj"

    # Test project path for E2E (only needed separately)
    $e2eTestProjectPath = Join-Path $workspaceRoot "tests/TechHub.E2E.Tests/TechHub.E2E.Tests.csproj"

    # Publish directories for Production mode
    $publishBaseDir = Join-Path $workspaceRoot ".tmp/publish"
    $publishApiDir = Join-Path $publishBaseDir "api"
    $publishWebDir = Join-Path $publishBaseDir "web"

    # Log directories and files
    $logDir = Join-Path $workspaceRoot ".tmp/logs"
    $consoleLogPath = Join-Path $logDir "console.log"

    # Build configuration - Release for Production, Debug otherwise
    $configuration = if ($Environment -eq "Production") { "Release" } else { "Debug" }

    # Verbosity level - "minimal" for clean output
    $verbosityLevel = "minimal"

    # Color output helpers
    function Write-Step {
        param([string]$Message)
        Write-Host "`n==> $Message" -ForegroundColor Cyan
    }

    function Write-Success {
        param([string]$Message)
        Write-Host "✓ $Message" -ForegroundColor Green
    }

    function Write-Error {
        param([string]$Message)
        Write-Host "✗ $Message" -ForegroundColor Red
    }

    function Write-Info {
        param([string]$Message)
        Write-Host "  $Message" -ForegroundColor Gray
    }

    # Run external command, display output, return $true if exit code is 0
    # Uses Start-Process so the child process inherits the terminal directly
    # (no PowerShell pipeline involved). This preserves ANSI color output
    # and prevents output from being captured as part of the function's return value.
    function Invoke-ExternalCommand {
        param(
            [string]$Command,
            [string[]]$Arguments
        )
        $proc = Start-Process -FilePath $Command -ArgumentList $Arguments -NoNewWindow -Wait -PassThru
        return $proc.ExitCode -eq 0
    }

    # Run a test binary and return a result object distinguishing real failures from zero-test runs.
    # Microsoft.Testing.Platform exit code 8 = no tests matched the filter (not a failure).
    function Invoke-TestBinary {
        param(
            [string]$BinaryPath,
            [string[]]$Arguments
        )
        $proc = Start-Process -FilePath $BinaryPath -ArgumentList $Arguments -NoNewWindow -Wait -PassThru
        return @{
            Success   = $proc.ExitCode -eq 0
            ZeroTests = $proc.ExitCode -eq 8
            ExitCode  = $proc.ExitCode
        }
    }

    # Get the compiled test binary path from a .csproj path
    function Get-TestBinaryPath {
        param([string]$CsprojPath)
        $projectDir = Split-Path $CsprojPath -Parent
        $projectName = [System.IO.Path]::GetFileNameWithoutExtension($CsprojPath)
        return Join-Path $projectDir "bin/$configuration/net11.0/$projectName"
    }

    # Resolve a test project name to its full .csproj path
    # Accepts various formats: "Infrastructure.Tests", "TechHub.Infrastructure.Tests", etc.
    function Resolve-TestProjectPath {
        param([string]$ProjectName)
        
        $testsDir = Join-Path $workspaceRoot "tests"
        
        # Normalize: remove "TechHub." prefix if present, and ".Tests" suffix for matching
        $normalizedName = $ProjectName -replace "^TechHub\.", "" -replace "\.Tests$", ""
        
        # Try exact match first (e.g., "TechHub.Infrastructure.Tests")
        $exactPath = Join-Path $testsDir "$ProjectName/$ProjectName.csproj"
        if (Test-Path $exactPath) {
            return $exactPath
        }
        
        # Try with TechHub prefix (e.g., "Infrastructure.Tests" -> "TechHub.Infrastructure.Tests")
        $withPrefixPath = Join-Path $testsDir "TechHub.$ProjectName/TechHub.$ProjectName.csproj"
        if (Test-Path $withPrefixPath) {
            return $withPrefixPath
        }
        
        # Try normalized name with full path (e.g., "Infrastructure" -> "TechHub.Infrastructure.Tests")
        $fullName = "TechHub.$normalizedName.Tests"
        $normalizedPath = Join-Path $testsDir "$fullName/$fullName.csproj"
        if (Test-Path $normalizedPath) {
            return $normalizedPath
        }
        
        # Try finding any matching project in tests directory
        $matchingProjects = Get-ChildItem -Path $testsDir -Directory | 
            Where-Object { $_.Name -like "*$normalizedName*" -and $_.Name -like "*.Tests" } |
            Select-Object -First 1
        
        if ($matchingProjects) {
            $csprojPath = Join-Path $matchingProjects.FullName "$($matchingProjects.Name).csproj"
            if (Test-Path $csprojPath) {
                return $csprojPath
            }
        }
        
        # Not found - return null to fall back to filter-based approach
        return $null
    }

    # Validate prerequisites
    function Test-Prerequisites {
        Write-Step "Checking prerequisites"
        
        # Check .NET SDK
        try {
            $dotnetVersion = dotnet --version 2>&1
            if ($LASTEXITCODE -ne 0) {
                throw "dotnet command failed with exit code $LASTEXITCODE"
            }
            Write-Info ".NET SDK version: $dotnetVersion"
        }
        catch {
            Write-Host ""
            Write-Host "╔══════════════════════════════════════════════════════════════╗" -ForegroundColor Red
            Write-Host "║                                                              ║" -ForegroundColor Red
            Write-Host "║  ✗ PREREQUISITES CHECK FAILED - Cannot continue              ║" -ForegroundColor Red
            Write-Host "║                                                              ║" -ForegroundColor Red
            Write-Host "╚══════════════════════════════════════════════════════════════╝" -ForegroundColor Red
            Write-Host ""
            Write-Host "  .NET SDK not found or not working properly" -ForegroundColor Yellow
            Write-Host "  Please install .NET 11 SDK" -ForegroundColor Yellow
            Write-Host ""
            return $false
        }
        
        # Check that solution file exists
        if (-not (Test-Path $solutionPath)) {
            Write-Host ""
            Write-Host "╔══════════════════════════════════════════════════════════════╗" -ForegroundColor Red
            Write-Host "║                                                              ║" -ForegroundColor Red
            Write-Host "║  ✗ SOLUTION FILE NOT FOUND - Cannot continue                 ║" -ForegroundColor Red
            Write-Host "║                                                              ║" -ForegroundColor Red
            Write-Host "╚══════════════════════════════════════════════════════════════╝" -ForegroundColor Red
            Write-Host ""
            Write-Host "  Expected: $solutionPath" -ForegroundColor Yellow
            Write-Host "  Make sure you're running from the workspace root" -ForegroundColor Yellow
            Write-Host ""
            return $false
        }
        
        Write-Success "Prerequisites validated"
        return $true
    }

    # Clean build artifacts
    function Invoke-Clean {
        Write-Step "Cleaning build artifacts"
        
        # Fast recursive removal of bin/obj directories using native Linux find (faster than dotnet clean)
        bash -c "find '$workspaceRoot' -type d \( -name bin -o -name obj \) -exec rm -rf {} + 2>/dev/null"
        
        # Also do a dotnet clean for any other cleanup
        dotnet clean $solutionPath

        Write-Success "Clean completed"
        return $true
    }

    # Build solution
    # Returns: @{ Success = $true/$false; SrcRebuilt = $true/$false }
    function Invoke-Build {
        Write-Step "Building solution ($configuration)"
        
        # Clean up potentially locked files from previous test runs (using fast bash commands)
        # This prevents "The process cannot access the file" errors when running multiple test iterations
        bash -c "find '$workspaceRoot/tests' -type d -name 'TestResults' -exec rm -rf {} + 2>/dev/null"
        bash -c "find '$workspaceRoot/tests' -type f -name 'MvcTestingAppManifest.json' -exec rm -f {} + 2>/dev/null"
        bash -c "find '$workspaceRoot/tests' -type f -path '*/obj/*.trx' -exec rm -f {} + 2>/dev/null"
        bash -c "find '$workspaceRoot/tests' -type f \( -path '*/obj/*.coverage' -o -path '*/obj/*.cobertura.xml' \) -exec rm -f {} + 2>/dev/null"
        
        # Capture DLL timestamps BEFORE build to detect actual recompilation
        $srcProjects = @('Api', 'Web', 'Core', 'Infrastructure', 'ServiceDefaults')
        $timestampsBefore = @{}
        foreach ($project in $srcProjects) {
            $dllPath = Join-Path $workspaceRoot "src/TechHub.$project/bin/$configuration/net11.0/TechHub.$project.dll"
            if (Test-Path $dllPath) {
                $timestampsBefore[$project] = (Get-Item $dllPath).LastWriteTime
            }
        }
        
        # Run build and stream output in real-time (no Out-String buffering)
        dotnet build $solutionPath --configuration $configuration --verbosity $verbosityLevel 2>&1 | Out-Host
        $success = $LASTEXITCODE -eq 0
        
        if (-not $success) {
            Write-Host ""
            Write-Host "╔══════════════════════════════════════════════════════════════╗" -ForegroundColor Red
            Write-Host "║                                                              ║" -ForegroundColor Red
            Write-Host "║  ✗ BUILD FAILED - Cannot continue                            ║" -ForegroundColor Red
            Write-Host "║                                                              ║" -ForegroundColor Red
            Write-Host "╚══════════════════════════════════════════════════════════════╝" -ForegroundColor Red
            Write-Host ""
            Write-Host "  Build failed - fix the compilation errors above" -ForegroundColor Yellow
            Write-Host ""
            Write-Info "  Cleaning up processes in case files are locked..."
            Stop-Servers -Silent
            return @{ Success = $false; SrcRebuilt = $false }
        }
        
        # Check which src projects were ACTUALLY rebuilt by comparing DLL timestamps
        $rebuiltProjects = @()
        foreach ($project in $srcProjects) {
            $dllPath = Join-Path $workspaceRoot "src/TechHub.$project/bin/$configuration/net11.0/TechHub.$project.dll"
            if (Test-Path $dllPath) {
                $timestampAfter = (Get-Item $dllPath).LastWriteTime
                $timestampBefore = $timestampsBefore[$project]
                
                # DLL timestamp changed = actual recompilation occurred
                if (-not $timestampBefore -or $timestampAfter -gt $timestampBefore) {
                    $rebuiltProjects += $project
                }
            }
        }
        
        # Determine if src projects were rebuilt (for restart logic)
        $srcRebuilt = $rebuiltProjects.Count -gt 0
        
        Write-Success "Build completed"
        return @{ Success = $true; SrcRebuilt = $srcRebuilt }
    }

    # Publish solution for Production deployment
    function Invoke-Publish {
        Write-Step "Publishing solution for Production deployment"
        
        # Clean publish directory
        if (Test-Path $publishBaseDir) {
            Remove-Item -Path $publishBaseDir -Recurse -Force
        }
        New-Item -Path $publishBaseDir -ItemType Directory -Force | Out-Null
        
        # Publish API
        Write-Info "Publishing API..."
        $apiProjectPath = Join-Path $workspaceRoot "src/TechHub.Api/TechHub.Api.csproj"
        $publishApiArgs = @(
            "publish",
            $apiProjectPath,
            "--configuration", "Release",
            "--output", $publishApiDir,
            "--verbosity", $verbosityLevel
        )
        
        $apiSuccess = Invoke-ExternalCommand "dotnet" $publishApiArgs
        if (-not $apiSuccess) {
            Write-Error "API publish failed"
            return $false
        }
        
        # Publish Web
        Write-Info "Publishing Web..."
        $webProjectPath = Join-Path $workspaceRoot "src/TechHub.Web/TechHub.Web.csproj"
        $publishWebArgs = @(
            "publish",
            $webProjectPath,
            "--configuration", "Release",
            "--output", $publishWebDir,
            "--verbosity", $verbosityLevel
        )
        
        $webSuccess = Invoke-ExternalCommand "dotnet" $publishWebArgs
        if (-not $webSuccess) {
            Write-Error "Web publish failed"
            return $false
        }
        
        Write-Success "Publish completed"
        Write-Info "Published to: $publishBaseDir"
        return $true
    }

    # Run PowerShell/Pester tests
    function Invoke-PowerShellTests {
        param(
            [string]$TestName
        )
        
        Write-Step "Running PowerShell/Pester tests"
        Write-Host ""
        
        $testDirectory = Join-Path $workspaceRoot "tests/powershell"
        
        # Check if test directory exists
        if (-not (Test-Path $testDirectory)) {
            Write-Host "  PowerShell test directory not found: $testDirectory" -ForegroundColor Red
            return $false
        }
        
        # Ensure Pester is available
        try {
            Import-Module Pester -Force -ErrorAction Stop
        }
        catch {
            Write-Host "  Failed to import Pester module: $($_.Exception.Message)" -ForegroundColor Red
            return $false
        }
        
        # Set up global temp directory for tests
        $tempBase = if ($env:TEMP) { $env:TEMP } elseif ($env:TMP) { $env:TMP } elseif ($env:TMPDIR) { $env:TMPDIR } else { "/tmp" }
        $tempPath = Join-Path $tempBase "pwshtests"
        if (Test-Path $tempPath) {
            Remove-Item $tempPath -Recurse -Force
        }
        New-Item -ItemType Directory -Path $tempPath -Force | Out-Null
        $global:TempPath = $tempPath
        
        # Build Pester configuration
        $pesterConfig = [PesterConfiguration]::Default
        $pesterConfig.Run.Path = @($testDirectory)
        $pesterConfig.Run.PassThru = $true
        $pesterConfig.Output.Verbosity = 'Normal'
        
        # Apply test name filter if specified
        if ($TestName) {
            Write-Info "Filtering tests by name: *$TestName*"
            $pesterConfig.Filter.FullName = "*$TestName*"
        }
        
        # Run tests
        try {
            $result = Invoke-Pester -Configuration $pesterConfig
        }
        catch {
            Write-Host "  Test execution failed: $($_.Exception.Message)" -ForegroundColor Red
            return $false
        }
        
        # Check results
        if ($result -and $result.TotalCount -gt 0 -and $result.FailedCount -eq 0) {
            Write-Host ""
            Write-Success "PowerShell tests passed"
            return $true
        }
        
        Write-Host ""
        Write-Host "╔══════════════════════════════════════════════════════════════╗" -ForegroundColor Red
        Write-Host "║                                                              ║" -ForegroundColor Red
        Write-Host "║  ✗ POWERSHELL TESTS FAILED - Cannot continue                 ║" -ForegroundColor Red
        Write-Host "║                                                              ║" -ForegroundColor Red
        Write-Host "╚══════════════════════════════════════════════════════════════╝" -ForegroundColor Red
        Write-Host ""
        if ($result) {
            Write-Host "  Failed: $($result.FailedCount), Passed: $($result.PassedCount), Total: $($result.TotalCount)" -ForegroundColor Yellow
        }
        Write-Host ""
        return $false
    }

    # Run JavaScript/Vitest tests
    function Invoke-JavaScriptTests {
        Write-Step "Running JavaScript/Vitest tests"
        Write-Host ""

        # Verify npm is available — never auto-install; locally managed by post-create.sh
        if (-not (Get-Command npm -ErrorAction SilentlyContinue)) {
            Write-Host "  npm not found on PATH — JavaScript tests cannot run" -ForegroundColor Red
            Write-Host "  Locally: ensure Node.js is installed via .devcontainer/post-create.sh" -ForegroundColor Red
            return $false
        }

        $packageJsonPath = Join-Path $workspaceRoot "package.json"
        if (-not (Test-Path $packageJsonPath)) {
            Write-Host "  package.json not found at: $packageJsonPath" -ForegroundColor Red
            return $false
        }

        # Verify node_modules are present — do NOT auto-install
        # Locally: managed by .devcontainer/post-create.sh (npm install)
        # In CI: install step (npm ci) runs before tests
        $nodeModulesPath = Join-Path $workspaceRoot "node_modules"
        if (-not (Test-Path $nodeModulesPath)) {
            Write-Host "  node_modules not found — dependencies are not installed" -ForegroundColor Red
            Write-Host "  Locally: re-run .devcontainer/post-create.sh or run 'npm install'" -ForegroundColor Red
            Write-Host "  In CI: ensure an 'npm ci' step runs before the test step" -ForegroundColor Red
            return $false
        }

        $success = Invoke-ExternalCommand "npm" @("test", "--prefix", $workspaceRoot)
        if ($success) {
            Write-Host ""
            Write-Success "JavaScript tests passed"
            return $true
        }

        Write-Host ""
        Write-Host "╔══════════════════════════════════════════════════════════════╗" -ForegroundColor Red
        Write-Host "║                                                              ║" -ForegroundColor Red
        Write-Host "║  ✗ JAVASCRIPT TESTS FAILED - Cannot continue                 ║" -ForegroundColor Red
        Write-Host "║                                                              ║" -ForegroundColor Red
        Write-Host "╚══════════════════════════════════════════════════════════════╝" -ForegroundColor Red
        Write-Host ""
        return $false
    }

    # Run unit and integration tests (no servers needed)
    function Invoke-UnitAndIntegrationTests {
        param(
            [string]$TestProject,
            [string]$TestName
        )
        
        Write-Step "Running unit and integration tests"
        Write-Host ""
        
        # Clear integration test log files before running tests
        # Only clear files with "integrationtest" in the name (not dev/prod/staging logs)
        if (Test-Path $logDir) {
            $integrationLogFiles = Get-ChildItem -Path $logDir -Filter "*integrationtest*" -ErrorAction SilentlyContinue
            if ($integrationLogFiles) {
                Write-Info "Clearing integration test log files..."
                $integrationLogFiles | Remove-Item -Force -ErrorAction SilentlyContinue
            }
        }
        
        # Determine test targets: specific project or all non-E2E projects
        $testTargets = @()
        $testsDir = Join-Path $workspaceRoot "tests"
        
        if ($TestProject) {
            # Specific project requested
            $projectPath = Resolve-TestProjectPath $TestProject
            if ($projectPath) {
                $testTargets += $projectPath
                Write-Info "Testing project: $(Split-Path $projectPath -Leaf)"
            }
            else {
                Write-Error "Could not resolve test project: $TestProject"
                return $false
            }
        }
        else {
            # Run non-E2E test projects in fixed order: inner layers first, outer layers last
            # This ensures core failures surface before dependent layer tests run
            $projectOrder = @(
                "TechHub.Core.Tests",
                "TechHub.Infrastructure.Tests",
                "TechHub.Api.Tests",
                "TechHub.Web.Tests"
            )
            foreach ($projectName in $projectOrder) {
                $csprojPath = Join-Path $testsDir "$projectName/$projectName.csproj"
                if (Test-Path $csprojPath) {
                    $testTargets += $csprojPath
                }
            }
        }
        
        # Build extra filter args
        $extraFilters = @()
        if ($TestName) {
            $extraFilters += @("--filter-method", "*$TestName*")
        }
        
        # Run each test project
        foreach ($testTarget in $testTargets) {
            $projectName = [System.IO.Path]::GetFileNameWithoutExtension($testTarget)
            Write-Info "Running: $projectName"
            
            $binaryPath = Get-TestBinaryPath $testTarget
            $testArgs = @("--output", "Detailed")
            if ($extraFilters.Count -gt 0) {
                $testArgs += $extraFilters
            }
            
            $testResult = Invoke-TestBinary $binaryPath $testArgs

            if ($testResult.ZeroTests) {
                if ($TestName) {
                    Write-Info "  No tests matched filter '$TestName' in $projectName — skipped"
                }
                else {
                    Write-Host ""
                    Write-Host "╔══════════════════════════════════════════════════════════════╗" -ForegroundColor Red
                    Write-Host "║                                                              ║" -ForegroundColor Red
                    Write-Host "║  ✗ NO TESTS FOUND — Cannot continue                          ║" -ForegroundColor Red
                    Write-Host "║                                                              ║" -ForegroundColor Red
                    Write-Host "╚══════════════════════════════════════════════════════════════╝" -ForegroundColor Red
                    Write-Host ""
                    Write-Host "  $projectName reported zero tests" -ForegroundColor Yellow
                    Write-Host "  Check the project has tests, or use -TestName to filter" -ForegroundColor Yellow
                    Write-Host ""
                    return $false
                }
            }
            elseif (-not $testResult.Success) {
                Write-Host ""
                Write-Host "╔══════════════════════════════════════════════════════════════╗" -ForegroundColor Red
                Write-Host "║                                                              ║" -ForegroundColor Red
                Write-Host "║  ✗ UNIT/INTEGRATION TESTS FAILED - Cannot continue           ║" -ForegroundColor Red
                Write-Host "║                                                              ║" -ForegroundColor Red
                Write-Host "╚══════════════════════════════════════════════════════════════╝" -ForegroundColor Red
                Write-Host ""
                Write-Host "  $projectName failed - fix the failing tests above" -ForegroundColor Yellow
                Write-Host ""
                return $false
            }
        }
        
        Write-Host ""
        Write-Success "Unit and integration tests passed"
        return $true
    }
    
    # Test if servers are healthy
    # Returns: Hashtable with ApiStatus, WebStatus, and AllHealthy properties
    # Status values: "healthy", "unhealthy", "not-running"
    function Test-ServersHealthy {
        param(
            [switch]$UseDocker
        )
        
        $apiStatus = "not-running"
        $webStatus = "not-running"
        
        if ($UseDocker) {
            # Docker mode: Check container health status via docker inspect
            $apiHealth = docker inspect techhub-api --format='{{json .State.Health}}' 2>$null | ConvertFrom-Json | Select-Object -ExpandProperty Status 2>$null
            if ($apiHealth -eq "healthy") {
                $apiStatus = "healthy"
            }
            elseif ($apiHealth -in @("starting", "unhealthy")) {
                $apiStatus = "unhealthy"
            }
            
            $webHealth = docker inspect techhub-web --format='{{json .State.Health}}' 2>$null | ConvertFrom-Json | Select-Object -ExpandProperty Status 2>$null
            if ($webHealth -eq "healthy") {
                $webStatus = "healthy"
            }
            elseif ($webHealth -in @("starting", "unhealthy")) {
                $webStatus = "unhealthy"
            }
        }
        else {
            # Native mode: Check if API port is listening first
            $apiListening = lsof -ti ":5001" 2>$null
            if ($apiListening) {
                # Port is listening - now check health endpoint
                $curlOutput = curl -s -k -m 2 -w "\n%{http_code}" "https://localhost:5001/health" 2>&1
                if ($LASTEXITCODE -eq 0 -and $curlOutput -match "200$") {
                    $apiStatus = "healthy"
                }
                else {
                    $apiStatus = "unhealthy"
                }
            }
            
            # Check if Web port is listening first
            $webListening = lsof -ti ":5003" 2>$null
            if ($webListening) {
                # Port is listening - now check health endpoint
                $curlOutput = curl -s -k -m 2 -w "\n%{http_code}" "https://localhost:5003/health" 2>&1
                if ($LASTEXITCODE -eq 0 -and $curlOutput -match "200$") {
                    $webStatus = "healthy"
                }
                else {
                    $webStatus = "unhealthy"
                }
            }
        }
        
        return @{
            ApiStatus = $apiStatus
            WebStatus = $webStatus
            AllHealthy = ($apiStatus -eq "healthy" -and $webStatus -eq "healthy")
        }
    }

    # Test if servers are running via Docker
    function Test-ServersRunningViaDocker {
        $dockerPs = docker ps --filter "name=techhub-api" --filter "status=running" --format "{{.Names}}" 2>&1
        return ($LASTEXITCODE -eq 0 -and $dockerPs -match "techhub-api")
    }

    # Start Aspire AppHost (orchestrates API + Web servers)
    # Servers run in background with output redirected to .tmp/logs/
    function Start-AppHost {
        param(
            [string]$Environment,
            [switch]$UseDocker,
            [bool]$SrcRebuilt = $false
        )
        
        # Check if servers are already running and healthy in the correct mode
        $healthStatus = Test-ServersHealthy -UseDocker:$UseDocker
        $runningViaDocker = Test-ServersRunningViaDocker
        $correctMode = ($UseDocker -and $runningViaDocker) -or (-not $UseDocker -and -not $runningViaDocker)
        
        if ($healthStatus.AllHealthy -and $correctMode) {
            # Servers are healthy and running in correct mode - reuse them
            return $true
        }
        
        # Servers not healthy or wrong mode - clean up and restart
        if (-not $healthStatus.AllHealthy) {
            if ($healthStatus.ApiStatus -eq "not-running" -and $healthStatus.WebStatus -eq "not-running") {
                Write-Info "Servers not running - starting..."
            }
            elseif ($healthStatus.ApiStatus -eq "unhealthy" -or $healthStatus.WebStatus -eq "unhealthy") {
                Write-Info "Servers unhealthy (API: $($healthStatus.ApiStatus), Web: $($healthStatus.WebStatus)) - restarting..."
            }
            else {
                Write-Info "Servers not ready (API: $($healthStatus.ApiStatus), Web: $($healthStatus.WebStatus)) - restarting..."
            }
        }
        
        # Clean up everything (both dotnet processes and Docker containers)
        Stop-Servers -Silent
        
        Write-Step "Starting services in background ($Environment mode$(if ($UseDocker) { ' - Docker' }))"
        
        # Keep the previous attempt available when retrying startup.
        if (Test-Path $logDir) {
            $previousLogDir = Join-Path $logDir 'previous-startup'
            New-Item -Path $previousLogDir -ItemType Directory -Force | Out-Null
            Get-ChildItem -Path $previousLogDir -File | Remove-Item -Force
            Get-ChildItem -Path $logDir -File | Where-Object { $_.Name -notlike "*integrationtest*" } |
                Move-Item -Destination $previousLogDir -Force
        }
        else {        
            New-Item -Path $logDir -ItemType Directory -Force | Out-Null
        }
        
        # Log environment configuration for debugging
        Write-Info "Configuring environment: $Environment"
        $startupJobs = @()
        
        # Docker mode: Use docker compose
        if ($UseDocker) {
            Write-Info "Starting services via Docker Compose..."
            
            # Ensure HTTPS certificate has correct permissions for Docker containers
            $certPath = Join-Path $HOME ".aspnet/https/aspnetapp.pfx"
            if (Test-Path $certPath) {
                chmod 644 $certPath 2>&1 | Out-Null
            }
            else {
                Write-Error "HTTPS certificate not found at $certPath. Run post-create.sh or Generate-DevCertificate.ps1"
                return $false
            }
            
            # Ensure log directory exists (Docker containers run as vscode user so no special permissions needed)
            if (-not (Test-Path $logDir)) {
                New-Item -Path $logDir -ItemType Directory -Force | Out-Null
            }
            
            # Ensure .databases directory and subdirectories exist
            $databasesDir = Join-Path $workspaceRoot ".databases"
            $postgresDir = Join-Path $databasesDir "postgres"
            
            if (-not (Test-Path $postgresDir)) {
                New-Item -Path $postgresDir -ItemType Directory -Force | Out-Null
            }
            
            # Log docker compose output to file
            $dockerLogFile = Join-Path $logDir "docker-compose-startup.log"
            Write-Info "Logging docker compose output to: $dockerLogFile"
            
            # Start postgres first so a container broken by a killed Docker daemon is recreated
            if (-not (Start-PostgresContainer)) {
                return $false
            }
            
            # Start containers in detached mode, capture output
            # Only rebuild images if source was actually recompiled (optimization for validation runs)
            if ($SrcRebuilt) {
                Write-Info "Rebuilding Docker images (source code changed)..."
                docker compose up --build -d 2>&1 | Tee-Object -FilePath $dockerLogFile | Out-Null
            }
            else {
                Write-Info "Starting Docker containers (reusing existing images)..."
                docker compose up -d 2>&1 | Tee-Object -FilePath $dockerLogFile | Out-Null
            }
            if ($LASTEXITCODE -ne 0) {
                Write-Error "Docker Compose failed to start. Check $dockerLogFile for details."
                Write-Host ""
                Write-Host "Last 20 lines of docker compose output:" -ForegroundColor Yellow
                Get-Content $dockerLogFile -Tail 20 | ForEach-Object { Write-Host "  $_" -ForegroundColor Gray }
                return $false
            }
            
            Write-Info "Docker containers starting (see $dockerLogFile for details)..."
        }
        # Production/Staging mode: Run from published DLLs (real deployment simulation)
        elseif ($Environment -eq "Production" -or $Environment -eq "Staging") {
            # The published API falls back to the docker-compose PostgreSQL (see below) unless a
            # connection string is supplied, so only then does the container need to be running.
            if (-not $env:Database__ConnectionString) {
                if (-not (Start-PostgresContainer)) {
                    return $false
                }
            }
            
            # Verify publish artifacts exist
            $apiDll = Join-Path $publishApiDir "TechHub.Api.dll"
            $webDll = Join-Path $publishWebDir "TechHub.Web.dll"
            
            if (-not (Test-Path $apiDll) -or -not (Test-Path $webDll)) {
                Write-Error "Published artifacts not found. This should not happen - publish step should have run."
                return $false
            }
            
            Write-Info "Running from published artifacts (simulating production deployment)"
            Write-Info "  API: $publishApiDir"
            Write-Info "  Web: $publishWebDir"
            
            # Console output files for Production mode (separate from FileLoggerProvider logs)
            $apiConsolePath = Join-Path $logDir "api-console.log"
            $webConsolePath = Join-Path $logDir "web-console.log"
            
            # Start API in background using PowerShell job
            # appsettings.Production.json deliberately has an empty connection string (Azure injects it),
            # so point the locally published API at the docker-compose PostgreSQL container.
            $localDbConnectionString = "Host=localhost;Port=5432;Database=techhub;Username=techhub;Password=localdev"
            $startupJobs += Start-Job -ScriptBlock {
                param($dir, $dll, $env, $logPath, $dbConnectionString)
                Set-Location $dir
                $env:ASPNETCORE_ENVIRONMENT = $env
                $env:ASPNETCORE_URLS = "https://localhost:5001"
                if (-not $env:Database__ConnectionString) {
                    $env:Database__ConnectionString = $dbConnectionString
                }
                & dotnet exec $dll *> $logPath
            } -ArgumentList $publishApiDir, (Join-Path $publishApiDir "TechHub.Api.dll"), $Environment, $apiConsolePath, $localDbConnectionString
            Write-Info "API starting in background..."

            # The Web pre-loads SectionCache once at startup and only retries every 5 minutes,
            # so it must not start before the API accepts requests (Development gets this from Aspire WaitFor).
            $apiWaitDeadline = (Get-Date).AddSeconds(90)
            $apiReady = $false
            while ((Get-Date) -lt $apiWaitDeadline) {
                $apiHealthOutput = curl -s -k -m 2 -w "\n%{http_code}" "https://localhost:5001/health" 2>&1
                if ($LASTEXITCODE -eq 0 -and $apiHealthOutput -match "200$") {
                    $apiReady = $true
                    break
                }
                Start-Sleep -Seconds 1
            }
            if (-not $apiReady) {
                Write-StartupDiagnostics -LogDirectory $logDir -StartupJobs $startupJobs
                Write-Error "API did not become healthy within 90 seconds. See $apiConsolePath"
                return $false
            }
            Write-Info "API is healthy"
            
            # Start Web in background using PowerShell job
            $startupJobs += Start-Job -ScriptBlock {
                param($dir, $dll, $env, $logPath)
                Set-Location $dir
                $env:ASPNETCORE_ENVIRONMENT = $env
                $env:ASPNETCORE_URLS = "https://localhost:5003"
                $env:ApiBaseUrl = "https://localhost:5001"
                & dotnet exec $dll *> $logPath
            } -ArgumentList $publishWebDir, (Join-Path $publishWebDir "TechHub.Web.dll"), $Environment, $webConsolePath
            Write-Info "Web starting in background..."
        }
        else {
            # Development: Use Aspire AppHost orchestration in background
            $appHostDir = Split-Path $appHostProjectPath -Parent
            
            # Required for Development mode
            if (-not (Start-PostgresContainer)) {
                return $false
            }
            

            $startupJobs += Start-AppHostWatch -WorkingDirectory $appHostDir -Project $appHostProjectPath `
                -LaunchProfile $Environment -Configuration $configuration -LogPath $consoleLogPath
            Write-Info "AppHost starting in background (dotnet watch, direct launch)..."
            Write-Info "Startup output: $consoleLogPath"
        }
        
        # Wait for services to be ready (Aspire orchestration can take 30-60 seconds)
        Write-Info "Waiting for services to start (Aspire orchestration can take 30-60 seconds)..."
        $maxAttempts = 60
        $attempt = 0
        $healthStatus = $null
        $startupJobExited = $false
        
        while ($attempt -lt $maxAttempts) {
            Start-Sleep -Seconds 1
            $attempt++
                
            # Show progress every 10 seconds
            if ($attempt % 10 -eq 0) {
                Write-Info "Still waiting... ($attempt seconds elapsed)"
            }
                
            # Check if both servers are healthy
            $healthStatus = Test-ServersHealthy -UseDocker:$UseDocker
            
            if ($healthStatus.AllHealthy) {
                Write-Info "API ready ✓"
                Write-Info "Web ready ✓"
                break
            }
            if ($startupJobs | Where-Object { $_.State -in @('Failed', 'Completed', 'Stopped') }) {
                $startupJobExited = $true
                break
            }
        }
            
        if (-not $healthStatus.AllHealthy) {
            Write-Host ""
            Write-Host "╔══════════════════════════════════════════════════════════════╗" -ForegroundColor Red
            Write-Host "║                                                              ║" -ForegroundColor Red
            Write-Host "║  ✗ SERVERS FAILED TO START - Cannot continue                 ║" -ForegroundColor Red
            Write-Host "║                                                              ║" -ForegroundColor Red
            Write-Host "╚══════════════════════════════════════════════════════════════╝" -ForegroundColor Red
            Write-Host ""
            if ($startupJobExited) {
                Write-Host "  A startup job exited before the services became healthy." -ForegroundColor Yellow
            }
            else {
                Write-Host "  Services failed to start within $maxAttempts startup checks" -ForegroundColor Yellow
            }
            Write-Host ""
            Write-Host "  Status:" -ForegroundColor Cyan
            Write-Host "    API (port 5001): $($healthStatus.ApiStatus)" -ForegroundColor Gray
            Write-Host "    Web (port 5003): $($healthStatus.WebStatus)" -ForegroundColor Gray
            Write-Host ""
            
            if ($healthStatus.ApiStatus -eq "not-running" -or $healthStatus.WebStatus -eq "not-running") {
                Write-Host "  Servers are not running (ports not listening)" -ForegroundColor Yellow
                Write-Host "  This usually means:" -ForegroundColor Yellow
                Write-Host "    - Application failed to start" -ForegroundColor Gray
                Write-Host "    - Startup exceptions occurred" -ForegroundColor Gray
                Write-Host "    - Port binding failed" -ForegroundColor Gray
            }
            elseif ($healthStatus.ApiStatus -eq "unhealthy" -or $healthStatus.WebStatus -eq "unhealthy") {
                Write-Host "  Servers are running but unhealthy (ports listening but /health failing)" -ForegroundColor Yellow
                Write-Host "  This usually means:" -ForegroundColor Yellow
                Write-Host "    - Application started but health check failed" -ForegroundColor Gray
                Write-Host "    - Database connection issues" -ForegroundColor Gray
                Write-Host "    - Service dependencies not ready" -ForegroundColor Gray
            }
            
            Write-Host ""
            Write-StartupDiagnostics -LogDirectory $logDir -StartupJobs $startupJobs
            Write-Host ""
            Write-Host "  Troubleshooting:" -ForegroundColor Cyan
            Write-Host "    1. Check .tmp/logs/startup-diagnostics.log and console.log (previous attempt: previous-startup/)" -ForegroundColor Gray
            Write-Host "    2. Try manually: curl -k https://localhost:5001/health" -ForegroundColor Gray
            Write-Host "    3. Check if ports are available: lsof -ti :5001 :5003" -ForegroundColor Gray
            Write-Host ""
            return $false
        }
            
        Write-Success "Services ready (running in background)"
            
        return $true
    }

    # Run E2E tests (assumes servers are already running)
    # Phase 1: Performance tests (validates API responsiveness, requires real data)
    # Phase 2: Playwright browser tests (validates UI against running servers)
    function Invoke-E2ETests {
        param(
            [string]$TestName,
            [switch]$UseDocker
        )
        
        Write-Step "Running E2E tests (Playwright browser tests against local servers)"
        Write-Host ""
            
        # Parallelism: testconfig.json = conservative for CI (1x CPU threads)
        # Local runs use testconfig.localhost.json (2x CPU threads) via --config-file
        $e2eBinaryPath = Get-TestBinaryPath $e2eTestProjectPath
        $e2eProjectDir = Split-Path $e2eTestProjectPath -Parent
        $localhostConfig = Join-Path $e2eProjectDir "bin/$configuration/net11.0/testconfig.localhost.json"
        $configArgs = @()
        if (Test-Path $localhostConfig) {
            $configArgs = @("--config-file", $localhostConfig)
        }
        
        Write-Host ""
        Write-Host "═══════════════════════════════════════════════════════════════" -ForegroundColor Cyan
        Write-Host "  Phase 1: Database Performance Tests (warmup + validation)" -ForegroundColor Cyan
        Write-Host "═══════════════════════════════════════════════════════════════" -ForegroundColor Cyan
        Write-Host ""

        # Run performance tests - validates database queries within thresholds
        # Also serves as warmup before the full Playwright suite runs
        # These tests require a populated database (skipped if no data available)
        # When a TestName filter is provided, it's passed through so individual
        # performance tests can still be targeted by name.
        $apiPerfTestArgs = $configArgs + @(
            "--output", "Detailed",
            "--show-live-output", "on",
            "--filter-class", "*PerformanceTests*"
        )
        if ($TestName) {
            $apiPerfTestArgs += "--filter-method"
            $apiPerfTestArgs += "*$TestName*"
        }

        $perfResult = Invoke-TestBinary $e2eBinaryPath $apiPerfTestArgs

        if ($perfResult.ZeroTests) {
            Write-Host ""
            Write-Host "════════════════════════════════════════" -ForegroundColor Yellow
            Write-Host ""
            Write-Info "No performance tests matched the current filter — skipped"
            Write-Host ""
        }
        elseif (-not $perfResult.Success) {
            Write-Host ""
            Write-Host "════════════════════════════════════════" -ForegroundColor Red
            Write-Host ""
            Write-Host "╔══════════════════════════════════════════════════════════════╗" -ForegroundColor Red
            Write-Host "║                                                              ║" -ForegroundColor Red
            Write-Host "║  ✗ PERFORMANCE TESTS FAILED                                  ║" -ForegroundColor Red
            Write-Host "║                                                              ║" -ForegroundColor Red
            Write-Host "║  Database performance degradation detected.                  ║" -ForegroundColor Red
            Write-Host "║  Fix performance issues before running Playwright tests.     ║" -ForegroundColor Red
            Write-Host "║                                                              ║" -ForegroundColor Red
            Write-Host "╚══════════════════════════════════════════════════════════════╝" -ForegroundColor Red
            Write-Host ""
            return $false
        }
        else {
            Write-Host ""
            Write-Host "════════════════════════════════════════" -ForegroundColor Green
            Write-Host ""
            Write-Success "Performance tests passed"
            Write-Host ""
        }
        
        # Phase 2: Playwright browser tests against running servers
        Write-Host "═══════════════════════════════════════════════════════════════" -ForegroundColor Cyan
        Write-Host "  Phase 2: Playwright Web E2E Tests" -ForegroundColor Cyan
        Write-Host "═══════════════════════════════════════════════════════════════" -ForegroundColor Cyan
        Write-Host ""
            
        $e2eTestArgs = $configArgs + @(
            "--output", "Detailed",
            "--show-live-output", "on",
            "--filter-not-class", "*PerformanceTests*"
        )
            
        # Add additional name filter if specified
        if ($TestName) {
            $e2eTestArgs += "--filter-method"
            $e2eTestArgs += "*$TestName*"
        }
            
        # Run Playwright tests
        $e2eResult = Invoke-TestBinary $e2eBinaryPath $e2eTestArgs

        if ($e2eResult.ZeroTests) {
            Write-Host ""
            Write-Host "════════════════════════════════════════" -ForegroundColor Yellow
            Write-Host ""
            if ($TestName) {
                Write-Info "No Playwright tests matched filter '$TestName' — skipped"
                Write-Host ""
                Write-Success "E2E tests passed (performance only)"
                return $true
            }
            else {
                Write-Host "╔══════════════════════════════════════════════════════════════╗" -ForegroundColor Red
                Write-Host "║                                                              ║" -ForegroundColor Red
                Write-Host "║  ✗ NO E2E TESTS FOUND — Cannot continue                      ║" -ForegroundColor Red
                Write-Host "║                                                              ║" -ForegroundColor Red
                Write-Host "╚══════════════════════════════════════════════════════════════╝" -ForegroundColor Red
                Write-Host ""
                Write-Host "  No Playwright tests were found in the E2E project" -ForegroundColor Yellow
                Write-Host "  Check the project has tests, or use -TestName to filter" -ForegroundColor Yellow
                Write-Host ""
                return $false
            }
        }
        elseif (-not $e2eResult.Success) {
            Write-Host ""
            Write-Host "════════════════════════════════════════" -ForegroundColor Red
            Write-Host ""
            Write-Host "╔══════════════════════════════════════════════════════════════╗" -ForegroundColor Red
            Write-Host "║                                                              ║" -ForegroundColor Red
            Write-Host "║  ✗ WEB E2E TESTS FAILED                                      ║" -ForegroundColor Red
            Write-Host "║                                                              ║" -ForegroundColor Red
            Write-Host "╚══════════════════════════════════════════════════════════════╝" -ForegroundColor Red
            Write-Host ""
            return $false
        }
            
        Write-Host ""
        Write-Host "════════════════════════════════════════" -ForegroundColor Green
        Write-Host ""
        Write-Success "All E2E tests passed"
        return $true
    }



    # Kill ALL potentially orphaned processes (browsers, test runners, dotnet processes)
    # These functions have been moved to module level (after Stop-Servers)
    # so they can be called from both Stop-Servers and Run

    # Start servers with intelligent restart decision
    # Checks if restart is needed (source rebuilt, unhealthy, mode mismatch) and starts servers
    function Invoke-ServerStartup {
        param(
            [string]$Environment,
            [switch]$Docker,
            [bool]$SrcRebuilt
        )
        
        # Check if we need to restart servers:
        # 1. Source projects were rebuilt (binaries changed)
        # 2. Servers are unhealthy (not responding to health checks)
        # 3. Mode mismatch (Docker vs dotnet)
        $healthStatus = Test-ServersHealthy
        $runningViaDocker = Test-ServersRunningViaDocker
        $modeMismatch = ($Docker -and -not $runningViaDocker) -or (-not $Docker -and $runningViaDocker)
        $needsRestart = $SrcRebuilt -or (-not $healthStatus.AllHealthy) -or $modeMismatch
        
        if ($needsRestart) {
            Write-Step "Restart decision"
            if ($SrcRebuilt) {
                Write-Info "Source changes detected - binaries were rebuilt"
                Write-Info "Restarting servers to load new code..."
            }
            elseif (-not $healthStatus.AllHealthy) {
                Write-Info "Servers are unhealthy or not running (API: $($healthStatus.ApiStatus), Web: $($healthStatus.WebStatus))"
                Write-Info "Restarting servers..."
            }
            elseif ($modeMismatch) {
                if ($Docker) {
                    Write-Info "Servers running via dotnet, but Docker mode requested"
                }
                else {
                    Write-Info "Servers running via Docker, but dotnet mode requested"
                }
                Write-Info "Switching modes and restarting servers..."
            }
            
            # Stop existing servers and clean up ports
            Stop-Servers
        }
        else {
            Write-Step "Restart decision"
            Write-Info "No source changes detected - binaries unchanged"
            Write-Info "Servers are healthy - no restart needed"
            Write-Success "Reusing existing servers"
        }
        
        # Start servers
        $serversStarted = Start-AppHost -Environment $Environment -UseDocker:$Docker -SrcRebuilt $SrcRebuilt
        if ($serversStarted -ne $true) {
            # Server startup failed - ALWAYS clean up (can't leave non-running servers)
            Stop-Servers
            return $false
        }
        
        return $true
    }

    # Main execution
    try {
        # Ensure we're in the workspace root
        Set-Location $workspaceRoot
        
        Write-Host "`n╔════════════════════════════════════════╗" -ForegroundColor Cyan
        Write-Host "║      Tech Hub Development Runner       ║" -ForegroundColor Cyan
        Write-Host "╚════════════════════════════════════════╝`n" -ForegroundColor Cyan
        
        # Check if this is PowerShell-only test run (no .NET build/tests needed)
        $powerShellOnly = $TestProject -match "^(powershell|pester|scripts)$"

        # Check if this is JavaScript-only test run (no .NET build/tests needed)
        $javaScriptOnly = $TestProject -match "^(javascript|js|vitest)$"
        
        if ($powerShellOnly) {
            # PowerShell-only mode: Skip all .NET build/test/server operations
            Write-Step "Running PowerShell/Pester tests"
            $pwshSuccess = Invoke-PowerShellTests -TestName $TestName
            if ($pwshSuccess -ne $true) {
                return $false
            }
            Write-Host ""
            return $true
        }

        if ($javaScriptOnly) {
            # JavaScript-only mode: Skip all .NET build/test/server operations
            $jsSuccess = Invoke-JavaScriptTests
            if ($jsSuccess -ne $true) {
                return $false
            }
            Write-Host ""
            return $true
        }
        
        # Regular mode: .NET build/test/server workflow
        
        # Validate prerequisites
        $prereqsSucceeded = Test-Prerequisites
        if ($prereqsSucceeded -eq $false) {
            return $false
        }
        
        # Clean up any remaining orphaned test/build processes
        # This catches orphaned browsers, test runners, MSBuild workers that survived
        $null = Stop-OrphanedTestProcesses
        
        # Clean build artifacts only if -Clean is specified
        if ($Clean) {
            $cleanSucceeded = Invoke-Clean
            if ($cleanSucceeded -eq $false) {
                return $false
            }
        }
        
        # Build OR Publish depending on environment
        if ($Environment -eq "Production" -or $Environment -eq "Staging") {
            # Production/Staging: Publish (which builds implicitly)
            $publishSucceeded = Invoke-Publish
            if ($publishSucceeded -eq $false) {
                return $false
            }
            # Set buildResult for restart logic (publish always rebuilds)
            $buildResult = @{ Success = $true; SrcRebuilt = $true }

            # Publish only builds Api and Web. Test binaries (bin/Release) are needed to run tests,
            # so build the full solution in Release (incremental; src projects are already built).
            if (-not $WithoutTests) {
                $testBuildResult = Invoke-Build
                if ($testBuildResult.Success -eq $false) {
                    return $false
                }
            }
        }
        else {
            # Development: Build only
            $buildResult = Invoke-Build
            if ($buildResult.Success -eq $false) {
                return $false
            }
        }
        
        # BuildOnly mode: Build only, then EXIT
        if ($BuildOnly) {
            Write-Success "`nBuild completed successfully!"
            return $true
        }
        
        # Test by default unless -WithoutTests specified
        if (-not $WithoutTests) {
            # Determine which tests to run based on TestProject parameter
            $runPowerShell = $false
            $runJavaScript = $false
            $runUnitIntegration = $false
            $runE2E = $false
            $usingRemoteTarget = $false
            
            if (-not $TestProject) {
                # No TestProject specified - run ALL tests (PowerShell first, then .NET)
                $runPowerShell = $true
                $runJavaScript = $true
                $runUnitIntegration = $true
                $runE2E = $true
            }
            elseif ($TestProject -match "E2E") {
                # E2E tests only
                $runE2E = $true
            }
            else {
                # Specific unit/integration test project
                $runUnitIntegration = $true
            }

            # PHASE 3: Server startup is deferred to just before E2E tests inside the loop.
            # See the Invoke-ServerStartup call before PHASE 4 below.
            $e2eBaseUrl = $env:E2E_BASE_URL
            $usingRemoteTarget = $runE2E -and $e2eBaseUrl -and $e2eBaseUrl -notmatch 'localhost'
            if ($usingRemoteTarget) {
                Write-Info "E2E_BASE_URL is set to remote target ($e2eBaseUrl) — skipping local server startup"
            }

            # Repeat loop: run test phases N times (default 1 = normal single run)
            $repeatCount = [Math]::Max(1, $RepeatTests)
            $repeatResults = [System.Collections.Generic.List[bool]]::new()

            for ($run = 1; $run -le $repeatCount; $run++) {
                if ($repeatCount -gt 1) {
                    Write-Host ""
                    Write-Host "══════════════════════════════════════════════════════════════" -ForegroundColor Cyan
                    Write-Host ("  Test run {0} of {1}" -f $run, $repeatCount) -ForegroundColor Cyan
                    Write-Host "══════════════════════════════════════════════════════════════" -ForegroundColor Cyan
                }

                $runSuccess = $true

                # PHASE 1: PowerShell tests (fast, independent, no build needed)
                # Run first because they're fast and don't require servers
                if ($runPowerShell) {
                    $pwshSuccess = Invoke-PowerShellTests -TestName $TestName
                    if ($pwshSuccess -ne $true) {
                        if ($repeatCount -eq 1) { return $false }
                        $runSuccess = $false
                    }
                    Write-Host ""
                }

                # PHASE 1.5: JavaScript tests (fast, independent, no .NET build needed)
                if ($runJavaScript) {
                    $jsSuccess = Invoke-JavaScriptTests
                    if ($jsSuccess -ne $true) {
                        if ($repeatCount -eq 1) { return $false }
                        $runSuccess = $false
                    }
                    Write-Host ""
                }
                
                # PHASE 2: Unit and integration tests (fast, no servers)
                if ($runUnitIntegration) {
                    $unitSuccess = Invoke-UnitAndIntegrationTests -TestProject $TestProject -TestName $TestName
                    if ($unitSuccess -ne $true) {
                        if ($repeatCount -eq 1) { return $false }
                        $runSuccess = $false
                    }
                }
            
                # PHASE 3+4: Start servers (first run or if unhealthy) then run E2E tests
                if ($runE2E) {
                    if (-not $usingRemoteTarget) {
                        # SrcRebuilt only matters on first run — subsequent runs reuse running servers
                        $srcRebuiltArg = if ($run -eq 1) { $buildResult.SrcRebuilt } else { $false }
                        $serversStarted = Invoke-ServerStartup -Environment $Environment -Docker:$Docker -SrcRebuilt $srcRebuiltArg
                        if ($serversStarted -ne $true) {
                            if ($repeatCount -eq 1) { return $false }
                            $runSuccess = $false
                        }
                    }
                    if ($runSuccess) {
                        $e2eSuccess = Invoke-E2ETests -TestName $TestName -UseDocker:$Docker
                        if (-not $e2eSuccess) { $runSuccess = $false }
                    }
                }

                $repeatResults.Add($runSuccess)

                # Clean up orphaned browser processes between runs (but not on the last run)
                if ($run -lt $repeatCount) {
                    Stop-OrphanedTestProcesses -Silent
                }
            }

            # Repeat summary (only shown when N > 1)
            if ($repeatCount -gt 1) {
                $passCount = ($repeatResults | Where-Object { $_ }).Count
                $failCount = $repeatCount - $passCount
                $summaryColor = if ($failCount -eq 0) { "Green" } else { "Yellow" }
                Write-Host ""
                Write-Host "══════════════════════════════════════════════════════════════" -ForegroundColor $summaryColor
                Write-Host ("  Repeat summary: {0}/{1} runs passed" -f $passCount, $repeatCount) -ForegroundColor $summaryColor
                Write-Host "══════════════════════════════════════════════════════════════" -ForegroundColor $summaryColor
                Write-Host ""
                $e2eSuccess = $failCount -eq 0
            }
            
            # Show appropriate success message - servers run in background now
            if ($runE2E) {
                Write-Host ""
                if ($e2eSuccess) {
                    if ($usingRemoteTarget) {
                        Write-Success "All E2E tests passed against $e2eBaseUrl"
                    }
                    else {
                        Write-Success "All tests passed! Servers are running in background."
                    }
                }
                else {
                    Write-Error "E2E tests failed."
                    if (-not $usingRemoteTarget) {
                        Write-Error "Servers are still running for debugging."
                    }
                    Write-Error "Tip: Use 'Run -TestProject E2E -TestName <pattern>' to re-run specific tests."
                }
                Write-Host ""
            }
            else {
                Write-Host ""
                Write-Success "All tests passed!"
                Write-Host ""
                return $true
            }
        }
        else {
            # -WithoutTests: Start servers directly
            $serversStarted = Invoke-ServerStartup -Environment $Environment -Docker:$Docker -SrcRebuilt $buildResult.SrcRebuilt
            if ($serversStarted -ne $true) {
                return $false
            }
        }
    
        # Servers are running in background - show info (only when running locally)
        if ($WithoutTests -or ($runE2E -and -not $usingRemoteTarget)) {
            Write-Step "Services (running in background)"
            Write-Info "API: https://localhost:5001 (Swagger: https://localhost:5001/swagger)"
            Write-Info "Web: https://localhost:5003"
            Write-Info "Dashboard: http://localhost:18888 (Aspire Dashboard)"
            Write-Step "Log files"
            
            # Show appropriate logs based on mode and environment
            $envLower = $Environment.ToLower()
            
            if ($Docker) {
                # Docker mode: Logs in containers + mounted to .tmp/logs
                Write-Host "  Docker logs:  docker compose logs <service> (api, web, aspire-dashboard, postgres)" -ForegroundColor Gray
            }
            elseif ($Environment -eq "Production" -or $Environment -eq "Staging") {
                # Production/Staging mode: Separate console logs + application logs
                Write-Host "  API console:  .tmp/logs/api-console.log" -ForegroundColor Gray
                Write-Host "  Web console:  .tmp/logs/web-console.log" -ForegroundColor Gray

            }
            else {
                # Development mode: Combined Aspire console + application logs
                Write-Host "  Console:      .tmp/logs/console.log (Aspire - combined output)" -ForegroundColor Gray
            }

            Write-Host "  API logs:     .tmp/logs/api-$envLower.log" -ForegroundColor Gray
            Write-Host "  Web logs:     .tmp/logs/web-$envLower.log" -ForegroundColor Gray
            
            Write-Host ""
        }

        # Return success/failure based on what ran
        if (-not $WithoutTests -and $runE2E) {
            return $e2eSuccess
        }
        return $true
    }
    catch {
        Write-Error "`nFunction failed: $($_.Exception.Message)"
        Write-Host $_.ScriptStackTrace -ForegroundColor DarkGray
        
        # Clean up on error
        Write-Info "`nCleaning up after error..."
        Stop-OrphanedTestProcesses -Silent
        
        throw
    }
    finally {
        # Always restore E2E_NETWORK_THROTTLE to its previous value so throttling doesn't
        # leak into subsequent commands in the same terminal session.
        if ($NetworkProfile) {
            $env:E2E_NETWORK_THROTTLE = $previousNetworkProfile
        }

        # Always return to workspace root
        Set-Location $workspaceRoot
        Write-Host "Back at workspace root: $workspaceRoot`nThis terminal is now free to use"
    }
}

# Export functions
Export-ModuleMember -Function Run, Stop-Servers, Stop-OrphanedTestProcesses, Start-McpInspector, Start-PostgresContainer
