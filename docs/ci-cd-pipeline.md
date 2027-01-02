# CI/CD Pipeline

## Overview

Tech Hub uses GitHub Actions for continuous integration (CI) and continuous deployment (CD) to a single Azure App Service Plan (Basic B2) hosting both the API and Web sites as separate Web Apps for Containers.

All deployment logic lives in reusable PowerShell scripts (`scripts/Deploy-Infrastructure.ps1`, `scripts/Deploy-Applications.ps1` and `scripts/Deploy-Application.ps1`) that can be run both locally and from GitHub Actions workflows.

Production deployments authenticate with OIDC and use Azure Resource Manager to provision
sites or update container images. They do not use SCM/Kudu uploads or publishing credentials.
SCM access is denied and basic publishing authentication is disabled on both apps. See
[App Service publishing and diagnostics](network-architecture.md#app-service-publishing-and-diagnostics)
for the operational trade-offs.

## Workflows

The pipeline is split into two separate workflows to keep the GitHub Actions overview clean:
PR failures show up under "CI Pipeline" and production deployments under "CD Pipeline".

### CI Pipeline (Pull Requests)

**File**: [.github/workflows/ci.yml](../.github/workflows/ci.yml)

**Triggers**:

- Pull requests to `main` branch (opened, synchronize, reopened) — runs quality-gate checks

Runs validation checks on every PR push. CI does not deploy branch code; deployments happen only
from `main` through the CD workflow.

### CD Pipeline (Production)

**File**: [.github/workflows/cd.yml](../.github/workflows/cd.yml)

**Triggers**:

- Push to `main` branch, except changes limited to `docs/**`, `README.md`, and `**/AGENTS.md` (CI + production deployment)
- Manual dispatch (CI + production deployment). On any branch other than `main` only the CI jobs run: images are not built or pushed, and nothing is deployed.

Runs all quality checks and, when they pass, builds images and deploys to production. There is no staging deployment job.

Documentation-only pull requests still run the PR quality gate. Markdown files outside these paths, including application prompts, continue to trigger CD.

**CI Jobs** (run in parallel): in `ci.yml` they run only on `pull_request` events (not on manual dispatch). In `cd.yml` they run on matching pushes to `main` and on manual dispatch.

1. **Build** - Builds the entire .NET solution
2. **Unit Tests** - Runs all unit tests
3. **Integration Tests** - Runs API and Infrastructure integration tests
4. **PowerShell Tests** - Runs Pester tests for automation scripts
5. **JavaScript Tests** - Runs Vitest tests for client-side JavaScript
6. **Lint** - Checks code formatting and markdown linting
7. **Security** - Scans for vulnerabilities in dependencies (Trivy + dependency scan)
8. **CodeQL** - Static analysis for security vulnerabilities (code scanning)
9. **Code Coverage** - Generates coverage reports (informational, not part of the quality gate)
10. **Quality Gate** - Validates that the build, test, lint, security, and CodeQL jobs passed and provides a clear summary

**Quality Gates**:

- All tests must pass (unit, integration, PowerShell, JavaScript)
- No linting errors
- Build succeeds with zero warnings (`TreatWarningsAsErrors` enabled)
- Security scan passes (Trivy fails the build on CRITICAL or HIGH vulnerabilities)
- CodeQL analysis completes successfully (code scanning runs on matching pushes and PRs)

**Supply Chain Security**:

- All GitHub Actions are SHA-pinned to specific commit hashes (not mutable tags) to prevent supply chain attacks
- Action versions are annotated with comments (e.g., `# v4.3.1`) for readability

Jobs run in parallel for faster feedback (~5-10 minutes total).

**Concurrency Strategy**:

- **No workflow-level concurrency group** — each matching push starts its own CI run immediately, so new commits are never blocked by older runs waiting to deploy
- **Deployment jobs use per-environment concurrency** (`deploy-production`) to prevent conflicting deploys to the same environment; a running deploy is never cancelled, so infrastructure/Bicep deployments always run to completion
- **Production E2E runs as the final steps of the `deploy-production` job**, so the same concurrency group covers deploy and E2E. A newer run's deploy starts only after the older run's deploy and E2E have finished; E2E never tests a site that a newer deploy is restarting, and nothing in the production pipeline is ever cancelled while running
- **GitHub keeps one pending job per concurrency group** — when several runs queue up, only the newest pending deploy survives and older pending ones are cancelled before they start (the newest commit contains them)
- CI jobs are stateless and safe to run in parallel across commits

### Documentation Updater

The [Documentation Updater](../.github/workflows/doc-updater.md) reviews the last 7 days of changes weekly or on manual dispatch. It proposes changes only to `docs/**`, the root `README.md` and `AGENTS.md` files. In `AGENTS.md` files it is told to correct outdated facts and leave the rules alone; nothing enforces that, so check it during review. A person reviews and merges the resulting `[docs]` pull request. The generated maintenance workflow closes unmerged proposals after 7 days.

Replaying an earlier run's output is disabled in [aw.json](../.github/workflows/aw.json): it would skip the file restrictions, the expiry and the PR checks. The `safe_outputs` choice is still listed, but does nothing. Run the updater again instead.

`COPILOT_GITHUB_TOKEN` uses its owner's active Copilot seat for inference. The seat's policies and permitted models must allow the workflow. `GH_AW_CI_TRIGGER_TOKEN` is a separate repository-scoped token with Contents read and write permission; it pushes an empty commit so the required PR checks start. GitHub Actions must be allowed to create pull requests. Inference uses Copilot credits, and Actions compute is billed separately.

After changing the source workflow, regenerate the lock and maintenance workflows with gh-aw v1.4.8. The compiler pins the actions to the tag's commit SHA. Pass the release tag, not a SHA: the maintenance workflow also uses this value as the CLI version to install.

```powershell
gh aw compile --action-mode action --action-tag v1.4.8
```

### Wildcard Certificate Renewal

**File**: [.github/workflows/renew-wildcard-certificates.yml](../.github/workflows/renew-wildcard-certificates.yml)

**Triggers**:

- Scheduled at 06:00 UTC on the 1st of every month
- Manual dispatch with optional `dry_run` flag

Runs `Renew-WildcardCertificates.ps1` to renew the Let's Encrypt wildcard certificates for `*.hub.ms` and `*.xebia.ms` and rebind them to the web app. It deliberately has no GitHub environment: an environment job would record a production deployment, which the CD pipeline uses to decide whether infrastructure changed. It shares the `deploy-production` concurrency group with the CD deploy job, because both rewrite the web app's TLS bindings and App Service rejects overlapping writes. See [wildcard-certificates.md](wildcard-certificates.md).

### Main Branch Deployment Jobs

Run only on `main` after the quality gate passes, and never on PRs.

1. **Build & Push** - Calls `Build-Images.ps1` to build Docker images and push to `ghcr.io`
   - Tags images with a timestamp (`yyyyMMddHHmmss` format)
   - Images are built fresh on `main` and tagged with the deployment timestamp
   - Prunes old production versions in `ghcr.io` (the newest 5 and anything from the last 24 hours are kept; see [Container Image Retention](#container-image-retention))

2. **Deploy & E2E Tests (Production)** - Infrastructure + application deployment, followed by E2E tests in the same job
   - Uses the `production` GitHub environment, which only accepts `main` and has no required reviewers (see [GitHub Environments](#github-environments))
   - First verifies that both images for the tag exist in `ghcr.io` (`docker manifest inspect`), so a missing image fails in seconds with the image name instead of as ten minutes of 503s
   - Automatically detects whether `infra/` or `scripts/` files have changed since the last successful deploy:
     - **Full deploy** (infrastructure changed): runs `Deploy-Infrastructure.ps1` (Phase 1: Bicep infra), then `Deploy-Applications.ps1` (Phase 2: API + Web App Service Bicep)
     - **Fast update** (no infrastructure changes): runs `Deploy-Application.ps1` - updates the App Service sites' container image tags only (`az webapp config set`), no Bicep evaluation
     - **Known issue** ([#689](https://github.com/techhubms/techhub/issues/689)): the detection never finds the previous deployment (it filters on fields that GitHub leaves empty), so every run currently takes the full path. The post-deploy gate and automatic rollback below therefore don't run from CD
   - `Deploy-Application.ps1` also sets the `DEPLOY_IMAGE_TAG` app setting and runs the [post-deploy gate](#post-deploy-gate)
   - Creates an Application Insights release annotation (see [Release Annotations](#release-annotations))
   - Polls representative pages and the SignalR `/_blazor/negotiate` request until they answer 200 (negotiate within 5 seconds), for at most 10 minutes, then runs E2E tests against production (excluding `Category=Performance` and `Category=DevEnvironment`). The E2E run and the poll send the [E2E rate-limit bypass token](#e2e-rate-limit-bypass)

#### Post-Deploy Gate

`scripts/Wait-ForLiveVersion.ps1` is the readiness gate after a deploy. It polls the Web `/version` endpoint (up to 300 seconds) until the expected image tag is reported, then runs health and homepage smoke tests. Web startup carries on when the API is unreachable, so a matching `/version` only shows that the new image is running. `Deploy-Application.ps1` calls it and rolls back to the previous images when the gate fails.

#### Release Annotations

After each production deploy, `scripts/Add-AppInsightsAnnotation.ps1` creates an Application Insights release annotation (release name = image tag, plus commit, actor, and run URL), so deployments show up as markers on the telemetry charts. The annotation ID contains the run attempt, because Application Insights rejects an ID that already exists and a rerun is a deployment of its own.

#### Container Image Retention

- **Images**: after each build, `cd.yml` runs [Remove-OldContainerImages.ps1](../scripts/Remove-OldContainerImages.ps1), which deletes old versions from `ghcr.io` but keeps the newest 5 images per package, anything created in the last 24 hours and the untagged manifests those images consist of. Retention is by age as well as by count because a deploy can start long after its image was built: deploys are serialized and each is followed by roughly 30 minutes of E2E, so several newer builds (each with its own cleanup) run in between. Keeping only the last 2 once deleted the image an older run was about to deploy, and both App Service sites then failed to start with `ImagePullUnauthorizedFailure`. A failed cleanup is shown on the step but does not stop the deployment. Preview it locally with `-WhatIf`, after `docker login ghcr.io` and `gh auth refresh -s read:packages,delete:packages`

#### E2E Rate-Limit Bypass

All E2E browsers run from one IP, which the Web app's per-IP rate limiter (see [url-routing.md](url-routing.md#rate-limiting)) would otherwise throttle: every page load needs a document request plus the SignalR negotiate and WebSocket requests, and each queued request waits for the next one-minute window. Pages then take up to a minute to become interactive and E2E tests time out.

The suite therefore carries a shared secret that exempts it from the limiter:

1. The repository secret `E2E_BYPASS_TOKEN` is the source of truth.
2. `Deploy-Infrastructure.ps1` passes it to `Sync-KeyVaultSecrets.ps1`, which stores it in Key Vault as `techhub-prod-e2e-bypass-token`.
3. The production Web app reads it through the Key Vault reference app setting `RateLimiting__E2EBypassToken`.
4. The E2E jobs pass the same secret as `E2E_BYPASS_TOKEN`; the tests send it as the `e2e-token` cookie (scoped to the site) and the post-deploy poll sends it as the `X-E2E-Token` header.

The bypass is off when no token is configured, and a Key Vault reference that App Service could not resolve never counts as a token. A 429 during an E2E run fails the test with a message that names the missing token, instead of a generic timeout.

### Dependency Automation and Git Hooks

- **Dependabot** ([.github/dependabot.yml](../.github/dependabot.yml)): weekly, grouped update PRs for GitHub Actions, NuGet, npm, Docker (root, API, and Web Dockerfiles), and dev container features
- **Dependency review** ([.github/workflows/dependency-review.yml](../.github/workflows/dependency-review.yml)): runs on every pull request and flags newly introduced vulnerable dependencies. Mark it as a required check to block merging
- **CodeQL configuration** ([.github/codeql/codeql-config.yml](../.github/codeql/codeql-config.yml)): excludes test fixtures and sample collections from code scanning
- **Husky pre-commit hook** (`.husky/pre-commit`): verifies `dotnet format` on staged C# files and runs markdownlint on staged Markdown files, so formatting issues are caught before CI

### Performance Tests

Database performance tests (`Category=Performance`) are **always excluded from CI** and can
only be run locally. They are excluded by `--filter-not-trait "Category=Performance"` in all
CI E2E runs.

**Why local-only**: The performance tests connect directly to a PostgreSQL database containing
a full production dataset (~4000+ content items). The production database is reachable from
the App Service sites only via a private endpoint on the VNet, plus IP-based firewall rules for admin
IPs, and is not accessible from GitHub Actions runners. There is no publicly reachable database
with real data available in CI.

**To run locally**:

```powershell
# 1. Ensure local PostgreSQL has real data (restore from production)
./scripts/Restore-Database.ps1 -Target local

# 2. Run performance tests only
dotnet test tests/TechHub.E2E.Tests/TechHub.E2E.Tests.csproj `
  -- --filter-trait "Category=Performance"
```

**Environments**:

**Production**:

- Resource Group: `rg-techhub-prod`
- App Service Plan: `asp-techhub-prod` (Basic B2, shared by API + Web sites)
- API app: `app-techhub-api-prod`
- Web app: `app-techhub-web-prod`
- PostgreSQL: `psql-techhub-prod`
- Azure OpenAI: `oai-techhub-prod`
- Key Vault: `kv-techhub-prod`
- ACS (email): `acs-techhub-prod`
- **No manual approval**: every merge to `main` deploys (see [GitHub Environments](#github-environments))

**Container Images**: Pushed to `ghcr.io` (GitHub Container Registry). Images are built and deployed only from `main`.

**Rollback Strategy**:

- Manual rollback available via redeployment with a previous image tag
- No revision history like Container Apps — rollback always redeploys a specific tag via `Deploy-Application.ps1 -Tag <tag>`

## Docker Images

### API Image

**File**: [src/TechHub.Api/Dockerfile](../src/TechHub.Api/Dockerfile)

**Features**:

- Multi-stage build for optimization
- .NET 11 runtime
- Runs on port 8080
- Non-root user for security
- Includes curl for health checks

### Web Image

**File**: [src/TechHub.Web/Dockerfile](../src/TechHub.Web/Dockerfile)

**Features**:

- Multi-stage build for optimization
- .NET 11 runtime
- Runs on port 8080
- Non-root user for security
- Includes curl for health checks

## Workflow Permissions

In the multi-job pipelines (`ci.yml`, `cd.yml`), the `GITHUB_TOKEN` gets only `contents: read` at the top level, and jobs that need more declare them themselves. Certificate renewal declares its permissions at the top level because its single job needs them.

| Permission | Granted to | Why |
|---|---|---|
| `id-token: write` | Jobs that log in to Azure (`deploy-production`, certificate renewal) | Mint the OIDC token for Azure login |
| `packages: write` | `build-and-push` | Push images and apply retention |
| `security-events: write` | `security`, `codeql` | Upload Trivy and CodeQL results |

### Why permissions are scoped

Quality-check jobs, which run `npm ci`, NuGet restores and tests, cannot mint an Azure token or push an image that would then be deployed. Secrets and tokens are passed to shell steps through `env:` rather than written into the script text.

Some jobs with Azure access still run third-party packages, so a compromised dependency there could reach Azure:

- `deploy-production` restores and builds the solution for the production E2E run in the same job as the Azure login. The E2E run stays in that job on purpose, so the `deploy-production` concurrency group also covers it (see [Main Branch Deployment Jobs](#main-branch-deployment-jobs)).
- Certificate renewal installs certbot and its Azure DNS plugin from PyPI in the job that logs in to Azure. Not all of those packages are pinned to exact versions.

## Azure Authentication

The pipeline authenticates to Azure using [OIDC (Workload Identity Federation)](https://docs.github.com/en/actions/security-for-github-actions/security-hardening-your-deployments/configuring-openid-connect-in-azure). GitHub Actions obtains a short-lived token from Azure at job start - no long-lived credentials are stored in GitHub at all.

### Service Principal

- **Name**: `sp-techhubms`
- **Application (client) ID**: stored as the `AZURE_CLIENT_ID` repository variable

### Federated Credentials

Two federated credentials on `sp-techhubms` cover every job in the pipeline:

| Credential name | OIDC subject | Jobs covered |
|---|---|---|
| `techhub-environment-production` | `repo:...:environment:production` | `deploy-production` |
| `techhub-ref-main` | `repo:...:ref:refs/heads/main` | `renew` (monthly certificate renewal) |

Every subject is restricted to `main`. There is deliberately no `pull_request` credential, because it would let a workflow on a PR branch log in to Azure. `Setup-OidcAuthentication.ps1` deletes the retired `techhub-pull-request` and `techhub-environment-staging` credentials if they still exist.

### Setup

Run `scripts/Setup-OidcAuthentication.ps1` to configure the federated credentials and set the GitHub variables in one step. Requires Azure CLI and GitHub CLI authenticated with appropriate permissions.

## GitHub Configuration

### Repository Variables

Configure these in GitHub repository settings → Secrets and variables → Actions → Variables:

| Variable | Value |
|---|---|
| `AZURE_CLIENT_ID` | Application (client) ID of `sp-techhubms` |
| `AZURE_TENANT_ID` | Azure Active Directory tenant ID |
| `AZURE_SUBSCRIPTION_ID` | Azure subscription ID |
| `ADMIN_IP_ADDRESSES` | Comma-separated IPs allowed through the PostgreSQL, Key Vault and AI Foundry firewalls |
| `TECHHUB_WEB_FEDERATED_PRINCIPAL_ID` | Principal ID of the Web identity that was federated with Entra ID. Set by an operator; full deploys fail without it (see [admin-authentication.md](admin-authentication.md#signing-in-without-a-client-secret)) |

`Setup-OidcAuthentication.ps1` sets the Azure identity variables automatically from the current Azure CLI session.

### Repository Secrets

One repository-level secret is required for the container registry, and one for the E2E suite (both accessible to all environments and jobs):

| Secret | Notes |
|--------|-------|
| `GHCR_PAT` | GitHub PAT with `write:packages` scope. Synced to Key Vault as `techhub-github-registry-token` by `Sync-KeyVaultSecrets.ps1` so App Service sites can pull images from `ghcr.io`. Also used locally to push images with `Build-Images.ps1`. |
| `E2E_BYPASS_TOKEN` | Random string (for example `openssl rand -hex 32`) that exempts the E2E suite from the Web app's rate limiter. Synced to Key Vault as `techhub-prod-e2e-bypass-token`; see [E2E Rate-Limit Bypass](#e2e-rate-limit-bypass). Rotate by changing the secret and running a full deploy. |

### Environment Secrets

Configure these in GitHub repository settings → Environments → production → Environment secrets:

| Secret | Production | Notes |
|--------|------------|-------|
| `NEWSLETTER_UNSUBSCRIBE_SECRET` | Required | HMAC key used to sign newsletter unsubscribe and confirm links. Set once on initial deploy; `Sync-KeyVaultSecrets.ps1` preserves the existing Key Vault value on subsequent deploys if the env var is absent. |
| `WILDCARD_CERT_HUB_MS` | - | Not stored in GitHub. Only supplied as a local environment variable on the very first deploy; after that `Renew-WildcardCertificates.ps1` keeps the Key Vault secret current. See [wildcard-certificates.md](wildcard-certificates.md). |
| `WILDCARD_CERT_XEBIA_MS` | - | Same as `WILDCARD_CERT_HUB_MS`, for `*.xebia.ms`. |

> **Values not needed as GitHub secrets:** The Entra ID tenant and client IDs for the admin dashboard are set in `infra/parameters/prod-applications.bicepparam` (they are identifiers, not secrets). The Web app signs in to Entra ID with its managed identity, so there is no client secret either (see [admin-authentication.md](admin-authentication.md#signing-in-without-a-client-secret)). The AI service uses managed identity and RBAC, so no AI key exists. The ACS email endpoint (`NEWSLETTER_ACS_ENDPOINT`) is captured from infrastructure deployment outputs and written to Key Vault automatically. Only values that Azure cannot provide at deploy time live as GitHub secrets.

## GitHub Environments

Create this environment in GitHub:

- **Name**: `production`
- **Deployment branches**: `main` only
- **Protection rules**: None (matching merges to `main` deploy automatically)

The `main`-only branch rule protects the environment secrets and OIDC credentials: without it, a
workflow pushed to any branch could declare `environment: production` and receive the production
secrets and an Azure token.

## Deployment Process

### Local Deployment (PowerShell)

Both deployment scripts can be run locally, making it easy to test without triggering GitHub Actions workflows.

**Infrastructure deployment**:

```powershell
# Preview what would change
./scripts/Deploy-Infrastructure.ps1 -Mode whatif

# Deploy production infrastructure (reads ADMIN_IP_ADDRESSES from the GitHub variable).
# On first deploy, also set the secrets that don't yet exist in Key Vault:
#   $env:GHCR_PAT = '...'
#   $env:NEWSLETTER_UNSUBSCRIBE_SECRET = '...'
#   $env:E2E_BYPASS_TOKEN = '...'
#   $env:WILDCARD_CERT_HUB_MS = '...'
#   $env:WILDCARD_CERT_XEBIA_MS = '...'
# On re-deploys these are skipped automatically if already present in Key Vault.
./scripts/Deploy-Infrastructure.ps1 -Mode deploy
```

**Application deployment**:

```powershell
# Deploy the API + Web App Service sites with a specific image tag.
# Also needs $env:TECHHUB_WEB_FEDERATED_PRINCIPAL_ID (see Repository Variables).
./scripts/Deploy-Applications.ps1 -Mode deploy -ImageTag "20260501120000"

# Fast image-only update (no Bicep evaluation)
./scripts/Deploy-Application.ps1 -Tag "20260501120000"
```

### First-Time Deployment (Brand New Environment)

When deploying to a completely new Azure subscription for the first time:

1. **Deploy Phase 1 locally** using `./scripts/Deploy-Infrastructure.ps1 -Mode deploy`. Set the first-deploy secrets described under [Local Deployment](#local-deployment-powershell). This creates the Web managed identity.
2. **Configure Web identity federation** as an operator with Graph permissions: run `./scripts/Manage-EntraId.ps1 -Environment production`, verify the federation issuer, audience and subject, and set the GitHub repository variable `TECHHUB_WEB_FEDERATED_PRINCIPAL_ID` to the Web identity's principal ID. See [Signing in without a client secret](admin-authentication.md#signing-in-without-a-client-secret).
3. **Run the CD pipeline**
   - Go to GitHub Actions → "CD Pipeline"
   - Click "Run workflow" on `main`
   - All CI checks run, images are built, and production infrastructure (`rg-techhub-prod`) and applications are deployed without waiting for approval
   - All resources live in a single resource group: `rg-techhub-prod`

**Note**: The Bicep templates default `apiImageTag`/`webImageTag` to an empty string, which `Deploy-Applications.ps1` resolves to a placeholder tag (`00000000000000`) when no `-ImageTag` is supplied in `validate`/`whatif` mode — a real tag is required for `deploy`. This solves the chicken-and-egg problem of needing the App Service sites to exist before images are built, but needing images to exist before the sites can be created with a real tag.

### Automatic Production Deployment

1. Push to `main` branch (or merge PR)
2. CD workflow triggers automatically
3. All CI checks run (build, tests, lint, security)
4. Quality gate validates all checks passed
5. Docker images built (tagged with a timestamp)
6. Images pushed to `ghcr.io`
7. The production deployment job starts without manual approval:
   - Deploys production infrastructure (Phase 1 Bicep: VNet, KV, PostgreSQL, ACS, …) if `infra/` or `scripts/` changed
   - Deploys production applications (Phase 2 Bicep: API + Web App Service sites) if they changed
   - Otherwise only updates the image tags (see the known issue under [Main Branch Deployment Jobs](#main-branch-deployment-jobs))
   - E2E tests run against production (excluding `Category=Performance`, `Category=DevEnvironment`)
8. **Deployment complete** — Production is live with new version

## Monitoring

### During Deployment

- GitHub Actions provides real-time logs
- The [post-deploy gate](#post-deploy-gate) validates the live version and critical endpoints
- Application Insights release annotations mark each deployment

### Post-Deployment

- Monitor Application Insights for errors
- Query the App Service logs in Log Analytics (SCM access is denied, so the portal log stream is unavailable)
- Review metrics in Aspire Dashboard (local development)

## Rollback Procedures

### Automatic Rollback

Production deployment automatically rolls back when `Deploy-Application.ps1` (the fast image-update path) fails its [post-deploy gate](#post-deploy-gate):

- The Web `/version` endpoint does not report the new image tag within 300 seconds
- The health check or homepage smoke test fails after the version is confirmed

There is no ongoing monitoring window after the gate passes.

### Manual Rollback

Redeploy a previous image tag (it must still exist in `ghcr.io`, see [Container Image Retention](#container-image-retention)):

```powershell
./scripts/Deploy-Application.ps1 -Tag <previous-tag>
```

### Emergency Rollback (Azure Portal)

1. Go to Azure Portal → App Services
2. Select the affected site (`app-techhub-api-prod` or `app-techhub-web-prod`)
3. Navigate to "Deployment Center" or "Container settings"
4. Set the container image tag back to a previous known-good tag and restart the site

## Troubleshooting

### Build Failures

- Check .NET SDK version compatibility
- Verify all dependencies restore correctly
- Review build logs in GitHub Actions

### Test Failures

- Check test logs for specific failures
- Ensure database migrations are current
- Verify test data is correct

### Deployment Failures

- Verify Azure credentials are valid
- Check Container Registry authentication
- Ensure correct resource group and app names
- Query the App Service logs in Log Analytics

### Rollback Failures

- Use Azure Portal to manually set the container image tag on the affected App Service site and restart it
- Check if previous images still exist in `ghcr.io`
- Verify Azure permissions

## Best Practices

### Before Merging to Main

- ✅ All CI checks must pass
- ✅ Code reviewed and approved
- ✅ Tests added/updated for changes
- ✅ Documentation updated

### Before Production Deployment

- ✅ PR quality gate passed
- ✅ No known critical issues
- ✅ Deployment scheduled during low-traffic window
- ✅ Monitoring ready
- ✅ Rollback plan understood

### After Production Deployment

- 📊 Monitor Application Insights for 24 hours
- 🔍 Check error rates and performance
- 📈 Review analytics for traffic patterns
- 📝 Document any issues encountered

## Related Documentation

- [Network Architecture](network-architecture.md) - Infrastructure details
- [Testing Strategy](testing-strategy.md) - Testing approach
- [Repository Structure](repository-structure.md) - Project organization
