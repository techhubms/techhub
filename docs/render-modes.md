# Render Mode Strategy

This document defines TechHub's Blazor render mode architecture: global InteractiveServer with prerendering.

## Architecture

TechHub uses **global InteractiveServer** render mode with prerendering enabled. This means:

- All components run in InteractiveServer mode (set on the router in `App.razor`)
- Prerendering is enabled by default, so initial page loads render complete HTML on the server
- After prerendering, the SignalR circuit connects and the app becomes interactive
- Public pages need no per-component `@rendermode` directive. The admin pages (`Components/Pages/Admin/Admin*.razor`) declare `@rendermode InteractiveServer` explicitly

```razor
@* App.razor - global render mode on the router *@
<Routes @rendermode="InteractiveServer" />
```

```razor
@* App.razor - HeadOutlet also interactive *@
<HeadOutlet @rendermode="InteractiveServer" />
```

## Why Global InteractiveServer?

| Benefit | Description |
|---------|-------------|
| **Simplified architecture** | No per-component render mode decisions |
| **Consistent interactivity** | All components are interactive by default |
| **SEO preserved** | Prerendering ensures search engines see complete HTML |
| **No mixed-mode complexity** | Eliminates SSR boundary issues, parameter serialization problems |

## Circuit Retention

Every page view opens a circuit, and a circuit that drops without a clean close (a phone switching apps, a bot, an abandoned tab) stays in server memory until it expires. `Program.cs` keeps this bounded: disconnected circuits are retained for 1 minute (at most 50), and the in-memory store of persisted circuit state used by the **Resume** button keeps at most 100 circuits for 15 minutes. A client whose circuit is gone sees the reconnect modal (see [page-structure.md](page-structure.md#reconnect-modal)) and reloads or resumes, so the cost of a short window is one click, not lost content.

## Component Lifecycle: `OnInitializedAsync` vs `OnParametersSetAsync`

Blazor components have two key lifecycle methods for loading data:

| Method | When It Runs | Use For |
|--------|--------------|---------|
| `OnInitializedAsync` | **Once** per component instance | Initial data loading, one-time setup |
| `OnParametersSetAsync` | On **every** parameter set (initial + whenever the parent or router supplies parameters again) | Reacting to actual parameter changes |

### Rule of Thumb

> **Put data loading in `OnInitializedAsync`.** Only use `OnParametersSetAsync` when the component must react to parameter changes (e.g., route parameters changing while the component stays mounted).

### Why This Matters

`OnParametersSetAsync` can run again with unchanged values, for example when a parent re-renders. While `PersistentComponentState.TryTakeFromJson` guards the hydration render (since it's one-shot), any later parameter set would bypass that guard and trigger duplicate API calls. Using `OnInitializedAsync` avoids this entirely because it runs only once.

### The `previous*` Change-Tracking Pattern

When a component **must** react to parameter changes (e.g., route parameters that change while the component stays mounted), use `previous*` tracking fields:

1. **Declare tracking fields** for each parameter that triggers data reloading
2. **Initialize them in `OnInitializedAsync`** from the current parameter values
3. **Compare in `OnParametersSetAsync`** and only reload when values actually change
4. **Update tracking fields** after loading new data

```csharp
// Step 1: Declare tracking fields
private string? _previousSectionName;
private string? _previousSlug;

protected override async Task OnInitializedAsync()
{
    // Step 2: Initialize tracking fields from current parameters
    _previousSectionName = SectionName;
    _previousSlug = Slug;

    // Initial data load
    await LoadData();
}

protected override async Task OnParametersSetAsync()
{
    // Step 3: Only reload when parameters actually changed
    if (SectionName != _previousSectionName || Slug != _previousSlug)
    {
        // Step 4: Update tracking fields
        _previousSectionName = SectionName;
        _previousSlug = Slug;

        await LoadData();
    }
}
```

**Why initialize tracking fields?** Without initialization, tracking fields default to `null`. If a parameter arrives as `""` (empty string), the comparison `"" != null` evaluates to `true`, causing a false change detection and a spurious data reload.

Components that react to route parameter changes use this pattern — for example `ContentItem.razor` (section/collection/slug) and `ContentItemsGrid.razor` (collection, filters, dates, search). Components without route-driven parameter changes (e.g. `Home.razor`, `GitHubCopilotFeatures.razor`) only use `OnInitializedAsync` and skip `OnParametersSetAsync` entirely.

## PersistentComponentState (Critical Pattern)

When prerendering is enabled, components render **twice**: once during SSR and once when the SignalR circuit connects. Use `PersistentComponentState` to persist data from SSR and restore it during hydration, preventing duplicate API calls.

**Pattern**:

```csharp
@implements IDisposable
@inject PersistentComponentState ApplicationState

private MyData? data;
private PersistingComponentStateSubscription? _persistSubscription;

protected override async Task OnInitializedAsync()
{
    _persistSubscription = ApplicationState.RegisterOnPersisting(PersistState);

    if (ApplicationState.TryTakeFromJson<MyData>("state-key", out var restored) && restored != null)
    {
        data = restored;
        return;
    }

    // Only executes during SSR prerender - data persisted for hydration
    data = await ApiClient.LoadDataAsync();
}

private Task PersistState()
{
    if (data != null)
    {
        ApplicationState.PersistAsJson("state-key", data);
    }
    return Task.CompletedTask;
}

public void Dispose()
{
    _persistSubscription?.Dispose();
    GC.SuppressFinalize(this);
}
```

**State key conventions**:

- Use descriptive, unique keys: `"home-data"`, `"content-item-{Section}-{Collection}-{Slug}"`
- For pages with route parameters, include them in the key to avoid stale data
- Use a sealed `PersistedXxxData` class when persisting multiple fields

**Pages and components using PersistentComponentState**:

| Page / Component | State Key Pattern | Data Persisted |
|------|-------------------|----------------|
| `Home.razor` | `home-data` | Sections list |
| `ContentItem.razor` | `content-item-{Section}-{Collection}-{Slug}` | Content detail |
| `ContentItemsGrid.razor` | Built by `GetStateKey()` from section, collection and active filters (tags, search, dates, author, types, exact match) | Grid items |
| `SidebarTagCloud` | Built by `GetPersistedStateKey()` | Tag cloud data (only when loaded from the API) |
| `HeroBanner` | `hero-banner-state` | Banner data, collapse state, card hash |
| `Authors.razor` | `authors-page` | Current author page and pagination metadata |
| `DXSpace.razor` | `dxspace-data` | Section + page data |
| `GitHubCopilotFeatures.razor` | `copilot-features-data` | Page data + features with content |
| `GitHubCopilotGettingStarted.razor` | `copilot-getting-started-data` | Page data |
| `GitHubCopilotHandbook.razor` | `copilot-handbook-data` | Page data |
| `GitHubCopilotLevels.razor` | `copilot-levels-data` | Page data |
| `GitHubCopilotToolTips.razor` | `copilot-tool-tips-data` | Page data |
| `GitHubCopilotVSCodeUpdates.razor` | `vscode-updates-{VideoSlug}` (`index` when no video is selected) | Video items + detail |
| `GenAI.razor` | `genai-{PageType}` | Section + page data |
| `AISDLC.razor` | `ai-sdlc-data` | Section + page data |
| `NewsletterConfirm.razor` | `newsletter-confirm-result` | Confirmation result |
| `Admin*.razor` pages | One key per page (for example `admin-dashboard-jobs`) | The list or statistics each page shows |

## RendererInfo.IsInteractive Guard

During prerendering, JavaScript interop is not available. Use `RendererInfo.IsInteractive` to guard JS calls in `OnAfterRenderAsync`:

```csharp
protected override async Task OnAfterRenderAsync(bool firstRender)
{
    if (!RendererInfo.IsInteractive) return;

    if (firstRender)
    {
        // Safe to call JS interop here
        await JSRuntime.InvokeVoidAsync("initComponent");
    }
}
```

## HttpContext During Prerendering

`HttpContext` is only available during prerendering (SSR pass), not after hydration. For components that need HTTP context (setting status codes, reading headers):

```csharp
@inject IHttpContextAccessor HttpContextAccessor

// Available during prerender, null during interactive
var httpContext = HttpContextAccessor.HttpContext;
if (httpContext is { Response.StatusCode: 200 })
{
    httpContext.Response.StatusCode = 404;
}
```

## JavaScript Interop Disposal

Components using JavaScript interop must handle disposal safely to avoid errors when SignalR circuits disconnect:

```csharp
public async ValueTask DisposeAsync()
{
    if (jsModule != null)
    {
        try
        {
            await jsModule.InvokeVoidAsync("dispose");
            await jsModule.DisposeAsync();
        }
        catch
        {
            // Ignore disposal errors - circuit may be disconnected
        }
    }

    dotNetRef?.Dispose();
    GC.SuppressFinalize(this);
}
```

## SignalR Message Size

Blazor sends prerendered component state back to the server when it starts an interactive circuit. Large pages can exceed SignalR's default 32KB receive limit, which prevents the circuit from starting. The Web app allows up to 1MB for this message; keep persisted page state bounded and reduce it rather than continually raising the limit:

```csharp
builder.Services.AddSignalR(options =>
{
    options.MaximumReceiveMessageSize = 1024 * 1024; // 1MB
});
```

## URL State Management

Parent pages manage URL state through `NavigationManager.GetUriWithQueryParameters`:

```csharp
private void UpdateUrl()
{
    var queryParams = new Dictionary<string, object?> { ... };
    var url = Navigation.GetUriWithQueryParameters(queryParams);
    Navigation.NavigateTo(url, new NavigationOptions { ReplaceHistoryEntry = true });
}
```

Child filter components (SidebarSearch, SidebarTagCloud, DateRangeSlider) emit `EventCallback` events. Parent pages handle these events and update the URL.

## Testing Interactive Components

For bUnit tests with `PersistentComponentState`:

```csharp
this.AddBunitPersistentComponentState();
```

## Implementation Reference

- **Component patterns**: [src/TechHub.Web/AGENTS.md](../src/TechHub.Web/AGENTS.md)
- **Component tests**: [tests/TechHub.Web.Tests/AGENTS.md](../tests/TechHub.Web.Tests/AGENTS.md)
- **Reference implementation**: [ContentItemsGrid.razor](../src/TechHub.Web/Components/ContentItemsGrid.razor)
