# Admin Authentication

Admin features (dashboard, content processing controls) are protected by Microsoft Entra ID (Azure AD) authentication. The system uses a single app registration shared between the Web frontend and the API backend.

## Architecture

The authentication flow uses two token types:

1. **ID token** — Authenticates the user to the Web app via OpenID Connect (OIDC)
2. **Access token** — Acquired by the Web app and forwarded as a Bearer token to the API

The Web app signs users in via OIDC, then uses `ITokenAcquisition` to obtain an access token scoped to the API. The API validates the token's audience (client ID) and scope claim.

### Token Flow

1. User navigates to `/admin` → Web app redirects to Entra ID login
2. Entra ID authenticates user → Returns ID token + authorization code to Web app
3. Web app exchanges authorization code for an access token (with `Admin.Access` scope)
4. Web app calls API with `Authorization: Bearer <access-token>` header
5. API validates the token audience and `scp` claim

### Key Components

- **`AdminTokenDelegatingHandler`** — HTTP delegating handler that acquires access tokens via `ITokenAcquisition` and attaches them to admin API requests
- **`AdminTokenValidationMiddleware`** — Web middleware for `/admin` routes. Access tokens live in an in-memory MSAL token cache, so after a server restart a signed-in user still has a valid cookie but no cached token. The middleware detects the empty cache and issues an OIDC challenge before Blazor renders, instead of letting the circuit fail
- **`AdminOnly` policy** — Authorization policy on the API (`src/TechHub.Api/Authorization/AdminAuthorization.cs`) that requires `RequireAuthenticatedUser()` + `RequireScope()`
- **Enterprise App** — "Assignment required" is enabled so only explicitly assigned users can sign in

### Admin Detection on Public Pages

The authentication cookie has path `/`, so the browser sends it to public pages too, and the Web app can tell an admin from any other visitor there. The public pages use this only to decide what to show (see [feature-toggles.md](feature-toggles.md)) and never show a sign-in link or any other sign of it.

### Logout

`POST /admin/logout` requires a valid antiforgery token. Missing or invalid tokens return `400` without signing out. Valid requests clear the local authentication cookie and sign out through Entra ID when OIDC is registered. Without OIDC, logout clears only the local cookie and redirects to `/`.

## Configuration

Both the Web and API projects read from the `AzureAd` configuration section. When `AzureAd:ClientId` is empty, authentication is disabled. Outside Production (local development and tests) admin endpoints then allow all requests; in Production the `AdminOnly` policy denies every request and a startup error is logged, so a missing setting fails closed.

### Web app (`src/TechHub.Web/appsettings.json`)

| Key | Description |
|-----|-------------|
| `AzureAd:Instance` | Login endpoint (`https://login.microsoftonline.com/`) |
| `AzureAd:TenantId` | Directory (tenant) ID |
| `AzureAd:ClientId` | Application (client) ID |
| `AzureAd:ClientCredentials` | How the Web app proves to Entra ID that it is this application. Production uses the managed identity (see [Signing in without a client secret](#signing-in-without-a-client-secret)) |
| `AzureAd:ClientSecret` | Client secret, used only for local development, where no managed identity exists |
| `AzureAd:CallbackPath` | OIDC redirect path (`/signin-oidc`) |
| `AzureAd:SignedOutCallbackPath` | Post-logout redirect path (`/signout-callback-oidc`) |
| `AzureAd:Scopes` | API scope to request (e.g., `api://<client-id>/Admin.Access`) |

### API (`src/TechHub.Api/appsettings.json`)

| Key | Description |
|-----|-------------|
| `AzureAd:Instance` | Login endpoint (`https://login.microsoftonline.com/`) |
| `AzureAd:TenantId` | Directory (tenant) ID |
| `AzureAd:ClientId` | Application (client) ID (same as Web) |

The API validates the `Admin.Access` scope (hardcoded in `Program.cs`) because the scope name is part of the app registration contract, not an environment-specific value. The API does not need a client credential because it only validates incoming tokens — it does not acquire tokens itself.

## Local Development Setup

Use the management script to create all required Entra ID resources:

```powershell
./scripts/Manage-EntraId.ps1 -Environment localhost
```

This creates (on first run):

1. An app registration with localhost redirect URIs
2. An `Admin.Access` API scope
3. A service principal with "assignment required" enabled
4. An assignment of the current user to the enterprise app

The script outputs the registration details and points to `Setup-UserSecrets.ps1`, which creates a client secret (90-day expiry by default) and fills the local user secrets (AzureAd settings, the AI endpoint and the newsletter unsubscribe secret). It never sets the newsletter email endpoint or sender, so a local run cannot send email:

```powershell
./scripts/Setup-UserSecrets.ps1
```

After a dev container rebuild, the Azure app registration still exists, but local user secrets need restoring. Run `az login` if needed, then `./scripts/Setup-UserSecrets.ps1`. Do not rerun `Manage-EntraId.ps1` just because the container was rebuilt. After configuring secrets, restart the apps with `Stop-Servers`, then `Run -WithoutTests`.

To set the AzureAd values by hand instead, store them with .NET User Secrets:

```powershell
cd src/TechHub.Web
dotnet user-secrets set AzureAd:TenantId '<tenant-id>'
dotnet user-secrets set AzureAd:ClientId '<client-id>'
dotnet user-secrets set AzureAd:ClientSecret '<client-secret>'
dotnet user-secrets set AzureAd:Scopes 'api://<client-id>/Admin.Access'

cd ../TechHub.Api
dotnet user-secrets set AzureAd:TenantId '<tenant-id>'
dotnet user-secrets set AzureAd:ClientId '<client-id>'
```

On subsequent runs, the script detects the existing app registration and skips creation.

Parameters: `-DisplayName`, `-WebPort`, `-SkipUserAssignment`, `-RemoveExpired` (deletes expired client secrets), and `-DeploymentSpObjectId`.

`-DeploymentSpObjectId` takes the object ID of the GitHub Actions deployment service principal (`sp-techhubms`) and assigns it the roles the deployment needs: Key Vault Secrets Officer, Key Vault Contributor, and Resource Policy Contributor at subscription scope, plus User Access Administrator on `rg-techhub-prod` (so Bicep can create managed identity role assignments). It is safe to re-run.

Use `Assign-AdminUsers.ps1 -Environment <env>` to assign the admin users to the enterprise app.

## Signing in without a client secret

In production no client secret exists. The Web app proves its identity with the managed identity
`id-techhub-web-prod`, trusted through the federated credential `techhub-web-identity-v2`.
The previous `techhub-web-managed-identity` credential remains in place during the transition.

```powershell
# After the new Web identity exists, create or repair its trust.
./scripts/Manage-EntraId.ps1 -Environment production
```

**Release prerequisite:** an operator must deploy Phase 1 to create the Web identity, run the
command above with Graph permissions, verify its issuer, audience and subject, and set the GitHub
repository variable `TECHHUB_WEB_FEDERATED_PRINCIPAL_ID` to that identity's principal ID before
Phase 2. Local deployments set the environment variable of the same name. The Phase 2 script
compares it with the current identity and fails closed on a missing or mismatched value. This gate
does not verify Graph federation itself; Phase 1's separate preview-identity cleanup requires
Graph application read access. Repeat this process
if the identity is recreated. Remove the old trust only after verifying the new login and rollback
plan; the script never removes it.

### Guided identity cutover

[Initialize-IdentityCutover.ps1](../scripts/Initialize-IdentityCutover.ps1) prepares the identity
separation before the deployment PR is merged. Run it from that PR's checkout, with Azure CLI,
Azure PowerShell and GitHub CLI authenticated. Both Azure contexts must match the repository's
deployment tenant and subscription. The operator needs Phase 1 deployment/RBAC and Key Vault
permissions, production app-registration management permission, and repository-variable write access.

```powershell
# Safe default: check prerequisites and preview Phase 1.
./scripts/Initialize-IdentityCutover.ps1

# Only after independently verifying both inventory prerequisites:
./scripts/Initialize-IdentityCutover.ps1 -Mode deploy -ConfirmTenantInventory -ConfirmGraphApplicationRead
```

The confirmation switches attest the prerequisites in
[Network Architecture](network-architecture.md#deploy-order): complete tenant subscription coverage,
references outside Resource Graph, frozen preview identity attachments, and tenant-wide Graph
application-read capability for the cleanup account. Visible subscriptions and a successful
owned-only application listing cannot establish these facts. The script does not infer permissions
from tokens or grant them. It prompts before production changes.

The script reads existing admin-IP configuration from GitHub and the PostgreSQL admin password
from Key Vault unless already supplied locally. It never prints the password and restores
the process environment afterward. Deploy mode runs Phase 1 and its guarded cleanup, verifies that
the preview identity is gone, repairs Web federation, and checks the configured app's exact issuer,
subject and audience before publishing `TECHHUB_WEB_FEDERATED_PRINCIPAL_ID`. It does not deploy
application sites, remove the previous trust, merge the PR, or persist cleanup attestations in CI.
Phase 1 supplies the ACS opt-in through temporary Bicep parameter files, not dynamic PowerShell
arguments. Validation, preview and deployment use the same opt-in value. Original parameter files
remain unchanged and temporary files are removed even if an Azure command fails.
If a stage fails, stop before merging and resolve the reported error. Phase 1 changes may already
have applied; rerunning is supported.

After a successful bootstrap, wait for PR CI, merge, and verify production CD and E2E tests before
proceeding to network segmentation. The merge starts production CD automatically. CI does not need
broad Graph permissions for preview cleanup once the preview identity is absent.

When the login fails with an `AADSTS70021` or `AADSTS700213` error in the Web app's console logs, the trust does not match the managed identity. Run the script again.

## Secret Rotation

Managed identities only exist in Azure, so local development still uses a client secret, valid for 90 days. Replace it with a new one:

```powershell
./scripts/Setup-UserSecrets.ps1 -Force
```

## Infrastructure

The Bicep templates pass Azure AD configuration as App Service app settings:

| Env Variable | Source | Used By |
|---|---|---|
| `AzureAd__TenantId` | Plain app setting from `azureAdTenantId` in `infra/parameters/prod-applications.bicepparam` | Web + API |
| `AzureAd__ClientId` | Plain app setting from `azureAdClientId` in `infra/parameters/prod-applications.bicepparam` | Web + API |
| `AzureAd__ClientCredentials__0__SourceType` | `SignedAssertionFromManagedIdentity` | Web only |
| `AzureAd__ClientCredentials__0__ManagedIdentityClientId` | Client ID of `id-techhub-web-prod`, read by `applications.bicep` | Web only |
| `AzureAd__Scopes` | Plain app setting derived in `web.bicep` as `api://<client-id>/Admin.Access` | Web only |

The tenant and client IDs are identifiers, not secrets, so they are committed in the parameter file. `readEnvironmentVariable()` in the parameter files is only used for the image tags and infrastructure inputs such as the PostgreSQL password and admin IPs.

## Implementation Reference

- Auth setup — `src/TechHub.Web/Program.cs`, `src/TechHub.Api/Program.cs`
- Token handler — `src/TechHub.Web/Services/AdminTokenDelegatingHandler.cs`
- Entra ID management — `scripts/Manage-EntraId.ps1` (creates the app registrations and sets up the production trust)
- Bicep modules — `infra/modules/web.bicep`, `infra/modules/api.bicep`
- CI/CD secrets — `.github/workflows/ci.yml`, `.github/workflows/cd.yml`
