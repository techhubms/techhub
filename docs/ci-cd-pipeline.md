# CI/CD Pipeline

## Overview

Tech Hub uses GitHub Actions for continuous integration (CI) and continuous deployment (CD) to a single Azure App Service Plan (Basic B2) hosting both the API and Web sites as separate Web Apps for Containers.

All deployment logic lives in reusable PowerShell scripts (`scripts/Deploy-Infrastructure.ps1` and `scripts/Deploy-Application.ps1`) that can be run both locally and from GitHub Actions workflows.

Production and PR-preview deployments authenticate with OIDC and use Azure Resource Manager
to provision sites or update container images. They do not use SCM/Kudu uploads or publishing
credentials. SCM access is denied and basic publishing authentication is disabled on both
apps. PR-preview failure diagnostics use site state and recent management activity instead
of SCM container log streaming. See [App Service publishing and diagnostics](network-architecture.md#app-service-publishing-and-diagnostics)
for the operational trade-offs.

## Workflows

The pipeline is split into two separate workflows to keep the GitHub Actions overview clean:
PR failures show up under "CI Pipeline" and production deployments under "CD Pipeline".

### CI Pipeline (Pull Requests)

**File**: [.github/workflows/ci.yml](../.github/workflows/ci.yml)

**Triggers**:

- Pull requests to `main` branch (opened, synchronize, reopened) — runs quality-gate checks only
- Manual dispatch from `main` (`workflow_dispatch` with a required `pr_number` input) — builds, deploys, and E2E-tests a PR preview environment for that PR

Runs all quality checks on every PR push. PR preview build/deploy/E2E only run when explicitly triggered, and teardown runs automatically when a PR is closed (in a separate workflow, see [PR Environment Teardown](#pr-environment-teardown)) - see [PR Preview Environments](#pr-preview-environments) below.

### CD Pipeline (Production)

**File**: [.github/workflows/cd.yml](../.github/workflows/cd.yml)

**Triggers**:

- Push to `main` branch (CI + production deployment)
- Manual dispatch (CI + production deployment). On any branch other than `main` only the CI jobs run: images are not built or pushed, and nothing is deployed.

Runs all quality checks and, when they pass, builds images and deploys to production. There is no staging deployment job.

**CI Jobs** (run in parallel): in `ci.yml` they run only on `pull_request` events (not on manual dispatch). In `cd.yml` they run on every push to `main` and on manual dispatch.

1. **Build** - Builds the entire .NET solution
2. **Unit Tests** - Runs all unit tests
3. **Integration Tests** - Runs API integration tests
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
- CodeQL analysis completes successfully (code scanning runs on every push/PR)

**Supply Chain Security**:

- All GitHub Actions are SHA-pinned to specific commit hashes (not mutable tags) to prevent supply chain attacks
- Action versions are annotated with comments (e.g., `# v4.3.1`) for readability

Jobs run in parallel for faster feedback (~5-10 minutes total).

**Concurrency Strategy**:

- **No workflow-level concurrency group** — each push starts its own CI run immediately, so new commits are never blocked by older runs waiting for environment approval
- **Deployment jobs use per-environment concurrency** (`deploy-production`) to prevent conflicting deploys to the same environment; a running deploy is never cancelled, so infrastructure/Bicep deployments always run to completion
- **Production E2E runs as the final steps of the `deploy-production` job**, so the same concurrency group covers deploy and E2E. A newer run's deploy starts only after the older run's deploy and E2E have finished; E2E never tests a site that a newer deploy is restarting, and nothing in the production pipeline is ever cancelled while running
- **GitHub keeps one pending job per concurrency group** — when several runs queue up, only the newest pending deploy survives and older pending ones are cancelled before they start (the newest commit contains them)
- **PR preview jobs use per-PR concurrency** (`pr-preview-{N}`) — new manual dispatches for an open PR cancel any in-progress preview deploy for that PR; each PR gets its own isolated database so there is no cross-PR interference
- CI jobs are stateless and safe to run in parallel across commits

### PR Preview Environments

PR preview is handled by jobs inside [.github/workflows/ci.yml](../.github/workflows/ci.yml), but
unlike the quality-gate jobs, the preview build/deploy/E2E jobs **only run on manual
`workflow_dispatch`** — they do not run automatically on `pull_request` events. This is a
deliberate choice for the App Service model: all open PR previews share one PR-preview App
Service Plan (`asp-techhub-pr`) (Regional VNet Integration is strictly 1 subnet : 1 Plan, so
per-PR Plans aren't practical), so preview deploys must be triggered explicitly rather than
firing automatically for every push to every open PR.

The shared Plan is **ephemeral, not persistent** — `scripts/Deploy-PrPreview.ps1` creates it on
the first PR preview deploy and deletes it once the last PR preview site is torn down (on PR
close or via nightly teardown), so it never bills while no PR previews are active. Its dedicated
subnet (`snet-app-service-pr`) is still created once by `infrastructure.bicep` and persists
regardless — see [docs/network-architecture.md](network-architecture.md).

**To deploy/refresh a PR preview**: go to GitHub Actions → "CI Pipeline" → "Run workflow", keep
`main` selected, and provide the PR number as the `pr_number` input. The workflow checks out
`refs/pull/{pr_number}/head`, builds and pushes images, deploys the preview, and runs Playwright
E2E tests against it. Deploy and E2E use the exact commit that was built, and report their
results as the `Deploy PR Preview` and `E2E Tests (PR Preview)` check runs on that commit, so the
PR's required checks are satisfied even though the run itself belongs to `main`. A new push to the
PR needs a new preview run. Runs dispatched from any other branch fail, because the `staging`
environment only accepts `main` (see [GitHub Environments](#github-environments)). PRs from forks
are refused: the preview jobs run the PR's own scripts with Azure and GHCR credentials, so only
branches in this repository can be previewed.

When triggered, a **fully isolated preview environment** is deployed inside the **production
resource group** (`rg-techhub-prod`), using the shared PR-preview App Service Plan
(`asp-techhub-pr`). Each PR gets its own API + Web App Service sites
(`app-techhub-api-pr-{number}` and `app-techhub-web-pr-{number}`) and its own **PostgreSQL
Flexible Server** (`psql-techhub-pr-{number}`) created via Point-in-Time Restore (PITR) from the
production database.

**On manual dispatch for a PR** (`pr_number` input):

1. Docker images are built and pushed to **ghcr.io**, tagged `pr-{number}-{timestamp}`
2. A PR-specific PostgreSQL server is created via PITR from production (5–8 min), if it doesn't already exist
3. PR-specific App Service sites are created or updated on the shared PR-preview App Service Plan (`asp-techhub-pr` in `rg-techhub-prod`)
4. A comment is posted (or updated) on the PR with the preview URL
5. Playwright E2E tests run against the preview URL (`Category=Performance` excluded)

**On PR closed** (automatic, no quality gate or manual dispatch required): see [PR Environment Teardown](#pr-environment-teardown).

**Key properties of PR preview environments**:

- Each PR gets an **isolated PostgreSQL database** cloned from production via PITR
- No shared database state — multiple PRs cannot interfere with each other
- Reuse production infrastructure (`rg-techhub-prod`) but on a separate, dedicated App Service Plan (`asp-techhub-pr`) so PR traffic never affects prod memory/CPU
- The Plan itself is ephemeral — created on the first active PR preview, deleted when the last one is torn down (no idle billing between previews)
- Accessible via the default `*.azurewebsites.net` hostname (no custom domain)
- Multiple PRs can run in parallel on the shared Plan, each with a unique URL and isolated database
- Concurrency per PR: new manual dispatches cancel in-progress deploys for the same PR
- Images tagged with `pr-{number}-{timestamp}` for easy identification
- Preview deploy/refresh is **manual-only** (`workflow_dispatch`) — it does not run automatically on every push to an open PR

**Script**: `scripts/Deploy-PrPreview.ps1` — can also be run locally:

```powershell
# Deploy PR #42 preview environment (Azure login required)
./scripts/Deploy-PrPreview.ps1 -PrNumber 42 -Action deploy -Tag "pr-42-dev"

# Remove the PR #42 preview environment
./scripts/Deploy-PrPreview.ps1 -PrNumber 42 -Action teardown
```

### PR Environment Teardown

**File**: [.github/workflows/pr-env-teardown.yml](../.github/workflows/pr-env-teardown.yml)

**Trigger**: a pull request to `main` is closed (`pull_request_target`).

1. The PR-specific App Service sites are deleted
2. The PR-specific PostgreSQL server is deleted
3. Docker images tagged for the PR are cleaned up from **ghcr.io**
4. The PR comment is updated to confirm the environment has been removed

`pull_request_target` runs the workflow definition from `main`, so a PR cannot change what runs
with Azure credentials, and the workflow never checks out PR code (it only uses the PR number).
It logs in to Azure through the `staging` environment, which only accepts runs from `main`.

GitHub blocks `pull_request_target` in public repositories unless an Actions policy allows it, and a
blocked run ends in `startup_failure`. The repository policy "Allow pull_request_target only for PR
environment teardown" (Settings → Actions → Policies) allows the event for
`.github/workflows/pr-env-teardown.yml` only.

### Nightly PR Environment Teardown

**File**: [.github/workflows/pr-env-nightly-teardown.yml](../.github/workflows/pr-env-nightly-teardown.yml)

**Triggers**:

- Scheduled daily at 21:00 UTC (22:00 CET / 23:00 CEST depending on DST)
- Manual dispatch with optional `dry_run` flag

Scans `rg-techhub-prod` for all active PR environments (App Service sites named
`app-techhub-api-pr-{N}` and PostgreSQL servers named `psql-techhub-pr-{N}`) and tears
them all down. This eliminates the cost of idle PostgreSQL servers and catches **orphaned
environments** that were not cleaned up when a PR was closed (e.g. due to a workflow failure).

After teardown, the PR comment on each affected pull request is updated with a nightly
teardown notice.

**Resuming after nightly teardown:** manually re-trigger the [CI Pipeline](../.github/workflows/ci.yml)
workflow (`workflow_dispatch`, providing the PR number) to rebuild images and redeploy the preview
environment. Pushing a new commit does **not** redeploy the preview automatically — only the
quality-gate checks re-run on push (preview deploy is manual-only, see above).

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
   - Images are built fresh on `main` (PR preview images are separate `pr-{number}-{timestamp}` builds and are not promoted)
   - Prunes old production versions in `ghcr.io` (the newest 5 and anything from the last 24 hours are kept; see [Container Image Retention](#container-image-retention))

2. **Deploy & E2E Tests (Production)** - Infrastructure + application deployment, followed by E2E tests in the same job
   - Uses GitHub environment protection (at least 1 required reviewer)
   - First verifies that both images for the tag exist in `ghcr.io` (`docker manifest inspect`), so a missing image fails in seconds with the image name instead of as ten minutes of 503s
   - Automatically detects whether `infra/` or `scripts/` files have changed since the last successful deploy:
     - **Full deploy** (infrastructure changed): installs the `Az.PostgreSql` PowerShell module (with retries, since PowerShell Gallery downloads fail intermittently), runs `Deploy-Infrastructure.ps1` (Phase 1: Bicep infra), then `Deploy-Applications.ps1` (Phase 2: API + Web App Service Bicep)
     - **Fast update** (no infrastructure changes): runs `Deploy-Application.ps1` - updates the App Service sites' container image tags only (`az webapp config set`), no Bicep evaluation
   - `Deploy-Application.ps1` also sets the `DEPLOY_IMAGE_TAG` app setting and runs the [post-deploy gate](#post-deploy-gate)
   - Creates an Application Insights release annotation (see [Release Annotations](#release-annotations))
   - Polls representative pages and the SignalR `/_blazor/negotiate` request until they answer 200 (negotiate within 5 seconds), for at most 10 minutes, then runs E2E tests against production (excluding `Category=Performance` and `Category=DevEnvironment`). The E2E run and the poll send the [E2E rate-limit bypass token](#e2e-rate-limit-bypass)

#### Post-Deploy Gate

`scripts/Wait-ForLiveVersion.ps1` is the readiness gate after a deploy. It polls the Web `/version` endpoint (up to 300 seconds) until the expected image tag is reported, then runs health and homepage smoke tests. The Web site only serves once its startup has reached the API, so a matching `/version` confirms the Web -> API -> database chain. `Deploy-Application.ps1` (production) and `Deploy-PrPreview.ps1` (PR previews) both call it. `Deploy-Application.ps1` rolls back to the previous images when the gate fails.

#### Release Annotations

After each production deploy, `scripts/Add-AppInsightsAnnotation.ps1` creates an Application Insights release annotation (release name = image tag, plus commit, actor, and run URL), so deployments show up as markers on the telemetry charts. The annotation ID contains the run attempt, because Application Insights rejects an ID that already exists and a rerun is a deployment of its own.

#### Container Image Retention

- **Production images**: after each build, `cd.yml` deletes old production versions from `ghcr.io`, but keeps the newest 5 per package and anything created in the last 24 hours (PR images are excluded from this pruning). Retention is by age as well as by count because a deploy can start long after its image was built: deploys are serialized and each is followed by roughly 30 minutes of E2E, so several newer builds (each with its own cleanup) run in between. Keeping only the last 2 once deleted the image an older run was about to deploy, and both App Service sites then failed to start with `ImagePullUnauthorizedFailure`
- **PR images**: removed from `ghcr.io` when the PR is closed (see [PR Preview Environments](#pr-preview-environments))

#### E2E Rate-Limit Bypass

All E2E browsers run from one IP, which the Web app's per-IP rate limiter (see [url-routing.md](url-routing.md#rate-limiting)) would otherwise throttle: every page load needs a document request plus the SignalR negotiate and WebSocket requests, and each queued request waits for the next one-minute window. Pages then take up to a minute to become interactive and E2E tests time out.

The suite therefore carries a shared secret that exempts it from the limiter:

1. The repository secret `E2E_BYPASS_TOKEN` is the source of truth.
2. `Deploy-Infrastructure.ps1` passes it to `Sync-KeyVaultSecrets.ps1`, which stores it in Key Vault as `techhub-prod-e2e-bypass-token`.
3. The Web app (production and PR previews) reads it through the Key Vault reference app setting `RateLimiting__E2EBypassToken`.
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
- **Manual approval required** via GitHub Environments

**PR preview environments** (created on-demand in `rg-techhub-prod`):

- App Service Plan: `asp-techhub-pr` (Basic B1, shared by all PR previews — separate from production, **ephemeral**: created on first PR preview deploy, deleted once the last one is torn down)
- Each PR gets its own App Service sites: `app-techhub-api-pr-{N}`, `app-techhub-web-pr-{N}`
- Each PR gets its own PostgreSQL: `psql-techhub-pr-{N}` (created via PITR from production)
- Shared managed identity: `id-techhub-pr` (created once by `infrastructure.bicep`)

**Container Images**: Pushed to `ghcr.io` (GitHub Container Registry). PR previews and production use separate builds: PR images are tagged `pr-{number}-{timestamp}` by `ci.yml`, and `cd.yml` rebuilds on `main` with a new timestamp tag.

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

In the multi-job pipelines (`ci.yml`, `cd.yml`) and in `pr-env-teardown.yml`, the `GITHUB_TOKEN` gets only `contents: read` at the top level, and jobs that need more declare it themselves. The single-job workflows (nightly teardown, certificate renewal) declare their permissions at the top level, because their one job needs them anyway.

| Permission | Granted to | Why |
|---|---|---|
| `id-token: write` | Jobs that log in to Azure (`deploy-production`, `pr-preview-deploy`, `pr-preview-teardown`, the nightly teardown, certificate renewal) | Mint the OIDC token for Azure login |
| `packages: write` | Jobs that push or delete ghcr.io images (`build-and-push`, `pr-preview-build-and-push`, `pr-preview-teardown`) | Push images and apply retention |
| `pull-requests: write` | `pr-preview-deploy`, `pr-preview-teardown` | Post and update the preview comment |
| `security-events: write` | `security`, `codeql` | Upload Trivy and CodeQL results |
| `checks: write` | `pr-preview-build-and-push`, `pr-preview-deploy`, `pr-preview-e2e` | Report the preview results as check runs on the PR's head commit |

This keeps the quality-check jobs, which run `npm ci`, NuGet restores and tests, from minting an Azure token or pushing an image that would then be deployed. Secrets and tokens are passed to shell steps through `env:` rather than written into the script text.

Some jobs with Azure access still run third-party packages, so a compromised dependency there could reach Azure:

- `deploy-production` restores and builds the solution for the production E2E run in the same job as the Azure login. The E2E run stays in that job on purpose, so the `deploy-production` concurrency group also covers it (see [Main Branch Deployment Jobs](#main-branch-deployment-jobs)).
- Certificate renewal installs certbot and its Azure DNS plugin from PyPI in the job that logs in to Azure. Not all of those packages are pinned to exact versions.

## Azure Authentication

The pipeline authenticates to Azure using [OIDC (Workload Identity Federation)](https://docs.github.com/en/actions/security-for-github-actions/security-hardening-your-deployments/configuring-openid-connect-in-azure). GitHub Actions obtains a short-lived token from Azure at job start - no long-lived credentials are stored in GitHub at all.

### Service Principal

- **Name**: `sp-techhubms`
- **Application (client) ID**: stored as the `AZURE_CLIENT_ID` repository variable

### Federated Credentials

Three federated credentials on `sp-techhubms` cover every job in the pipeline:

| Credential name | OIDC subject | Jobs covered |
|---|---|---|
| `techhub-environment-staging` | `repo:...:environment:staging` | `pr-preview-deploy`, `pr-preview-teardown` |
| `techhub-environment-production` | `repo:...:environment:production` | `deploy-production` |
| `techhub-ref-main` | `repo:...:ref:refs/heads/main` | `teardown-all-pr-envs` (nightly scheduled job), `renew` (monthly certificate renewal) |

Every subject is reachable only from `main`: the `staging` and `production` environments only accept runs from `main`. There is deliberately no `pull_request` credential, because it would let a workflow on any PR branch log in to Azure. `Setup-OidcAuthentication.ps1` deletes the retired `techhub-pull-request` credential if it still exists.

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
| `ADMIN_IP_ADDRESSES` | Comma-separated IPs allowed through PostgreSQL and Key Vault firewalls |

`Setup-OidcAuthentication.ps1` sets the Azure identity variables automatically from the current Azure CLI session.

### Repository Secrets

One repository-level secret is required for the container registry, and one for the E2E suite (both accessible to all environments and jobs):

| Secret | Notes |
|--------|-------|
| `GHCR_PAT` | GitHub PAT with `write:packages` scope. Synced to Key Vault as `techhub-github-registry-token` by `Sync-KeyVaultSecrets.ps1` so App Service sites can pull images from `ghcr.io`. Also used locally to push images with `Build-Images.ps1`. |
| `E2E_BYPASS_TOKEN` | Random string (for example `openssl rand -hex 32`) that exempts the E2E suite from the Web app's rate limiter. Synced to Key Vault as `techhub-prod-e2e-bypass-token`; see [E2E Rate-Limit Bypass](#e2e-rate-limit-bypass). Rotate by changing the secret and running a full deploy. |

### Environment Secrets

Configure these per-environment in GitHub repository settings → Environments → (staging/production) → Environment secrets:

| Secret | Staging | Production | Notes |
|--------|---------|------------|-------|
| `POSTGRES_ADMIN_PASSWORD` | - | Required | Production DB admin password. `Deploy-Infrastructure.ps1` reads this from Key Vault automatically if not set; only needed explicitly in CI or on first deploy before Key Vault is populated. |
| `NEWSLETTER_UNSUBSCRIBE_SECRET` | - | Required | HMAC key used to sign newsletter unsubscribe and confirm links. Set once on initial deploy; `Sync-KeyVaultSecrets.ps1` preserves the existing Key Vault value on subsequent deploys if the env var is absent. |
| `WILDCARD_CERT_HUB_MS` | - | - | Not stored in GitHub. Only supplied as a local environment variable on the very first deploy; after that `Renew-WildcardCertificates.ps1` keeps the Key Vault secret current. See [wildcard-certificates.md](wildcard-certificates.md). |
| `WILDCARD_CERT_XEBIA_MS` | - | - | Same as `WILDCARD_CERT_HUB_MS`, for `*.xebia.ms`. |

> **Values not needed as GitHub secrets:** The Entra ID tenant and client IDs for the admin dashboard are set in `infra/parameters/prod-applications.bicepparam` (they are identifiers, not secrets). The Web app signs in to Entra ID with its managed identity, so there is no client secret either (see [admin-authentication.md](admin-authentication.md#signing-in-without-a-client-secret)). The AI service uses managed identity and RBAC, so no AI key exists. The ACS email endpoint (`NEWSLETTER_ACS_ENDPOINT`) is captured from infrastructure deployment outputs and written to Key Vault automatically. Only values that Azure cannot provide at deploy time live as GitHub secrets.

## GitHub Environments

Create these environments in GitHub:

### Staging Environment

- **Name**: `staging`
- **Deployment branches**: `main` only
- **Protection rules**: None (auto-deploy)
- **Purpose**: Provides the OIDC federated credential subject (`environment:staging`) for `pr-preview-deploy` and `pr-preview-teardown`. PR environments are deployed into `rg-techhub-prod` — there are no separate staging Azure resources.

### Production Environment

- **Name**: `production`
- **Deployment branches**: `main` only
- **Protection rules**: None (every merge to `main` deploys automatically)

The `main`-only branch rule is what protects the environment secrets and the environment OIDC
credentials: without it, a workflow pushed to any branch could declare `environment: production`
and receive the production secrets and an Azure token.

## Deployment Process

### Local Deployment (PowerShell)

Both deployment scripts can be run locally, making it easy to test without triggering GitHub Actions workflows.

**Infrastructure deployment**:

```powershell
# Preview what would change
./scripts/Deploy-Infrastructure.ps1 -Mode whatif

# Deploy production infrastructure (reads ADMIN_IP_ADDRESSES from GitHub variable,
# POSTGRES_ADMIN_PASSWORD from Key Vault automatically).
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
# Deploy the API + Web App Service sites with a specific image tag (fully standalone)
./scripts/Deploy-Applications.ps1 -Mode deploy -ImageTag "20260501120000"

# Fast image-only update (no Bicep evaluation)
./scripts/Deploy-Application.ps1 -Tag "20260501120000"
```

### First-Time Deployment (Brand New Environment)

When deploying to a completely new Azure subscription for the first time:

1. **Deploy Infrastructure** (initial setup)
   - Go to GitHub Actions → "CD Pipeline"
   - Click "Run workflow"
   - This builds images, deploys production infrastructure (`rg-techhub-prod`), and deploys the applications
   - All resources live in a single resource group: `rg-techhub-prod`

2. **Deploy Production** (when ready)
   - The production deployment job awaits approval
   - All CI checks run first, then images are built, then after approval, production infrastructure and application deploy

**Note**: The Bicep templates default `apiImageTag`/`webImageTag` to an empty string, which `Deploy-Applications.ps1` resolves to a placeholder tag (`00000000000000`) when no `-ImageTag` is supplied in `validate`/`whatif` mode — a real tag is required for `deploy`. This solves the chicken-and-egg problem of needing the App Service sites to exist before images are built, but needing images to exist before the sites can be created with a real tag.

### Automatic Production Deployment

1. Push to `main` branch (or merge PR)
2. CD workflow triggers automatically
3. All CI checks run (build, tests, lint, security)
4. Quality gate validates all checks passed
5. Docker images built (tagged with a timestamp)
6. Images pushed to `ghcr.io`
7. **Approval required** — Workflow pauses at the production deployment job
   - Designated approvers receive notification
   - Review commit details and changes
   - Approve or reject deployment
8. After approval, deployment proceeds:
   - Deploys production infrastructure (Phase 1 Bicep: VNet, KV, PostgreSQL, ACS, …) if changed
   - Deploys production applications (Phase 2 Bicep: API + Web App Service sites) if changed
   - Fast image-update path if only image tags changed
   - E2E tests run against production (excluding `Category=Performance`, `Category=DevEnvironment`)
9. **Deployment complete** — Production is live with new version

## Monitoring

### During Deployment

- GitHub Actions provides real-time logs
- The [post-deploy gate](#post-deploy-gate) validates the live version and critical endpoints
- Application Insights release annotations mark each deployment

### Post-Deployment

- Monitor Application Insights for errors
- Check App Service log stream / diagnostics in Azure Portal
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
- Review App Service log stream / diagnostics in Azure Portal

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

- ✅ PR E2E tests passed in preview environment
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
