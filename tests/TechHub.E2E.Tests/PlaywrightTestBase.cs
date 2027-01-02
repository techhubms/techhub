using Microsoft.Playwright;
using TechHub.E2E.Tests.Helpers;

namespace TechHub.E2E.Tests;

/// <summary>
/// Base class for Playwright-based E2E Web tests.
/// Provides per-test browser context and page lifecycle management.
///
/// Each test class gets an isolated browser context (separate cookies, storage, etc.)
/// while sharing the same browser instance via the assembly-scoped <see cref="PlaywrightCollectionFixture"/>.
/// </summary>
public abstract class PlaywrightTestBase : IAsyncLifetime
{
    // Short timeout for best-effort NetworkIdle wait during teardown.
    // Intentionally small — this is cleanup, not a test assertion.
    private const int BlazorDisconnectTimeoutMs = 3_000;

    private readonly PlaywrightCollectionFixture _fixture;
    private IBrowserContext? _context;
    private IPage? _page;
    private ICDPSession? _cdpSession;

    /// <summary>
    /// Gets the Playwright page for the current test.
    /// </summary>
    protected IPage Page => _page ?? throw new InvalidOperationException("Page not initialized. Ensure InitializeAsync has completed.");

    /// <summary>
    /// Gets the browser context for the current test.
    /// Use this to create additional pages within the same isolated context.
    /// </summary>
    protected IBrowserContext Context => _context ?? throw new InvalidOperationException("Context not initialized. Ensure InitializeAsync has completed.");

    protected PlaywrightTestBase(PlaywrightCollectionFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);

        _fixture = fixture;
    }

    public virtual async ValueTask InitializeAsync()
    {
        _context = await _fixture.CreateContextAsync();
        _page = await _context.NewPageWithDefaultsAsync();
        _cdpSession = await NetworkThrottling.ApplyIfConfiguredAsync(_page);
    }

    public virtual async ValueTask DisposeAsync()
    {
        // Per Playwright docs: BrowserContext.CloseAsync() gracefully closes all pages
        // belonging to the context, ensuring page close events fire properly.
        // This must happen before Browser.CloseAsync() in the fixture.
        // DisposeAsync() releases underlying resources after graceful close.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? firstUnexpected = null;

        try
        {
            if (_cdpSession != null)
            {
                await _cdpSession.DetachAsync().WaitAsync(cts.Token);
            }
        }
        catch (Exception ex) when (ex is PlaywrightException or OperationCanceledException)
        {
            // Best-effort CDP session cleanup
        }
        catch (Exception ex) when (ex is not PlaywrightException and not OperationCanceledException)
        {
            firstUnexpected = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
        }

        try
        {
            if (_page != null)
            {
                // Gracefully disconnect the Blazor circuit before closing the page.
                //
                // Blazor Server registers a pagehide listener that sends a disconnect beacon
                // (POST /_blazor/disconnect/) when the browser navigates or closes. When
                // Playwright calls CloseAsync() directly, it kills the TCP connection before
                // the beacon fires, and the server records a 499 (client closed connection)
                // in Application Insights — inflating the failure count and triggering alerts.
                //
                // Calling window.Blazor.disconnect() is the proper Blazor teardown path:
                // it sends the disconnect POST synchronously via the circuit, after which
                // WaitForLoadStateAsync(NetworkIdle) ensures the POST fully completes before
                // we close. Only called when the circuit is actually active.
                var isBlazorActive = await _page.EvaluateAsync<bool>(
                    "() => window.__blazorServerReady === true");

                if (isBlazorActive)
                {
                    await _page.EvaluateAsync(
                        "() => { try { window.Blazor?.disconnect?.(); } catch (_) {} }");

                    await _page.WaitForLoadStateAsync(
                        LoadState.NetworkIdle, new() { Timeout = BlazorDisconnectTimeoutMs }).WaitAsync(cts.Token);
                }
            }
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException or OperationCanceledException)
        {
            // Best-effort: page may be on an error page, already closed, or Blazor not active
        }
        catch (Exception ex) when (ex is not PlaywrightException and not TimeoutException and not OperationCanceledException)
        {
#pragma warning disable CA1508 // False positive: an earlier catch block may already have assigned firstUnexpected
            firstUnexpected ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
#pragma warning restore CA1508
        }

        try
        {
            if (_page != null)
            {
                await _page.CloseAsync().WaitAsync(cts.Token);
            }
        }
        catch (Exception ex) when (ex is PlaywrightException or OperationCanceledException)
        {
            // Best-effort context cleanup
        }
        catch (Exception ex) when (ex is not PlaywrightException and not OperationCanceledException)
        {
#pragma warning disable CA1508 // False positive: an earlier catch block may already have assigned firstUnexpected
            firstUnexpected ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
#pragma warning restore CA1508
        }

        try
        {
            if (_context != null)
            {
                await _context.CloseAsync().WaitAsync(cts.Token);
                await _context.DisposeAsync().AsTask().WaitAsync(cts.Token);
            }
        }
        catch (Exception ex) when (ex is PlaywrightException or OperationCanceledException)
        {
            // Best-effort context cleanup
        }
        catch (Exception ex) when (ex is not PlaywrightException and not OperationCanceledException)
        {
#pragma warning disable CA1508 // False positive: an earlier catch block may already have assigned firstUnexpected
            firstUnexpected ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
#pragma warning restore CA1508
        }

        // Re-throw the first unexpected exception (if any) after all cleanup has completed.
        firstUnexpected?.Throw();

        // A 429 anywhere during the test means the bypass token is missing or wrong; fail with that cause even when the assertions passed.
        if (_context != null)
        {
            RateLimitGuard.ThrowIfRateLimited(_context);
        }
    }
}
