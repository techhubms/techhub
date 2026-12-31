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

Both the Web and API projects read from the `AzureAd` configuration section. When `AzureAd:ClientId` is empty, authentication is disabled. Outside Production (local dev without Entra, tests, PR previews) admin endpoints then allow all requests; in Production the `AdminOnly` policy denies every request and a startup error is logged, so a missing setting fails closed.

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
3. A client secret (90-day expiry by default)
4. A service principal with "assignment required" enabled
5. Assigns the current user to the enterprise app

The script outputs the registration details and points to `Setup-UserSecrets.ps1`, which fills the local user secrets (AzureAd settings, the AI endpoint and the newsletter unsubscribe secret). It never sets the newsletter email endpoint or sender, so a local run cannot send email:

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

On subsequent runs, the script detects the existing app registration, skips creation, and only rotates the secret. Old secrets remain valid for overlap — no downtime.

Parameters: `-DisplayName`, `-WebPort`, `-SecretExpiryDays`, `-SkipUserAssignment`, `-RemoveExpired`, `-GitHubSecretName` (staging only, defaults to `AZURE_AD_CLIENT_SECRET`), `-GitHubRepo` (staging only, defaults to the current repository), and `-DeploymentSpObjectId`.

`-DeploymentSpObjectId` takes the object ID of the GitHub Actions deployment service principal (`sp-techhubms`) and assigns it the roles the deployment needs: Key Vault Secrets Officer, Key Vault Contributor, and Resource Policy Contributor at subscription scope, plus User Access Administrator on `rg-techhub-prod` (so Bicep can create managed identity role assignments). It is safe to re-run.

Use `Assign-AdminUsers.ps1 -Environment <env>` to assign the admin users to the enterprise app.

## Signing in without a client secret

In production no client secret exists. When the Web app exchanges the authorization code for an access token, it proves its identity with a token of the managed identity `id-techhub-prod`, which the app registration trusts through the federated credential `techhub-web-managed-identity`. Nothing in this chain expires. An expired client secret used to break the login with a misleading `405`, because the error page cannot answer the POST from Entra ID.

```powershell
# Creates the trust, or repairs it after the managed identity was recreated. Changes nothing when it is already correct.
./scripts/Manage-EntraId.ps1 -Environment production
```

The trust must exist before the Web app is deployed with these settings. The deployment pipeline does not create it, because its service principal has no rights on app registrations.

When the login fails with an `AADSTS70021` or `AADSTS700213` error in the Web app's console logs, the trust does not match the managed identity. Run the script again.

## Secret Rotation

Managed identities only exist in Azure, so local development still uses a client secret. The script appends a new secret without invalidating existing ones:

```powershell
./scripts/Manage-EntraId.ps1 -Environment localhost
./scripts/Setup-UserSecrets.ps1 -Force
```

There is no separate staging Azure environment. For `-Environment staging` the script still creates a secret and writes it to the `staging` GitHub environment, but nothing uses it: PR previews have admin authentication disabled.

## Infrastructure

The Bicep templates pass Azure AD configuration as App Service app settings:

| Env Variable | Source | Used By |
|---|---|---|
| `AzureAd__TenantId` | Plain app setting from `azureAdTenantId` in `infra/parameters/prod-applications.bicepparam` | Web + API |
| `AzureAd__ClientId` | Plain app setting from `azureAdClientId` in `infra/parameters/prod-applications.bicepparam` | Web + API |
| `AzureAd__ClientCredentials__0__SourceType` | `SignedAssertionFromManagedIdentity` | Web only |
| `AzureAd__ClientCredentials__0__ManagedIdentityClientId` | Client ID of `id-techhub-prod`, read by `applications.bicep` | Web only |
| `AzureAd__Scopes` | Plain app setting derived in `web.bicep` as `api://<client-id>/Admin.Access` | Web only |

The tenant and client IDs are identifiers, not secrets, so they are committed in the parameter file. `readEnvironmentVariable()` in the parameter files is only used for the image tags and infrastructure inputs such as the PostgreSQL password and admin IPs. PR preview sites leave the AzureAd values empty, which disables admin authentication there.

## Implementation Reference

- Auth setup — `src/TechHub.Web/Program.cs`, `src/TechHub.Api/Program.cs`
- Token handler — `src/TechHub.Web/Services/AdminTokenDelegatingHandler.cs`
- Entra ID management — `scripts/Manage-EntraId.ps1` (creates the app registration, rotates the localhost secret, sets up the production trust)
- Bicep modules — `infra/modules/web.bicep`, `infra/modules/api.bicep`
- CI/CD secrets — `.github/workflows/ci.yml`, `.github/workflows/cd.yml`
