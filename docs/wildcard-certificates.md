# Wildcard Certificates

Tech Hub uses **Let's Encrypt wildcard certificates** for `*.hub.ms` and `*.xebia.ms`, stored in Azure Key Vault (`kv-techhub-prod`). Renewal is automated via `certbot-dns-azure` using ACME DNS challenge delegation.

## Architecture

Wildcard certs require **DNS-01 validation** — Let's Encrypt must verify domain ownership by checking a TXT record at `_acme-challenge.<domain>`. Rather than giving certbot access to the entire DNS zone at GoDaddy, challenge records are **delegated to a small Azure DNS zone** (`acme.hub.ms`).

```text
Let's Encrypt asks:  _acme-challenge.hub.ms TXT ?
                           │
                           ▼
GoDaddy DNS:         _acme-challenge.hub.ms CNAME → hub-ms.acme.hub.ms
                           │
                           ▼
Azure DNS zone:      hub-ms.acme.hub.ms TXT → <certbot-generated-token>
```

This means:

- **GoDaddy stays under shared control** — other teams manage their own `xebia.ms` subdomains freely
- **Only two static CNAME records + NS delegation** are needed at GoDaddy (see [prerequisites](#prerequisites))
- **certbot-dns-azure** creates/deletes TXT records in Azure DNS automatically during renewal

## Prerequisites

### One-time GoDaddy setup

Add these CNAME records in GoDaddy DNS for each domain:

| Domain | GoDaddy Record | Type | Value |
|--------|---------------|------|-------|
| `hub.ms` | `_acme-challenge` | CNAME | `hub-ms.acme.hub.ms` |
| `xebia.ms` | `_acme-challenge` | CNAME | `xebia-ms.acme.hub.ms` |

These are permanent — they never need updating.

### One-time GoDaddy NS delegation

After deploying the infrastructure (which creates the `acme.hub.ms` zone), add NS records for `acme` in the `hub.ms` zone at GoDaddy pointing to the Azure DNS nameservers:

```powershell
# Get the nameservers after deploying infra
az network dns zone show --resource-group rg-techhub-prod --name acme.hub.ms --query nameServers -o tsv
```

Add each returned nameserver as an NS record for `acme` in GoDaddy's `hub.ms` zone.

### Tool installation

`certbot` and `certbot-dns-azure` are provided by the devcontainer (see `.devcontainer/post-create.sh`), in an isolated virtual environment with pinned versions because a plain `pip install` hits dependency conflicts. Rebuild the devcontainer if they are missing.

## Azure Infrastructure

The ACME DNS zone is deployed as part of the Phase 1 infrastructure:

- **Bicep module**: `infra/modules/acmeDnsZone.bicep`
- **Deployed by**: `infra/infrastructure.bicep` → `acmeDnsZone` module
- **Resource**: `Microsoft.Network/dnsZones` — `acme.hub.ms` in `rg-techhub-prod`

Deploy with:

```powershell
./scripts/Deploy-Infrastructure.ps1 -Mode deploy
```

### App Service integration

Wildcard certificates from Key Vault are imported into the production App Service Plan and bound to custom domains on each site (API + Web):

- **Certificate loading**: `infra/modules/wildcardCert.bicep` imports the PFX from Key Vault into `Microsoft.Web/certificates`, scoped to the App Service Plan
- **Key Vault access**: Certificate import is performed by the first-party "Microsoft Azure App Service" service principal, not the app's managed identity — it must be granted the Key Vault Certificate User and Key Vault Secrets User roles once per Key Vault (see the prerequisite note in `infra/modules/wildcardCert.bicep`)
- **Domain binding**: `infra/modules/web.bicep` uses `sslState: 'SniEnabled'` with the wildcard cert thumbprint for all custom domains. Every domain must have a matching wildcard certificate configured — there is no automatic fallback. If a certificate is missing for a domain, deployment will fail, ensuring misconfigurations are caught immediately
- **Configuration**: Set `wildcardCertNames` in environment parameter files (e.g., `{ "hub.ms": "wildcard-hub-ms" }`)

> **Note**: `wildcardCert.bicep` is intentionally **not** part of the regular `infrastructure.bicep`/`applications.bicep` deploy cycle — `Microsoft.Web/certificates` resources only re-read the Key Vault secret at deploy time (no auto-refresh on KV secret rotation), so it must be redeployed standalone whenever a new PFX is written to Key Vault. `Renew-WildcardCertificates.ps1` does this automatically after each renewal.

## Certificate Renewal

### Scheduled renewal

The [Renew Wildcard Certificates](../.github/workflows/renew-wildcard-certificates.yml) GitHub Actions workflow runs `Renew-WildcardCertificates.ps1` at 06:00 UTC on the 1st of every month, so the 90-day certificates are always replaced well before they expire. It logs in to Azure with the same OIDC identity as the CD pipeline (the `techhub-ref-main` federated credential), installs certbot with the pinned versions from `.devcontainer/post-create.sh` and uses the `LETSENCRYPT_EMAIL` repository variable for the Let's Encrypt account (default `whistler112@gmail.com`). Run it on demand from the Actions tab (`workflow_dispatch`, optionally as a dry run). GitHub emails a failed scheduled run to the person who last edited the schedule.

### Manual renewal

```powershell
./scripts/Renew-WildcardCertificates.ps1 -Email whistler112@gmail.com
```

The script:

1. Validates prerequisites (Azure CLI, certbot, DNS zone)
2. Generates certbot-dns-azure configuration
3. Runs certbot for each domain (`*.hub.ms` + `hub.ms`, `*.xebia.ms` + `xebia.ms`)
4. Converts PEM certificates to PFX format
5. Temporarily opens the Key Vault firewall for the machine's outbound IP
6. Writes PFX as a secret into Key Vault (`kv-techhub-prod`)
7. Redeploys `infra/modules/wildcardCert.bicep` per domain to import the renewed PFX into the App Service Plan, then rebinds the new certificate's thumbprint to the web app's custom domains (the bindings keep serving the previous certificate until they are rebound; if the import or the binding fails the script exits 1 after cleanup so the scheduled run fails)
8. Restores the Key Vault firewall and cleans up temporary files

> **Note on App Service cert update**: `Microsoft.Web/certificates` reads the Key Vault secret only at deploy time — it does not auto-refresh when the KV secret is rotated. That's why the renewal script redeploys `wildcardCert.bicep` per domain after writing the new PFX to Key Vault, rather than relying on the certificate resource to pick up the change on its own.

### Dry run (test without issuing certificates)

```powershell
./scripts/Renew-WildcardCertificates.ps1 -Email whistler112@gmail.com -DryRun
```

### Force renewal

```powershell
./scripts/Renew-WildcardCertificates.ps1 -Email whistler112@gmail.com -Force
```

### Network access

The Key Vault firewall uses `defaultAction: Deny`, and public access is only enabled when admin IPs are configured (see [network-architecture.md](network-architecture.md#key-vault)). The renewal script automatically detects the machine's outbound IP, adds a temporary firewall rule (`az keyvault network-rule add`), polls until it propagates, then removes it in a `finally` block. No VPN access or manual firewall changes are needed.

## Certificate Details

| Certificate | Key Vault Name | SANs | Validity |
|-------------|---------------|------|----------|
| `*.hub.ms` | `wildcard-hub-ms` | `*.hub.ms`, `hub.ms` | 90 days |
| `*.xebia.ms` | `wildcard-xebia-ms` | `*.xebia.ms`, `xebia.ms` | 90 days |

### Initial seeding

On the first production deploy, the PFX files are supplied through the `WILDCARD_CERT_HUB_MS` and `WILDCARD_CERT_XEBIA_MS` environment variables of a local `Deploy-Infrastructure.ps1` run. `Sync-KeyVaultSecrets.ps1` writes them to the `wildcard-hub-ms` and `wildcard-xebia-ms` Key Vault secrets. It overwrites the Key Vault secret whenever a value is provided and keeps it when the variable is empty, so the certificates are deliberately **not** GitHub secrets: the CD pipeline would otherwise write the original PFX over every renewed certificate, and the private keys would sit in GitHub for no reason. After the first deploy, `Renew-WildcardCertificates.ps1` keeps the Key Vault secrets current.

## Renewal Schedule

Let's Encrypt certificates expire after **90 days**. The [scheduled workflow](#scheduled-renewal) renews every month, leaving a large buffer. The availability tests also warn when fewer than 7 days of certificate lifetime remain (see [telemetry.md](telemetry.md#availability-tests)), so keep them enabled as a safety net.
