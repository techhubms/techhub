#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Keeps the API's PostgreSQL role a non-administrator that owns the application schema.
.DESCRIPTION
    The API runs startup migrations, so it must own the application objects, but it does not need
    to administer the server. Run this as an independent Microsoft Entra administrator. Azure CLI
    must be signed in as that user or as a member of that group, and the caller's IP address must be
    allowed by the server firewall.

    apply moves ownership of every application object in the public schema to the API role, grants it
    CREATE on that schema, removes azure_pg_admin, CREATEDB and CREATEROLE, and clears the Entra
    administrator flag, in one transaction. It creates the role first when it does not exist yet, as
    on a newly deployed server. rollback gives the role its administrator rights back.

    Never delete the API's Microsoft Entra administrator entry in Azure while it is still listed:
    Azure implements that as DROP ROLE.
.PARAMETER Mode
    check reports the current state (default), apply and rollback change it.
.PARAMETER EntraUser
    Database role of the Entra administrator: a user principal name or a group name.
.PARAMETER ServerName
    PostgreSQL flexible server name.
.PARAMETER Database
    Application database.
.PARAMETER AppRole
    Database role of the API's managed identity.
.PARAMETER AppPrincipalId
    Entra object ID used when the role has to be created. Defaults to the managed identity named AppRole.
.PARAMETER ResourceGroup
    Resource group of that managed identity.
.EXAMPLE
    ./scripts/Set-DatabaseLeastPrivilege.ps1 -EntraUser techhub-db-admins
.EXAMPLE
    ./scripts/Set-DatabaseLeastPrivilege.ps1 -EntraUser techhub-db-admins -Mode apply
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [Parameter(Mandatory = $false)]
    [ValidateSet('check', 'apply', 'rollback')]
    [string]$Mode = 'check',

    [Parameter(Mandatory = $true)]
    [string]$EntraUser,

    [Parameter(Mandatory = $false)]
    [string]$ServerName = 'psql-techhub-prod',

    [Parameter(Mandatory = $false)]
    [string]$Database = 'techhub',

    [Parameter(Mandatory = $false)]
    [string]$AppRole = 'id-techhub-prod',

    [Parameter(Mandatory = $false)]
    [guid]$AppPrincipalId,

    [Parameter(Mandatory = $false)]
    [string]$ResourceGroup = 'rg-techhub-prod'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Invoke-Sql {
    param([string]$DatabaseName, [string]$Sql)
    $output = $Sql | psql -X -q -A -t -h "$($ServerName).postgres.database.azure.com" -U $EntraUser -d $DatabaseName -v ON_ERROR_STOP=1 -v "app=$AppRole" @script:psqlVariables -f -
    if ($LASTEXITCODE -ne 0) { throw "psql failed against database '$DatabaseName'" }
    return @($output | Where-Object { $_ })
}

$stateSql = @'
SELECT 'role=' || EXISTS (SELECT 1 FROM pg_roles WHERE rolname = :'app');
SELECT 'administrator=' || (pg_has_role(oid, 'azure_pg_admin', 'MEMBER') OR rolcreatedb OR rolcreaterole)
FROM pg_roles WHERE rolname = :'app';
SELECT 'adminFlag=' || EXISTS (
    SELECT 1 FROM pg_shseclabel l JOIN pg_roles r ON r.oid = l.objoid
    WHERE r.rolname = :'app' AND l.provider = 'pgaadauth' AND l.label ~ ',admin(,|$)');
SELECT 'schemaCreate=' || has_schema_privilege(oid, 'public', 'CREATE') FROM pg_roles WHERE rolname = :'app';
SELECT 'otherOwners=' || count(*) FROM (
    SELECT c.relowner AS owner FROM pg_class c
    WHERE c.relnamespace = 'public'::regnamespace AND c.relkind IN ('r', 'p', 'v', 'm', 'S', 'f')
    UNION ALL SELECT p.proowner FROM pg_proc p WHERE p.pronamespace = 'public'::regnamespace
    UNION ALL SELECT t.typowner FROM pg_type t WHERE t.typnamespace = 'public'::regnamespace AND t.typtype IN ('e', 'd')
) objects WHERE pg_get_userbyid(owner) <> :'app';
'@

# Tables go first: sequences linked to a column follow their table and cannot be changed on their own.
$applySql = @'
BEGIN;
-- A new owner needs CREATE on the schema before ownership can move to it.
GRANT CREATE ON SCHEMA public TO :"app";
SELECT format('ALTER %s public.%I OWNER TO %I',
    CASE c.relkind WHEN 'v' THEN 'VIEW' WHEN 'm' THEN 'MATERIALIZED VIEW' WHEN 'f' THEN 'FOREIGN TABLE' ELSE 'TABLE' END,
    c.relname, :'app')
FROM pg_class c
WHERE c.relnamespace = 'public'::regnamespace AND c.relkind IN ('r', 'p', 'v', 'm', 'f')
  AND pg_get_userbyid(c.relowner) <> :'app' \gexec
SELECT format('ALTER SEQUENCE public.%I OWNER TO %I', c.relname, :'app')
FROM pg_class c
WHERE c.relnamespace = 'public'::regnamespace AND c.relkind = 'S' AND pg_get_userbyid(c.relowner) <> :'app'
  AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.objid = c.oid AND d.deptype IN ('a', 'i')) \gexec
SELECT format('ALTER ROUTINE %s OWNER TO %I', p.oid::regprocedure, :'app')
FROM pg_proc p
WHERE p.pronamespace = 'public'::regnamespace AND pg_get_userbyid(p.proowner) <> :'app' \gexec
SELECT format('ALTER TYPE %s OWNER TO %I', t.oid::regtype, :'app')
FROM pg_type t
WHERE t.typnamespace = 'public'::regnamespace AND t.typtype IN ('e', 'd') AND pg_get_userbyid(t.typowner) <> :'app' \gexec
SELECT format('REVOKE azure_pg_admin FROM %I', :'app') WHERE pg_has_role(:'app', 'azure_pg_admin', 'MEMBER') \gexec
ALTER ROLE :"app" NOCREATEDB NOCREATEROLE;
SELECT format('SECURITY LABEL FOR "pgaadauth" ON ROLE %I IS %L', r.rolname, regexp_replace(l.label, ',admin(?=,|$)', ''))
FROM pg_shseclabel l JOIN pg_roles r ON r.oid = l.objoid
WHERE r.rolname = :'app' AND l.provider = 'pgaadauth' \gexec
COMMIT;
'@

$rollbackSql = @'
BEGIN;
GRANT azure_pg_admin TO :"app";
ALTER ROLE :"app" CREATEDB CREATEROLE;
SELECT format('SECURITY LABEL FOR "pgaadauth" ON ROLE %I IS %L', r.rolname, l.label || ',admin')
FROM pg_shseclabel l JOIN pg_roles r ON r.oid = l.objoid
WHERE r.rolname = :'app' AND l.provider = 'pgaadauth' AND l.label !~ ',admin(,|$)' \gexec
COMMIT;
'@

function Get-State {
    $state = @{}
    foreach ($line in Invoke-Sql $Database $stateSql) {
        $name, $value = $line -split '=', 2
        $state[$name] = $value
    }
    return $state
}

function Write-State {
    param([hashtable]$State)
    if ($State['role'] -ne 'true') {
        Write-Host "Role $AppRole does not exist yet."
        return
    }
    Write-Host "Role $($AppRole):"
    Write-Host "  administrator rights        : $($State['administrator'])"
    Write-Host "  Entra administrator flag    : $($State['adminFlag'])"
    Write-Host "  may create in schema public : $($State['schemaCreate'])"
    Write-Host "  objects owned by others     : $($State['otherOwners'])"
}

function Test-LeastPrivilege {
    param([hashtable]$State)
    $State['role'] -eq 'true' -and $State['administrator'] -eq 'false' -and $State['adminFlag'] -eq 'false' -and
    $State['schemaCreate'] -eq 'true' -and $State['otherOwners'] -eq '0'
}

$savedEnvironment = @{}
foreach ($name in 'PGPASSWORD', 'PGSSLMODE', 'PGSSLROOTCERT') { $savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name) }
$script:psqlVariables = @()

try {
    if ($EntraUser -eq $AppRole) { throw 'The administrator must be independent of the application role.' }
    $token = az account get-access-token --resource-type oss-rdbms --query accessToken -o tsv
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($token)) { throw "Could not get a database token. Run 'az login' first." }
    $env:PGPASSWORD = $token
    $env:PGSSLMODE = 'verify-full'
    $env:PGSSLROOTCERT = 'system'

    $state = Get-State
    Write-State $state
    if ($Mode -eq 'check') {
        if (Test-LeastPrivilege $state) { Write-Host 'Least privilege is in place.' }
        else { Write-Host 'Least privilege is not in place. Run with -Mode apply.' }
        return
    }
    if ($Mode -eq 'rollback' -and $state['role'] -ne 'true') { throw "Role $AppRole does not exist." }

    $action = if ($Mode -eq 'apply') { 'Remove administrator rights and take ownership of the application schema' }
    else { 'Restore administrator rights' }
    if (-not $PSCmdlet.ShouldProcess("$AppRole on $ServerName/$Database", $action)) { return }

    if ($state['role'] -ne 'true') {
        if (-not $AppPrincipalId) {
            $principalId = az identity show --name $AppRole --resource-group $ResourceGroup --query principalId -o tsv
            if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($principalId)) { throw "Could not find managed identity $AppRole." }
            $AppPrincipalId = $principalId
        }
        # The Entra role functions only exist in the postgres database.
        $script:psqlVariables = @('-v', "oid=$AppPrincipalId")
        $null = Invoke-Sql 'postgres' "SELECT pg_catalog.pgaadauth_create_principal_with_oid(:'app', :'oid', 'service', false, false);"
        $script:psqlVariables = @()
    }

    $null = Invoke-Sql $Database $(if ($Mode -eq 'apply') { $applySql } else { $rollbackSql })
    $state = Get-State
    Write-State $state
    if ($Mode -eq 'apply' -and -not (Test-LeastPrivilege $state)) { throw 'The role is still not least privileged; see the state above.' }
    if ($Mode -eq 'rollback' -and ($state['administrator'] -ne 'true' -or $state['adminFlag'] -ne 'true')) {
        throw 'Administrator rights were not restored; see the state above.'
    }
    Write-Host "$Mode completed."
}
catch {
    Write-Host "Database privilege change failed: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
finally {
    foreach ($name in $savedEnvironment.Keys) { [Environment]::SetEnvironmentVariable($name, $savedEnvironment[$name]) }
}
