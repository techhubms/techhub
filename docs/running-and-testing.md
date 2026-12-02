# Running and Testing

The `Run` command is your primary tool for running the application and executing tests. It automatically handles the complex setup of starting dependent services (databases, API) required.

## CRITICAL INFORMATION

- **Always use `isBackground: false`** to wait synchronously**
- **Always monitor `Run` with `get_terminal_output`** repeatedly until "This terminal is now free to use"
- **Always wait for "This terminal is now free to use"** before executing ANY other commands in that terminal
- **Never run `Start-Sleep` or other wait commands in terminal executing `Run`** for waiting. Always use `get_terminal_output` as described above

- **Automatic Availability**: The `Run` command is automatically loaded in every new PowerShell session and can be executed from any directory within the workspace.
- **Background Services**: The `Run` command manages background processes for you. You don't need to manually start the API before running E2E tests—the script handles it.
- **Terminal Reuse**: You can run `Run` commands repeatedly in the same terminal. It detects if servers are already running and only restarts them if binaries have changed.

## Basic Usage

```powershell
# 1. Build project
# 2. Run ALL tests (Unit, Integration, E2E)
# 3. Start application servers (and keep them running)
Run
```

## Advanced Usage

There are many parameters you can give to tweak the behavior. You can combine all of them.

| Command | Description |
|---------|-------------|
| `Run` | Builds the solution, runs **ALL** tests, and starts servers in the background. |
| `Run -Help` | Shows the built-in usage help. |
| `Run -Clean` | Cleans all build artifacts (`bin`/`obj`) before running the standard workflow. |
| `Run -TestProject Api -TestName Auth` | Run only "Auth" tests within the "Api" project (combines filters). |
| `Run -TestProject Web.Tests` | Run only the **Web** component tests. |
| `Run -TestProject Api` | Run tests with "Api" in the project name. |
| `Run -TestProject javascript` | Run only the **JavaScript** (Vitest) tests. Aliases: `js`, `vitest`. |
| `Run -TestProject powershell` | Run only the **PowerShell** (Pester) tests. Aliases: `pester`, `scripts`. |
| `Run -TestName Filter` | Run only individual test methods containing "Filter". |
| `Run -TestProject E2E -TestName BackNav -RepeatTests 5` | Build once, start servers once, then run the matching E2E test 5 times in a row (useful for flaky test investigation). |
| `Run -TestProject E2E -NetworkProfile slow3g` | Run all E2E tests with Slow 3G throttling (sets `E2E_NETWORK_THROTTLE`, clears it when done). Profiles: `fast3g`, `slow3g`, `regular4g`, `ci` (CPU throttle only), `wan` (150 ms latency, closest to PR preview conditions). |
| `Run -TestProject E2E -TestName BackNav -NetworkProfile slow3g -RepeatTests 5` | Combine network profile + repeat for targeted flaky-test investigation. |
| `Run -Docker` | Run ALL services (API + Web + PostgreSQL + Aspire Dashboard) via docker compose containers (production-like). |
| `Run -BuildOnly` | Build only, then exit (no tests, no servers). |
| `Run -Environment Production` | Run in Production mode (tests 'dotnet publish' artifacts). Also accepts `Staging` and `Development` (default). The published API gets the local docker-compose PostgreSQL connection string via `Database__ConnectionString` (unless already set), because `appsettings.Production.json` leaves it empty; in that case the PostgreSQL container is started first with `Start-PostgresContainer`. |
| `Stop-Servers` (without Run in front!) | Stops the servers directly. |
| `Stop-OrphanedTestProcesses` | Stops leftover test host processes from earlier runs. `Run` calls it automatically. |
| `Start-McpInspector` | Starts the MCP Inspector (`npx @modelcontextprotocol/inspector@2.10.1`, pinned version) for testing the local MCP server at `https://localhost:5003/mcp`. Accepts the local dev certificate and doesn't open a browser automatically. |
| `Start-PostgresContainer` | Starts the local docker-compose PostgreSQL container and waits until it is healthy. Used by `Run` in every mode (in Production/Staging only when `Database__ConnectionString` is not set); call it directly when you only need the database. When the dev container stops, its Docker-in-Docker daemon is killed. After that, Docker can fail to start the old container (`RWLayer of container ... is unexpectedly nil`). Only for that error, the function removes the container and creates a new one. The data is kept because it lives in `.databases/postgres`. Other startup errors are reported without removing the container. |

### Testing a Remote Deployment

When `E2E_BASE_URL` is set to a non-localhost URL, `Run` skips starting the local servers and runs the E2E tests against that URL. The production pipeline uses this, and E2E tests tagged `Category=Performance` or `Category=DevEnvironment` are excluded there (see [ci-cd-pipeline.md](ci-cd-pipeline.md)).

The timeline headline and product-badge comparison tests are tagged `Category=DevEnvironment` because they read expected values from the real API, which is private in deployed environments. Locally they use `E2E_API_URL` (default `https://localhost:5001`) and require a restored database with titled GitHub Copilot events for both GitHub Copilot itself and other products.

## Validating All Tests

**CRITICAL**: To validate that all functionality works correctly after making changes:

```powershell
# Run ALL tests (Unit + Integration + E2E)
Run
```

- **E2E tests matter**: E2E tests validate the full stack (API + Web + Database) working together. Never skip them when validating a change.
- **Targeted testing during development**: Use `-TestProject` or `-TestName` for fast iteration during development, but always run `Run` (all tests) before considering work complete.

**Test execution order**:

1. PowerShell/Pester tests (if any)
2. JavaScript/Vitest tests (fast, no build needed)
3. Unit and integration tests (fast, no servers needed)
4. E2E tests (starts servers automatically)

**Performance note**: The `Run` command is optimized to only start/restart servers when actually needed (E2E tests or `-WithoutTests` mode). Running unit/integration tests alone will NOT touch running servers.

## URLs and Access Points

- **Web UI**: <https://localhost:5003> (Accept the self-signed certificate warning)
- **API**: <https://localhost:5001> (Swagger UI: <https://localhost:5001/swagger>)
- **Aspire Dashboard**: <http://localhost:18888> (View logs, traces, and metrics)

> **Note**: You might see browser warnings about "Your connection is not private" because localhost uses a self-signed certificate. Click **Advanced** -> **Proceed to localhost (unsafe)** to continue.

## Development Environment

Tech Hub is designed to be developed in a **containerized environment**. This ensures all dependencies (databases, SDKs, tools) are pre-configured and consistent for every developer.

### Option 1: GitHub Codespaces (Browser)

1. Open the repository in GitHub.
2. Click **Code** -> **Codespaces** -> **Create codespace on main**.
3. Wait for the environment to build.
4. You are ready to go!

### Option 2: DevContainer (VS Code)

1. Install **Docker Desktop** and **VS Code**.
2. Clone the repository.
3. Open the folder in VS Code.
4. When prompted, click **"Reopen in Container"** (or press `F1` and search for **"Dev Containers: Reopen in Container"**).
5. Wait for the container to build and initialize.

#### Debugging in VS Code with F5

This is the easiest way to run and debug the application.

1. Open the **Run and Debug** view (`Ctrl+Shift+D`).
2. Select **"Tech Hub (Development)"** from the dropdown configuration list. Use **"Tech Hub (Attach to running)"** to attach the debugger to an already running process you pick from a list, or **"Tech Hub (Production)"** to launch in Production mode (Release build).
3. Press **F5** or click the play button.

## Troubleshooting

### Development startup stalls

Development mode runs AppHost directly under `dotnet watch`, with hot reload enabled. The runner disables Aspire's CLI run hook only inside the watcher job. Launching the CLI under the watcher can stall at "Connecting to AppHost..." before API or Web starts.

The runner records the launch time (Europe/Brussels), project, profile, process ID, console output and watcher exit code in `.tmp/logs/console.log`. If a startup job exits, it reports failure without waiting for all health checks. On startup failure it prints captured console output and job errors before cleanup, and saves them in `.tmp/logs/startup-diagnostics.log`. Retrying keeps the previous attempt's logs in `.tmp/logs/previous-startup/` instead of deleting them. Integration test logs are left in place.

For launches that use the Aspire CLI outside this workflow, its detailed logs are under `~/.aspire/logs/`. A stalled backchannel can be visible there even when the console only shows "Connecting to AppHost...".

After changing `TechHubRunner.psm1`, open a new PowerShell terminal so `Run` uses the updated module.

### File Watching in Dev Containers

`DOTNET_USE_POLLING_FILE_WATCHER=false` switches `dotnet watch` to native file-change notifications. It does not disable watching, and avoids polling the entire directory tree. Use this setting when the .NET polling watcher crashes with a duplicate-file exception.

On Windows-mounted workspaces, native notifications may miss edits made outside the container. If an edit does not trigger a rebuild or reload, restart the application. This setting has no effect on deployed applications.

### Development Certificate Trust

The devcontainer includes both the system certificates and the user's development-certificate trust directory in `SSL_CERT_DIR`. OpenSSL needs both paths to recognize the certificate trusted by Aspire. Rebuild the devcontainer after changing its environment configuration.

For an existing PowerShell terminal, set `$env:SSL_CERT_DIR = "/usr/lib/ssl/certs:$HOME/.aspnet/dev-certs/trust"` before running the application. This addresses the `PartiallyFailedToTrustTheCertificate` warning without disabling certificate validation. It does not change certificate trust in the Windows host's browser.

### Aspire Dependencies

The AppHost uses `Microsoft.NET.Sdk` and the centrally managed `Aspire.Hosting.AppHost` and `Aspire.Hosting.Dotnet` packages. Aspire 17 made the separate `Aspire.AppHost.Sdk` obsolete, so it is no longer pinned in the project file. Service project references remain build-only dependencies.

### Database Schema Changes

If you encounter database-related errors after pulling code changes (especially errors about missing or renamed columns), you may need to rebuild the databases from scratch.

**Symptoms**:

- Error: `column "column_name" of relation "table_name" does not exist`
- Database migration warnings or failures
- Content sync failures on startup

**Solution**:

Delete the local database directories to force a clean rebuild:

```powershell
# Remove Docker volumes and containers
docker compose down -v

# Then, remove PostgreSQL data directory (bind-mounted at .databases/postgres)
Remove-Item -Recurse -Force .databases/
```

After removing the databases:

1. Run `Run` to recreate the database with the latest schema (PostgreSQL starts automatically via docker-compose)
2. Or run `Run -Docker` to run the full stack in Docker containers

The database will be recreated with the latest schema (PostgreSQL starts automatically via docker-compose). Content is populated by the `ContentProcessingBackgroundService` in production, or by restoring a database snapshot locally.

> **Note**: Database schema changes are rare but do happen. Always check the migration scripts in `src/TechHub.Infrastructure/Data/Migrations/` to understand what changed.
