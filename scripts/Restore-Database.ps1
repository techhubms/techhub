#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Downloads and restores the production PostgreSQL database to the local development environment.

.DESCRIPTION
    Performs a logical dump of the production TechHub PostgreSQL database (content_items and
    related tables only) and restores it to the target environment. This replaces the need to
    run ContentSyncService locally — developers get a production data snapshot
    instead of processing markdown files. ContentSync has been removed from production; the
    database is now the single source of truth.

    Prerequisites:
    - pg_dump and psql (or pg_restore) installed locally (PostgreSQL client tools)
    - VPN connection to the production environment (production DB is behind a private endpoint)
    - Azure CLI authenticated (for fetching connection parameters if not provided manually)

.PARAMETER Target
    Target environment to restore the database into. Options:
    - local:   Restores to the local Docker Compose PostgreSQL instance.
    - disk:    Dumps to the .tmp/ folder only (no restore). Useful for backups.

.PARAMETER ProductionConnectionString
    Optional. Full PostgreSQL connection string for the production database.
    Format: Host=<host>;Database=techhub;Username=<user>;Password=<pass>;SSL Mode=Require
    When omitted, the script attempts to read it from environment variables or Azure secrets.

.PARAMETER ProductionEntraUser
    Optional. PostgreSQL role mapped to your signed-in Azure CLI user or an Entra group.
    Uses an Entra access token instead of fetching the administrator password from Key Vault.
    Defaults to TECHHUB_PROD_DB_ENTRA_USER. Requires PostgreSQL client tools 17 or newer
    and permission to dump the production database. Cannot be combined with a connection string.

.PARAMETER TargetConnectionString
    Optional. Full PostgreSQL connection string for the target database.
    When omitted, defaults to the local Docker Compose connection string.

.PARAMETER OutputPath
    Optional. Path where the database dump file is saved before restoring.
    Defaults to .tmp/db-restore-<timestamp>.dump

.PARAMETER SkipDump
    Skip the dump step and use the file at OutputPath (must already exist).

.PARAMETER UseExistingDump
    Skip downloading from production and reuse the newest db-restore-*.dump or db-backup-*.dump
    file in the workspace .tmp/ directory, by last modification time. Fails if none exists.
    Cannot be combined with OutputPath; use SkipDump with OutputPath to select a specific file.

.PARAMETER SkipRestore
    Perform the dump but skip the restore step (dump only).

.PARAMETER TablesOnly
    Only dump and restore the content tables (content_items, content_tags_expanded, _migrations).
    Recommended to avoid restoring users, permissions, or infrastructure tables.

.EXAMPLE
    # Restore production data to local development environment
    ./scripts/Restore-Database.ps1 -Target local

.EXAMPLE
    # Dump production data to file only (no restore)
    ./scripts/Restore-Database.ps1 -Target local -SkipRestore

.EXAMPLE
    # Backup production data to .tmp/ folder
    ./scripts/Restore-Database.ps1 -Target disk

.EXAMPLE
    # Restore a previously downloaded dump to local
    ./scripts/Restore-Database.ps1 -Target local -SkipDump -OutputPath .tmp/db-restore-20260101.dump

.EXAMPLE
    # Restore the latest saved dump without contacting production
    ./scripts/Restore-Database.ps1 -Target local -UseExistingDump
#>

param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('local', 'disk')]
    [string]$Target,

    [Parameter(Mandatory = $false)]
    [string]$ProductionConnectionString,

    [Parameter(Mandatory = $false)]
    [ValidatePattern('^[^;=\r\n]+$')]
    [string]$ProductionEntraUser,

    [Parameter(Mandatory = $false)]
    [string]$TargetConnectionString,

    [Parameter(Mandatory = $false)]
    [string]$OutputPath,

    [Parameter(Mandatory = $false)]
    [switch]$UseExistingDump,

    [switch]$SkipDump,
    [switch]$SkipRestore,

    [switch]$TablesOnly
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

# ============================================================================
# CONFIGURATION
# ============================================================================

$workspaceRoot = if (Test-Path (Join-Path $PSScriptRoot "../src")) {
    (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
} else {
    $PSScriptRoot
}

$tmpDir = Join-Path $workspaceRoot ".tmp"
if (-not (Test-Path $tmpDir)) {
    New-Item -ItemType Directory -Path $tmpDir -Force | Out-Null
}

$timestamp = Get-Date -Format 'yyyyMMddHHmmss'
if ($UseExistingDump) {
    if ($OutputPath) {
        throw "UseExistingDump cannot be combined with OutputPath. Use -SkipDump -OutputPath to select a specific file."
    }

    $existingDumps = @(Get-ChildItem -LiteralPath $tmpDir -File |
        Where-Object { $_.Name -like 'db-restore-*.dump' -or $_.Name -like 'db-backup-*.dump' } |
        Sort-Object -Property @{ Expression = 'LastWriteTimeUtc'; Descending = $true }, FullName)

    if ($existingDumps.Count -eq 0) {
        throw "No existing database dump found in $tmpDir. Download one first without -UseExistingDump."
    }

    $OutputPath = $existingDumps[0].FullName
    $SkipDump = [switch]$true
}
elseif (-not $OutputPath) {
    $prefix = if ($Target -eq 'disk') { 'db-backup' } else { 'db-restore' }
    $OutputPath = Join-Path $tmpDir "$prefix-$timestamp.dump"
}

# Default local connection string (matches docker-compose.yml)
$localConnectionString = "Host=localhost;Port=5432;Database=techhub;Username=techhub;Password=localdev"

# Production resource identifiers (shared by the Key Vault password fetch and the
# PostgreSQL firewall allow-list logic below).
$prodResourceGroup = "rg-techhub-prod"
$prodPostgresServer = "psql-techhub-prod"

# Tables to include when -TablesOnly is specified
$contentTables = @(
    "content_items",
    "content_tags_expanded",
    "_migrations",
    "content_processing_jobs",
    "rss_feed_configs",
    "processed_urls"
)

# ============================================================================
# HELPERS
# ============================================================================

function Write-Step {
    param([string]$Message)
    Write-Host ""
    Write-Host "=> $Message" -ForegroundColor Cyan
}

function Write-Ok {
    param([string]$Message)
    Write-Host "   [OK] $Message" -ForegroundColor Green
}

function Write-Fail {
    param([string]$Message)
    Write-Host "   [FAIL] $Message" -ForegroundColor Red
}

function Write-Detail {
    param([string]$Message)
    Write-Host "   $Message" -ForegroundColor Gray
}

function Get-CurrentOutboundIp {
    foreach ($ipProvider in @('https://checkip.amazonaws.com', 'https://api.ipify.org', 'https://icanhazip.com')) {
        try {
            $ipResponse = (Invoke-RestMethod -Uri $ipProvider -TimeoutSec 10).Trim()
            if ($ipResponse -match '^\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}$') {
                return $ipResponse
            }
        } catch {}
    }
    return $null
}

function Parse-ConnectionString {
    param([string]$ConnectionString)

    $parts = @{}
    foreach ($part in $ConnectionString.Split(';')) {
        $kv = $part.Split('=', 2)
        if ($kv.Count -eq 2) {
            $parts[$kv[0].Trim()] = $kv[1].Trim()
        }
    }
    return $parts
}

function Get-PgEnv {
    param([hashtable]$Params)
    $pgEnv = @{
        PGHOST     = $Params['Host']
        PGPORT     = if ($Params.ContainsKey('Port')) { $Params['Port'] } else { '5432' }
        PGDATABASE = $Params['Database']
        PGUSER     = $Params['Username']
        PGPASSWORD = $Params['Password']
        PGSSLMODE  = if ($Params.ContainsKey('SSL Mode')) {
            switch ($Params['SSL Mode'].ToLowerInvariant() -replace ' ', '') {
                'verifyfull' { 'verify-full' }
                'verifyca' { 'verify-ca' }
                default { $_ }
            }
        } else { 'prefer' }
    }
    if ($Params.ContainsKey('Root Certificate')) {
        $pgEnv.PGSSLROOTCERT = $Params['Root Certificate']
    }
    return $pgEnv
}

function Invoke-PgDump {
    param(
        [hashtable]$PgEnv,
        [string]$OutputFile,
        [string[]]$Tables
    )

    Write-Detail "Running pg_dump..."

    $args = @(
        "--format=custom",
        "--no-password",
        "--no-owner",
        "--no-acl",
        "--file=$OutputFile"
    )

    if ($Tables.Count -gt 0) {
        foreach ($table in $Tables) {
            $args += "--table=$table"
        }
    }

    $previousEnvironment = @{}
    try {
        foreach ($name in $PgEnv.Keys) {
            $previousEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
            [Environment]::SetEnvironmentVariable($name, $PgEnv[$name], 'Process')
        }
        & pg_dump @args
        $dumpExitCode = $LASTEXITCODE
    }
    finally {
        foreach ($name in $previousEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($name, $previousEnvironment[$name], 'Process')
        }
    }

    if ($dumpExitCode -ne 0) {
        Write-Fail "pg_dump failed with exit code $dumpExitCode"
        exit 1
    }
}

function Invoke-PgRestore {
    param(
        [hashtable]$PgEnv,
        [string]$InputFile,
        [switch]$DropAndRecreate
    )

    $env:PGHOST = $PgEnv.PGHOST
    $env:PGPORT = $PgEnv.PGPORT
    $env:PGDATABASE = $PgEnv.PGDATABASE
    $env:PGUSER = $PgEnv.PGUSER
    $env:PGPASSWORD = $PgEnv.PGPASSWORD
    $env:PGSSLMODE = $PgEnv.PGSSLMODE

    if ($DropAndRecreate) {
        # Drop and recreate the database from scratch so no stale tables remain.
        # Connect to the 'postgres' maintenance DB to issue DROP/CREATE.
        Write-Detail "Dropping and recreating database '$($PgEnv.PGDATABASE)'..."
        $resetSql = @"
SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '$($PgEnv.PGDATABASE)' AND pid <> pg_backend_pid();
DROP DATABASE IF EXISTS "$($PgEnv.PGDATABASE)";
CREATE DATABASE "$($PgEnv.PGDATABASE)" OWNER "$($PgEnv.PGUSER)";
"@
        $resetSql | & psql `
            --host $PgEnv.PGHOST `
            --port $PgEnv.PGPORT `
            --username $PgEnv.PGUSER `
            --dbname postgres `
            --no-password `
            -f - 2>&1 | Out-Null

        if ($LASTEXITCODE -ne 0) {
            Write-Fail "Failed to drop/recreate database."
            exit 1
        }
        Write-Detail "Database recreated."
    }

    Write-Detail "Running pg_restore..."

    $args = @(
        "--no-owner",
        "--no-acl",
        "--single-transaction",
        "--dbname=postgresql://$($PgEnv.PGUSER)@$($PgEnv.PGHOST):$($PgEnv.PGPORT)/$($PgEnv.PGDATABASE)",
        $InputFile
    )

    & pg_restore @args

    $env:PGPASSWORD = $null
    $env:PGSSLMODE = $null

    if ($LASTEXITCODE -ne 0) {
        # pg_restore exits with 1 even on partial success (warnings); only fail on exit code > 1
        if ($LASTEXITCODE -gt 1) {
            Write-Fail "pg_restore failed with exit code $LASTEXITCODE"
            exit 1
        }
        Write-Host "   [WARN] pg_restore completed with warnings (exit code 1 - usually safe to ignore)" -ForegroundColor Yellow
    }
}

# ============================================================================
# BANNER
# ============================================================================

Write-Host ""
Write-Host "===============================================================" -ForegroundColor DarkCyan
Write-Host "  TechHub Database Restore" -ForegroundColor White
Write-Host "  Target      : $Target" -ForegroundColor Gray
Write-Host "  Tables only : $($TablesOnly.IsPresent)" -ForegroundColor Gray
Write-Host "  Dump file   : $OutputPath" -ForegroundColor Gray
Write-Host "===============================================================" -ForegroundColor DarkCyan

# ============================================================================
# VALIDATE PREREQUISITES
# ============================================================================

Write-Step "Validating prerequisites"

# Check for pg_dump / pg_restore
$pgDump = Get-Command pg_dump -ErrorAction SilentlyContinue
if (-not $pgDump) {
    Write-Fail "pg_dump not found. Install PostgreSQL client tools (e.g. 'apt install postgresql-client' or install PostgreSQL)."
    exit 1
}
Write-Ok "pg_dump found: $($pgDump.Source)"

$pgRestore = Get-Command pg_restore -ErrorAction SilentlyContinue
if (-not $pgRestore) {
    Write-Fail "pg_restore not found. Install PostgreSQL client tools."
    exit 1
}
Write-Ok "pg_restore found: $($pgRestore.Source)"

# ============================================================================
# RESOLVE CONNECTION STRINGS
# ============================================================================

Write-Step "Resolving connection strings"

# Production connection string — only needed when actually dumping
if (-not $SkipDump) {
    if ($ProductionEntraUser -and $ProductionConnectionString) {
        throw "ProductionEntraUser cannot be combined with ProductionConnectionString."
    }
    if (-not $ProductionConnectionString) {
        $ProductionConnectionString = $env:TECHHUB_PROD_DB_CONNECTION_STRING
    }
    if (-not $ProductionConnectionString -and -not $ProductionEntraUser) {
        $ProductionEntraUser = $env:TECHHUB_PROD_DB_ENTRA_USER
    }
    if ($ProductionEntraUser -and $ProductionConnectionString) {
        throw "ProductionEntraUser cannot be combined with TECHHUB_PROD_DB_CONNECTION_STRING."
    }
}

if (-not $SkipDump -and $ProductionEntraUser) {
    if ([string]::IsNullOrWhiteSpace($ProductionEntraUser) -or $ProductionEntraUser -match '[;=\r\n]') {
        throw "ProductionEntraUser must be a database role without connection-string separators."
    }
    $serverFqdn = az postgres flexible-server show `
        --name $prodPostgresServer `
        --resource-group $prodResourceGroup `
        --query fullyQualifiedDomainName -o tsv
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($serverFqdn)) {
        throw "Could not retrieve the production PostgreSQL FQDN. Ensure Azure CLI is logged in."
    }
    $accessToken = az account get-access-token --resource-type oss-rdbms --query accessToken -o tsv
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($accessToken)) {
        throw "Could not acquire a PostgreSQL Entra access token. Ensure Azure CLI is logged in to the database tenant."
    }
    $ProductionConnectionString = "Host=$($serverFqdn.Trim());Database=techhub;Username=$($ProductionEntraUser.Trim());Password=$($accessToken.Trim());SSL Mode=VerifyFull;Root Certificate=system"
    Write-Ok "Production connection configured for Entra authentication with verified TLS"
}

if (-not $SkipDump -and -not $ProductionConnectionString) {
    # Try to fetch from Azure (requires az CLI login and VPN access)
    Write-Detail "Attempting to read production connection string from Azure..."
    try {
        $prodRg = $prodResourceGroup
        $prodServer = $prodPostgresServer
        $prodDb = "techhub"
        $adminUser = "techhubadmin"

        # Get PostgreSQL server FQDN
        $serverFqdn = az postgres flexible-server show `
            --name $prodServer `
            --resource-group $prodRg `
            --query fullyQualifiedDomainName `
            -o tsv 2>$null

        if ($serverFqdn -and $LASTEXITCODE -eq 0) {
            Write-Host "   Production server: $serverFqdn" -ForegroundColor Yellow

            # Try to fetch password from Key Vault.
            # The Key Vault is IP-restricted, so temporarily add the current outbound IP
            # if the first attempt fails (matching the pattern in Sync-KeyVaultSecrets.ps1).
            $adminPassword = $null
            $kvVaultName = "kv-techhub-prod"
            $kvSecretName = "techhub-prod-postgres-admin-password"
            $kvIpWasAdded = $false
            $kvAddedIpCidr = $null
            try {
                # First attempt — IP may already be in the allow-list
                $kvPw = (az keyvault secret show `
                    --vault-name $kvVaultName `
                    --name $kvSecretName `
                    --query value -o tsv 2>$null)

                if ($LASTEXITCODE -ne 0) {
                    # Access denied — detect current outbound IP and add it to the KV firewall
                    Write-Detail "Key Vault access restricted — detecting current IP to add firewall rule..."
                    $currentIp = Get-CurrentOutboundIp

                    if ($currentIp) {
                        $kvAddedIpCidr = "$currentIp/32"
                        Write-Detail "Adding $currentIp to Key Vault firewall..."
                        az keyvault network-rule add `
                            --name $kvVaultName `
                            --ip-address $kvAddedIpCidr `
                            --output none 2>$null
                        if ($LASTEXITCODE -eq 0) {
                            $kvIpWasAdded = $true
                            Write-Detail "Waiting for firewall rule to propagate..."
                            $kvElapsed = 0
                            while ($kvElapsed -lt 60) {
                                Start-Sleep -Seconds 5
                                $kvElapsed += 5
                                az keyvault secret list --vault-name $kvVaultName --query '[]' --output none 2>$null
                                if ($LASTEXITCODE -eq 0) { break }
                                Write-Detail "  Still propagating (${kvElapsed}s)..."
                            }
                            # Retry secret fetch after firewall rule is active
                            $kvPw = (az keyvault secret show `
                                --vault-name $kvVaultName `
                                --name $kvSecretName `
                                --query value -o tsv 2>$null)
                        }
                    }
                }

                if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($kvPw)) {
                    $adminPassword = $kvPw.Trim()
                    Write-Ok "Retrieved production password from Key Vault"
                }
            } catch {
                Write-Detail "Key Vault fetch error: $($_.Exception.Message)"
            } finally {
                if ($kvIpWasAdded -and $kvAddedIpCidr) {
                    Write-Detail "Removing temporary Key Vault firewall rule ($kvAddedIpCidr)..."
                    az keyvault network-rule remove `
                        --name $kvVaultName `
                        --ip-address $kvAddedIpCidr `
                        --output none 2>$null
                }
            }

            if (-not $adminPassword) {
                # Fall back to interactive prompt
                $securePassword = Read-Host -Prompt "   Enter production database password for '$adminUser'" -AsSecureString
                $adminPassword = [System.Runtime.InteropServices.Marshal]::PtrToStringAuto(
                    [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($securePassword)
                )
            }

            if (-not $adminPassword) {
                Write-Fail "Password is required to connect to the production database."
                exit 1
            }
            $ProductionConnectionString = "Host=$serverFqdn;Database=$prodDb;Username=$adminUser;Password=$adminPassword;SSL Mode=Require"
            Write-Ok "Retrieved production server FQDN: $serverFqdn"
        }
        else {
            Write-Fail "Could not retrieve production PostgreSQL FQDN. Ensure you are logged in to Azure CLI and connected via VPN."
            Write-Fail "Alternatively, provide -ProductionConnectionString parameter."
            exit 1
        }
    }
    catch {
        Write-Fail "Failed to retrieve production connection string: $($_.Exception.Message)"
        exit 1
    }
}
if (-not $SkipDump) {
    Write-Ok "Production connection string resolved"
}

# Target connection string
if (-not $TargetConnectionString) {
    if ($Target -eq 'local') {
        $TargetConnectionString = $localConnectionString
        Write-Ok "Target: local Docker Compose PostgreSQL"
    }
    elseif ($Target -eq 'disk') {
        # Disk target only dumps — no target connection needed.
        $SkipRestore = $true
        Write-Ok "Target: disk (.tmp/ backup only)"
    }
}

# ============================================================================
# DUMP
# ============================================================================

if (-not $SkipDump) {
    Write-Step "Dumping production database"

    $prodParams = Parse-ConnectionString -ConnectionString $ProductionConnectionString
    $prodPgEnv = Get-PgEnv -Params $prodParams

    [string[]]$tablesToDump = @(if ($TablesOnly) { $contentTables })

    if ($tablesToDump.Count -gt 0) {
        Write-Detail "Dumping tables: $($tablesToDump -join ', ')"
    }
    else {
        Write-Detail "Dumping entire database"
    }

    # Production PostgreSQL only allows connections from the static ADMIN_IP_ADDRESSES
    # allow-list (applied at infra-deploy time) — public access is otherwise disabled.
    # Temporarily add the caller's current outbound IP so ad-hoc local restores don't
    # require updating that list and redeploying infrastructure (mirrors the Key Vault
    # firewall pattern above). Always removed afterward, even if the dump fails.
    $pgFirewallRuleName = "allow-temp-restore-$([Guid]::NewGuid().ToString('N').Substring(0, 8))"
    $pgIpWasAdded = $false
    try {
        $currentIp = Get-CurrentOutboundIp
        if ($currentIp) {
            Write-Detail "Adding temporary PostgreSQL firewall rule for $currentIp..."
            az postgres flexible-server firewall-rule create `
                --resource-group $prodResourceGroup `
                --server-name $prodPostgresServer `
                --name $pgFirewallRuleName `
                --start-ip-address $currentIp `
                --end-ip-address $currentIp `
                --output none 2>$null
            if ($LASTEXITCODE -eq 0) {
                $pgIpWasAdded = $true
                Write-Ok "Added temporary firewall rule for $currentIp"
                Write-Detail "Waiting for firewall rule to propagate..."
                Start-Sleep -Seconds 15
            }
            else {
                Write-Host "   [WARN] Could not add PostgreSQL firewall rule automatically — ensure your IP is in ADMIN_IP_ADDRESSES or connect via VPN" -ForegroundColor Yellow
            }
        }
        else {
            Write-Host "   [WARN] Could not detect current outbound IP — ensure your IP is in ADMIN_IP_ADDRESSES or connect via VPN" -ForegroundColor Yellow
        }

        Invoke-PgDump -PgEnv $prodPgEnv -OutputFile $OutputPath -Tables $tablesToDump
    }
    finally {
        if ($pgIpWasAdded) {
            Write-Detail "Removing temporary PostgreSQL firewall rule ($pgFirewallRuleName)..."
            az postgres flexible-server firewall-rule delete `
                --resource-group $prodResourceGroup `
                --server-name $prodPostgresServer `
                --name $pgFirewallRuleName `
                --yes `
                --output none 2>$null
        }
    }

    $dumpSizeMb = [math]::Round((Get-Item $OutputPath).Length / 1MB, 1)
    Write-Ok "Dump complete: $OutputPath ($dumpSizeMb MB)"
}
else {
    Write-Step "Skipping dump (using existing file)"
    if (-not (Test-Path $OutputPath)) {
        Write-Fail "Dump file not found: $OutputPath"
        exit 1
    }
    Write-Ok "Using existing dump: $OutputPath"
}

# ============================================================================
# RESTORE
# ============================================================================

if (-not $SkipRestore) {
    Write-Step "Restoring to $Target"

    $targetParams = Parse-ConnectionString -ConnectionString $TargetConnectionString
    $targetPgEnv = Get-PgEnv -Params $targetParams

    Write-Detail "Target: $($targetPgEnv.PGHOST):$($targetPgEnv.PGPORT)/$($targetPgEnv.PGDATABASE)"

    # Stop app servers first so they don't hold DB connections that would race
    # with DROP DATABASE, then drop and recreate for a clean slate.
    if ($Target -eq 'local') {
        Write-Step "Stopping local app servers"
        docker compose stop api web 2>&1 | Out-Null
        docker compose rm -f api web 2>&1 | Out-Null
        foreach ($port in @(5001, 5003)) {
            $pids = lsof -ti ":$port" 2>$null
            if ($pids) {
                foreach ($p in $pids) { kill -9 $p 2>$null }
            }
        }
        Write-Ok "Local app servers stopped"

        Write-Step "Ensuring postgres container is running"
        $postgresStatus = docker compose ps --status running postgres 2>&1
        if ($postgresStatus -notmatch 'techhub-postgres') {
            Write-Detail "Starting postgres container..."
            $composeOutput = docker compose up -d postgres 2>&1
            if ($LASTEXITCODE -ne 0) {
                Write-Fail "Could not start the postgres container: $composeOutput"
                exit 1
            }
            # Wait for postgres to be ready
            $retries = 30
            $ready = $false
            while ($retries -gt 0 -and -not $ready) {
                $health = docker inspect --format '{{.State.Health.Status}}' techhub-postgres 2>$null
                if ($health -eq 'healthy') {
                    $ready = $true
                } else {
                    Start-Sleep -Seconds 1
                    $retries--
                }
            }
            if (-not $ready) {
                Write-Fail "Postgres container did not become healthy in time."
                exit 1
            }
        }
        Write-Ok "Postgres is running"
    }


    $dropAndRecreate = $true
    Invoke-PgRestore -PgEnv $targetPgEnv -InputFile $OutputPath -DropAndRecreate:$dropAndRecreate

    Write-Ok "Restore complete"



    # Reset the local database user password to match the local connection string,
    # so the app can connect without changing connection strings.
    if ($Target -eq 'local') {
        Write-Step "Resetting local database password"

        $localTargetParams = Parse-ConnectionString -ConnectionString $TargetConnectionString
        $localUser = $localTargetParams['Username']
        $localPassword = $localTargetParams['Password']

        Write-Detail "Setting password for role '$localUser' to match local connection string"

        $env:PGHOST = $targetPgEnv.PGHOST
        $env:PGPORT = $targetPgEnv.PGPORT
        $env:PGDATABASE = $targetPgEnv.PGDATABASE
        $env:PGUSER = $targetPgEnv.PGUSER
        $env:PGPASSWORD = $targetPgEnv.PGPASSWORD

        & psql -c "ALTER ROLE $localUser WITH PASSWORD '$localPassword';"

        $env:PGPASSWORD = $null

        if ($LASTEXITCODE -ne 0) {
            Write-Fail "Failed to reset local password for role '$localUser'"
            exit 1
        }
        Write-Ok "Local password reset for role '$localUser'"
    }
}
else {
    Write-Step "Skipping restore"
}

# ============================================================================
# SUMMARY
# ============================================================================

Write-Host ""
Write-Host "===============================================================" -ForegroundColor DarkCyan
Write-Host "  Database Restore Complete" -ForegroundColor Green
Write-Host "  Target : $Target" -ForegroundColor Gray
if (-not $SkipDump) {
    Write-Host "  Dump   : $OutputPath" -ForegroundColor Gray
}
Write-Host "===============================================================" -ForegroundColor DarkCyan
Write-Host ""
