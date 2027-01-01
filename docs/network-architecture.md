# Network Architecture

Tech Hub uses a **single VNet** in the production resource group. App Service sites reach
PostgreSQL over a **private endpoint**, and Key Vault and AI Foundry over **VNet service
endpoints**: their firewalls only accept traffic from the App Service subnets and from
allowlisted admin IPs. Admin access to each service goes through public access with IP-based
firewall rules.

## Topology

```text
Internet
    │
    ├── Web site (app-techhub-web-prod) — public, https://tech.hub.ms, https://tech.xebia.ms
    │       HTTPS on tech.hub.ms, tech.xebia.ms (wildcard TLS from kv-techhub-prod)
    │
    └── Admin IP (allowlisted for Key Vault, PostgreSQL, and AI Foundry)

Prod VNet — vnet-techhub-prod (10.2.0.0/16) [rg-techhub-prod]
    ├── snet-web (10.2.6.0/26) — Web outbound integration, public HTTPS ingress
    │    └── app-techhub-web-prod → API public hostname over HTTPS (subnet-restricted)
    │         Direct private database access is blocked
    │
    ├── snet-app-service (10.2.0.0/23) — API outbound integration
    │    └── app-techhub-api-prod → PostgreSQL private endpoint on TCP 5432
    │         Application ingress accepts only snet-web
    │
    └── snet-private-endpoints (10.2.2.0/27) — private endpoint NICs only
         │
         └── pe-psql-techhub-prod → psql-techhub-prod
                 → App Service sites reach PostgreSQL over the VNet via
                   privatelink.postgres.database.azure.com (Private DNS Zone)
```

## Address Spaces

| VNet | CIDR | Resource Group | Purpose |
|------|------|----------------|---------|
| `vnet-techhub-prod` | `10.2.0.0/16` | `rg-techhub-prod` | Production App Service VNet integration + private endpoints |

There are three subnets:

- `snet-app-service` (`10.2.0.0/23`), delegated to `Microsoft.Web/serverFarms`, is the API's
  outbound integration subnet. Keeping its existing name and range avoids moving the API
- `snet-web` (`10.2.6.0/26`), also delegated to `Microsoft.Web/serverFarms`, is the Web site's
  outbound integration subnet
- `snet-private-endpoints` (`10.2.2.0/27`), hosts the PostgreSQL private endpoint NICs —
  private endpoints cannot share a subnet delegated to
  `Microsoft.Web/serverFarms`

No hub-spoke peering.

Both sites still share `asp-techhub-prod` (Basic B2). An App Service plan supports two VNet
integrations, so separating their outbound subnets needs no additional plan. This is network
segmentation, not separate compute isolation.

### Network Security Groups

| NSG | Applied to | Rules |
|-----|------------|-------|
| `nsg-techhub-web-egress` | `snet-web` | Allow Azure DNS on TCP/UDP 53 and public HTTP/HTTPS on TCP 80/443, including certificate-revocation checks. Deny RFC1918 private destinations before the public web allow, then deny all other outbound traffic |
| `nsg-techhub-api-egress` | `snet-app-service` | Allow Azure DNS and TCP 5432 to the private-endpoint subnet. Deny other RFC1918 private destinations, then allow public HTTP/HTTPS on TCP 80/443 and deny other outbound traffic |
| `nsg-techhub-postgres` | `snet-private-endpoints` | Allow inbound TCP 5432 only from the API subnet, then deny other inbound traffic before Azure's default VNet allow |

Private-endpoint NSG policies are enabled on `snet-private-endpoints`. Merely attaching an NSG
without this setting would not filter traffic to the database endpoint. The NSGs are stateful,
so replies to permitted connections do not need additional rules.

App Service integration-subnet NSGs filter outbound traffic only. They do not protect public
Web ingress or API ingress, which uses App Service access restrictions. Both sites route
application traffic through their integrations. Container image pulls retain the existing
platform routing and are not covered by these outbound rules.

The API must download feeds and articles from arbitrary public hosts, including HTTP redirects.
The Web site needs public HTTPS for the API, Entra ID, Key Vault and telemetry, and HTTP
for certificate-revocation checks. These rules
reduce private lateral access and restrict ports, but cannot prevent data exfiltration over
allowed HTTP/HTTPS. An NSG does not filter by hostname. Service firewalls and separate
least-privilege identities remain necessary.

**Local database access is unchanged:** an allowlisted admin connects to PostgreSQL's public
endpoint, which does not traverse the private-endpoint subnet NSG. A future VPN client using
the private endpoint would need an explicit allow rule for its client range.

**Rollout:** deploy Phase 1 before Phase 2. Phase 1 creates `snet-web`, attaches the NSGs and
allows both application subnets through Key Vault. Phase 2 changes the API's caller restriction
and moves Web's integration. These writes are not atomic, so use a maintenance window for
the initial move and verify Web/API health, admin login, Key Vault references, database
connections, feed downloads and telemetry before completing it.

## App Service Ingress

Both API and Web sites run on the same **Basic B2 App Service Plan** (`asp-techhub-prod`), each
as a separate Web App for Containers with its own VNet-integrated outbound traffic and its own
inbound access rules.

| App | Ingress | Reachable from internet | Notes |
|-----|---------|------------------------|-------|
| `app-techhub-web-prod` | Public | **Yes** | Custom domains (`tech.hub.ms`, `tech.xebia.ms`); wildcard TLS from Key Vault |
| `app-techhub-api-prod` | `ipSecurityRestrictions` (deny-by-default, allow only the Web site's VNet-integration subnet) | **No** | Internal only; the Web frontend calls the API over the VNet |

The API backend is intentionally not publicly accessible. No path to the API exists from the
internet — not via the custom domains, not via its default `*.azurewebsites.net` hostname. The Web
Blazor frontend calls the API using its `ApiBaseUrl` app setting; with `vnetRouteAllEnabled: true`
on the Web app, all outbound traffic (including API calls) is sourced from the Web site's VNet
integration subnet. The API's `ipSecurityRestrictions` allow only that subnet and deny everything
else by default — so while the API still has a public `*.azurewebsites.net` hostname (there is no
private endpoint on the API), the IP restriction policy effectively blocks all public access.

CORS policy is configured on the API app and restricts allowed origins to the configured
`primaryHosts` (i.e. `tech.hub.ms`, `tech.xebia.ms`), so even if the API were made public,
cross-origin browser requests from unexpected origins would be blocked.

Admin access to Azure resources is controlled via per-resource IP firewall rules using the
`ADMIN_IP_ADDRESSES` environment variable (supports multiple comma-separated IPs).

| Resource | Firewall Mechanism | Access |
|----------|-------------------|--------|
| Key Vault | `networkAcls.virtualNetworkRules` (VNet traffic) + `networkAcls.ipRules` (admin traffic) | App Service sites via service endpoint; admin IPs via public access; default deny, `AzureServices` bypass (see [Key Vault](#key-vault)) |
| PostgreSQL | Private endpoint with NSG (VNet traffic) + per-IP/range firewall rules (admin traffic) | API subnet only via private endpoint; admin IPs via public access; default deny otherwise |
| AI Foundry | `networkAcls.virtualNetworkRules` (VNet traffic) + `networkAcls.ipRules` (admin traffic) | API site via service endpoint; admin IPs via public access; default deny, no trusted-services bypass |
| Log Analytics | Public ingestion + query enabled | RBAC-protected |
| App Insights | Public ingestion + query enabled | RBAC-protected; browser JS SDK over public internet |

### App Service Publishing and Diagnostics

Both production API and Web apps deny all SCM/Kudu traffic with rules independent of application
ingress. SCM and FTP basic publishing authentication are disabled, and FTP/FTPS is disabled. No
additional private endpoints are provisioned.

GitHub Actions uses OIDC-authenticated Azure Resource Manager deployments and container image
updates, not Kudu uploads or publish profiles, so deployment does not require SCM access.
The public Web endpoint and the API's subnet-restricted application endpoint are unchanged.

Kudu console, App Service SSH, and SCM-based log streaming are unavailable, including from
admin IPs. Application deployment failures report site state and recent management activity
instead of container log streams. Management activity does not include container stdout or
startup logs. Production application telemetry remains available through Application Insights and
Log Analytics, and the production sites send their App Service platform logs
(`AppServicePlatformLogs`: container start, stop and exit codes such as 137 for out of memory)
to the Log Analytics workspace, so container restarts can be investigated without SCM access.
Other diagnostic access requiring SCM needs a deliberate, temporary access-rule
change that is removed afterwards.

## Key Vault

The production Key Vault (`kv-techhub-prod`) stores:

- Wildcard TLS certificates for `*.hub.ms` and `*.xebia.ms`
- GitHub registry token (`techhub-github-registry-token`) for App Service sites pulling from ghcr.io
- PostgreSQL admin password (`techhub-prod-postgres-admin-password`) for infrastructure management
- Newsletter ACS endpoint URL (`techhub-prod-newsletter-acs-endpoint`) — written automatically by `Sync-KeyVaultSecrets.ps1` from infra deployment outputs
- Newsletter ACS sender address (`techhub-prod-acs-sender-address`) — written directly by Bicep from the ACS domain output
- Newsletter unsubscribe HMAC key (`techhub-prod-newsletter-unsubscribe-secret`) for signing unsubscribe/confirm links
- E2E rate-limit bypass token (`techhub-prod-e2e-bypass-token`), read by the production Web app so E2E tests are not throttled by the per-IP rate limiter

Security:

- **Public access**: Enabled, but the firewall denies everything except the App Service subnets
  (`networkAcls.virtualNetworkRules`) and admin IPs (`networkAcls.ipRules`). The trusted Microsoft services bypass is on
  (`bypass: 'AzureServices'`) because the App Service certificate import (`Microsoft.Web/certificates`)
  runs outside the customer's VNet and can only reach the public endpoint. With `bypass: 'None'`
  the import fails with a generic "does not have access" error. RBAC is enforced either way.
  `Renew-WildcardCertificates.ps1` also adds and removes a temporary IP rule for the machine it runs on.
- **Service endpoint**: `Microsoft.KeyVault` on `snet-app-service` and `snet-web`. See
  [Service Endpoints Instead of Private Endpoints](#service-endpoints-instead-of-private-endpoints)
- **Authorization**: RBAC (Key Vault Administrator role for admins; secret-scoped Key Vault Secrets
  User grants for each App Service identity). Web reads only the registry and E2E bypass secrets;
  API reads the registry and three newsletter secrets. Neither receives the PostgreSQL admin password
  or wildcard certificates. The old API vault-wide grant is removed only after both sites have
  deployed and all six scoped grants are present.

> **Note:** PostgreSQL connection strings and AI Foundry API keys are no longer stored in Key
> Vault. The application uses managed identity token auth for both services (see below).

## Container Registry (ghcr.io)

Docker images are hosted on **GitHub Container Registry** (`ghcr.io`) as private packages.

- **Push**: GitHub Actions uses `GITHUB_TOKEN` with `packages:write` permission
- **Pull**: App Service sites use a GitHub PAT (`read:packages` scope) stored in Key Vault as
  `techhub-github-registry-token`

This replaces the previous Azure Container Registry (ACR Standard) at a saving of ~€20/month.

## ACME DNS Zone

A public Azure DNS zone (`acme.hub.ms`) is used for automated wildcard certificate renewal via
`certbot-dns-azure`. External DNS (GoDaddy) delegates `_acme-challenge` CNAMEs to this zone so
certbot can create/delete TXT records during renewal without touching GoDaddy DNS.

See [wildcard-certificates.md](wildcard-certificates.md) for details.

## PostgreSQL

Production has a permanent PostgreSQL Flexible Server in `rg-techhub-prod`.

- **Production**: `psql-techhub-prod` — permanent, public access with firewall rules; both password auth (for admin/emergency use) and Entra ID auth enabled
- **Public access**: Enabled with firewall rules for admin IPs only
- **Private endpoint**: `pe-psql-techhub-prod` in `snet-private-endpoints`, resolved via the
  `privatelink.postgres.database.azure.com` Private DNS Zone linked to the VNet
- **The API site** reaches PostgreSQL over the **private endpoint** — traffic stays on the VNet
  and never touches the public internet. This replaced a NAT Gateway (`natgw-techhub-prod`) that
  previously gave the compute layer a single stable outbound public IP for firewall allowlisting;
  the private endpoint removes both the NAT Gateway cost and the public-internet hop entirely.
- **The Web site** cannot connect directly to the private endpoint. It reads and writes content
  through the API, and its outbound subnet is denied by the database endpoint NSG.
- **Admin** reaches PostgreSQL via IP-allowlisted public access

> **Authentication**: The `id-techhub-prod` user-assigned managed identity is registered as the
> Entra administrator on `psql-techhub-prod`. The API site sets `Database:UseEntraAuth=true`
> and acquires Azure AD tokens at runtime via `DefaultAzureCredential` —
> no password in the connection string or Key Vault.
>
## Azure Communication Services (ACS)

The production ACS account (`acs-techhub-prod`) and email service (`eml-techhub-prod`) handle
outbound newsletter email delivery.

- **Location**: global (data residency: Europe)
- **Domain**: customer-managed custom email domain `mail.hub.ms` (`domainManagement: CustomerManaged`).
  The sender address is `newsletter@<MailFrom sender domain of the verified domain>`, created as the
  `newsletter` sender username on that domain. Newsletters are not sent from an Azure-managed
  `azurecomm.net` domain.
- **Domain verification and linking**: ACS only accepts a linked domain after its DNS records are
  verified, so the setup is verify-then-link:
  1. The first infrastructure deploy creates the email service and the domain (`createEmailDomain`),
     but does not link it to the Communication Service (`linkEmailDomain` defaults to `false`).
  2. Add the DNS records that ACS lists for `mail.hub.ms` at the DNS provider and verify the domain in ACS.
  3. Redeploy with `Deploy-Infrastructure.ps1 -LinkEmailDomain` (or set `linkEmailDomain = true` in
     `infra/parameters/prod-infrastructure.bicepparam`, as production does) to link the verified domain.
  4. Every PUT of the domain resets its verification to `NotStarted`, which breaks linking. When the
     domain already exists, `Deploy-Infrastructure.ps1` therefore sets `createEmailDomain = false` so
     later deployments leave it alone.
- **Authentication**: RBAC — the existing ACS-scoped `Contributor` role remains assigned to
  `id-techhub-prod` by default; the API acquires its token via `DefaultAzureCredential`.
  An experimental `TechHub ACS Email Sender` custom role and Contributor removal are available
  only by explicitly opting in with `-EnableAcsEmailSenderRole` or setting the GitHub repository
  variable `TECHHUB_ENABLE_ACS_EMAIL_SENDER_ROLE` to `true`. Microsoft documents its permissions
  for [SMTP](https://learn.microsoft.com/azure/communication-services/quickstarts/email/send-email-smtp/smtp-authentication#assign-a-role-to-the-microsoft-entra-application),
  **not** for this application's EmailClient. Do not opt in until EmailClient authorization is
  established by an authoritative source and validated in an isolated non-production ACS
  environment. Communication Services write still permits management changes. The default does
  not remove Contributor or create the experimental role. No ACS connection string or key is used.
- **Endpoint URL**: Stored in Key Vault as `techhub-prod-newsletter-acs-endpoint`. The URL is
  captured from the infrastructure Bicep output and synced to Key Vault by `Deploy-Infrastructure.ps1`
  via `Sync-KeyVaultSecrets.ps1` after every infrastructure deployment.
- **Sender address**: Stored in Key Vault as `techhub-prod-acs-sender-address`. Written directly
  by the Bicep template from the ACS domain output — no manual input required.

## AI Foundry (OpenAI)

The production AI Foundry account (`oai-techhub-prod`) is secured the same way as Key Vault: a
firewall that denies everything except the production App Service subnet and admin IPs, plus RBAC.

- **Public access**: Enabled, but the firewall denies everything except the production App Service
  subnet (`networkAcls.virtualNetworkRules`) and admin IPs (`networkAcls.ipRules`); `bypass: 'None'`
  (no trusted Microsoft services bypass)
- **Service endpoint**: `Microsoft.CognitiveServices` on `snet-app-service`
- **Authentication**: RBAC — `Cognitive Services OpenAI User` role (`5e0bd9bd-7b93-4f28-af87-19fc36ad61bd`)
  assigned to `id-techhub-prod`. No API key is used; the application acquires an Entra token with
  `DefaultAzureCredential` and the `https://cognitiveservices.azure.com/.default` scope.

**Local development**: After `az login`, `DefaultAzureCredential` uses your user token
automatically, provided you have the `Cognitive Services OpenAI User` RBAC role and connect from
an allowlisted admin IP (`ADMIN_IP_ADDRESSES`) — AI Foundry no longer accepts unrestricted public
traffic. Find your object ID with: `az ad signed-in-user show --query id -o tsv`

## Service Endpoints Instead of Private Endpoints

Key Vault and AI Foundry used to have private endpoints. Those cost about €14 a month together,
including their DNS zones, while service endpoints are free.

- **What stays the same**: only the App Service subnets and admin IPs get through the firewall,
  traffic from the sites stays on the Microsoft network, and every request still needs an Entra
  token with the right role (AI Foundry has key authentication disabled).
- **What is weaker**: the sites connect to the public address of the service, so the firewall
  rules are the only network protection. A wrong rule exposes the login, not the data.
- **PostgreSQL keeps its private endpoint**: Flexible Server does not support service endpoints, and
  the alternative is allowing outbound IP addresses that are shared with other Azure customers.

## Monitoring (Application Insights / Log Analytics)

**Application Insights and Log Analytics have no network restrictions and no Azure Monitor Private
Link Scope (AMPLS)**. Both `publicNetworkAccessForIngestion`
and `publicNetworkAccessForQuery` are left `Enabled`. This is deliberate, not an oversight:

- **Browser (RUM/client-side) telemetry requires public ingestion.** The App Insights JS SDK sends
  telemetry directly from end-user browsers, which cannot reach our VNet. An AMPLS cannot close
  this path, so ingestion has to stay public regardless of any other configuration.
- **Server-side telemetry gets little benefit from an AMPLS here.** App Service telemetry could
  move to a private path via AMPLS, but since ingestion must stay public anyway for the browser
  path above, the security improvement is marginal (only slightly less public egress) relative to
  the added cost/complexity (a private endpoint + DNS zones + AMPLS resource, ~$7-8/month).
- **Query access is intentionally public too**, protected by RBAC, so portal/admin users can query
  without VPN/jumpbox access. An AMPLS would only add value here if we also wanted to force query
  access through the VNet.

If this trade-off changes (e.g. compliance requirements demand private query, or admin access moves
behind a VPN), revisit adding an AMPLS following the same private-endpoint pattern used for
PostgreSQL.

## Deploy Order

1. **Phase 1 - infrastructure** (`infrastructure.bicep` via `Deploy-Infrastructure.ps1`, in `rg-techhub-prod`):
   VNet, monitoring, Key Vault, AI Foundry, the production App Service Plan
   (`asp-techhub-prod`), managed identities and RBAC, PostgreSQL, ACS and the email domain, action group,
   alerts, ACME DNS zone, budget, and policy. No application sites.
2. **Phase 2 - applications** (`applications.bicep` via `Deploy-Applications.ps1`): API and Web App Service
   sites with custom domains bound to the wildcard certificates. Standalone, it reads secrets from Key Vault.
3. **Wildcard certificates** (`wildcardCert.bicep`): deployed standalone by `Renew-WildcardCertificates.ps1`.
No shared or staging resource groups. Everything lives in `rg-techhub-prod`.

The identity cutover also requires the operator federation step in
[Admin Authentication](admin-authentication.md#signing-in-without-a-client-secret).
The [guided bootstrap](admin-authentication.md#guided-identity-cutover) combines Phase 1,
guarded preview cleanup and verified federation publication without granting CI Graph permissions.
Its default mode previews Phase 1 only. Existing
secrets must exist before Phase 1 can create their scoped assignments. The deployment principal
needs permission to create role assignments and, only for the experimental ACS opt-in, the custom
role definition. Before Phase 1 can remove the named preview identity, an operator must confirm
that the deployment account can inventory **every subscription in the tenant**, independently
check references not represented in Azure Resource Graph, freeze identity attachments during
cleanup, and set `TECHHUB_PREVIEW_INVENTORY_CONFIRMED` to the preview identity's
principal ID as a GitHub repository variable (or local environment variable). The account needs
subscription-wide Azure Resource Graph and role-assignment read access, plus Microsoft Graph
`Application.Read.All` or `Application.ReadWrite.All`. After verifying that the account running
cleanup has this tenant-wide permission, also set `TECHHUB_GRAPH_APPLICATION_INVENTORY_CONFIRMED`
to the preview principal ID as a GitHub repository variable (or local environment variable).
`Application.ReadWrite.OwnedBy` and an empty owned-only application list do not establish complete
inventory permission. Graph access tokens are treated as opaque, so permission is explicitly
attested rather than inferred from token contents. Attestation does not bypass Graph errors
or the paginated application and federation inventory. Prefer one-time cleanup by an authorized
operator over granting CI permanent broad Graph permissions. This attestation is unnecessary
once the preview identity is absent. Cleanup inventories Azure resource
references by complete ARM resource ID and principal ID (not identity-name prefixes), plus role assignments across accessible
subscriptions, including grants inherited from management groups. It also checks the identity's
own federated credentials and app-registration federated credentials. It aborts on a reference, extra role,
incomplete inventory, non-enabled visible subscription, missing permission or missing attestation;
the attestation is necessary because Azure cannot reveal subscriptions invisible to the account
or references outside Resource Graph. If the identity was already
deleted outside this workflow, an operator must identify its orphaned vault assignment separately.
Phase 1 deletes `nsg-snet-private-endpoints` only when it has no subnet or NIC associations.
Cleanup errors fail the deployment and can be retried. Deploy mode in both phases requires Azure CLI
and Azure PowerShell to target the same tenant and subscription, and cleanup is scoped to that target. PostgreSQL still uses the API identity as its Entra administrator and still permits
password authentication for restore and emergency administration; its staged hardening is
reserved for a separate PR.

## Implementation Reference

- VNet, subnets, and private endpoint DNS zones: [infra/modules/network.bicep](../infra/modules/network.bicep)
- Key Vault: [infra/modules/keyVault.bicep](../infra/modules/keyVault.bicep)
- Application Insights and Log Analytics workspace: [infra/modules/monitoring.bicep](../infra/modules/monitoring.bicep)
- PostgreSQL: [infra/modules/postgres.bicep](../infra/modules/postgres.bicep)
- Action Group: [infra/modules/actionGroup.bicep](../infra/modules/actionGroup.bicep)
- AI Foundry: [infra/modules/openai.bicep](../infra/modules/openai.bicep)
- Azure Communication Services: [infra/modules/communication.bicep](../infra/modules/communication.bicep)
- Infrastructure orchestration (Phase 1): [infra/infrastructure.bicep](../infra/infrastructure.bicep)
- Application orchestration (Phase 2): [infra/applications.bicep](../infra/applications.bicep)
