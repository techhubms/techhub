# Page Structure

This document describes the semantic HTML structure, page layouts, and component architecture used across Tech Hub pages.

## Semantic HTML Structure

All pages use proper semantic HTML5 elements for accessibility, SEO, and maintainability.

### Layout-Level Structure

The `MainLayout.razor` component renders elements shared across all pages:

- **SkipLink** - Accessibility bypass for keyboard users (WCAG 2.4.1)
- **Header** - Site navigation (NavHeader + SectionBanner + SubNav), automatically configured from the current URL and SectionCache
- **Body** - The page component, or inline not-found content when the URL does not match a section, collection or fixed page
- **Footer** - Site footer
- **Error UI** - The `#blazor-error-ui` banner for unhandled errors

Canonical URL, RSS autodiscovery, Open Graph and JSON-LD tags are rendered by the `SeoMetaTags` component in each page, not by the layout. `HeadContent` from a layout does not render during SSR prerendering, so these tags would be missing for crawlers. See [seo.md](seo.md).

Individual pages only render their `<main>` content area. They do not include `<SkipLink />` or `<Header>`.

Admin pages use `AdminLayout` instead of `MainLayout`. See [admin.md](admin.md) for the admin UI and [newsletter.md](newsletter.md) for the newsletter pages (subscribe, confirm, manage, unsubscribe).

### Required Structure by Page Type

**Homepage** (`Home.razor`):

```html
<html>
  <header>                           <!-- Rendered by MainLayout (NavHeader + SectionBanner) -->
  <main class="page-with-sidebar">   <!-- Main content wrapper -->
    <aside class="sidebar">          <!-- SidebarToggle + MobileSidebarToolbar with panels: Latest, Tags -->
    <section class="home-main-content">  <!-- Section cards grid -->
  </main>
  <footer>                           <!-- Rendered by MainLayout -->
</html>
```

**Section Pages** (`SectionCollection.razor`):

```html
<html>
  <header>                           <!-- Rendered by MainLayout (NavHeader + section banner) -->
  <main class="page-with-sidebar">   <!-- Main content wrapper -->
    <aside class="sidebar">          <!-- SidebarToggle + MobileSidebarToolbar with panels: Search, Date, Tags -->
    <section>                        <!-- Content items grid -->
  </main>
  <footer>                           <!-- Rendered by MainLayout -->
</html>
```

**Content Item Pages** (`ContentItem.razor`):

```html
<html>
  <header>                           <!-- Rendered by MainLayout (NavHeader + section banner) -->
  <main class="page-with-sidebar">   <!-- Main content wrapper -->
    <aside class="sidebar">          <!-- SidebarToggle + MobileSidebarToolbar with panels: Tags, Table of Contents -->
    <article>                        <!-- Individual content item -->
  </main>
  <footer>                           <!-- Rendered by MainLayout -->
</html>
```

**Custom Pages** (handbook, levels, etc.):

```html
<html>
  <header>                           <!-- Rendered by MainLayout (NavHeader + section banner) -->
  <main class="page-with-sidebar">   <!-- Main content wrapper -->
    <aside class="sidebar">          <!-- SidebarToggle + MobileSidebarToolbar with panels: Table of Contents (+ others per page) -->
    <article class="article-body">   <!-- Selected video/content -->
  </main>
  <footer>                           <!-- Rendered by MainLayout -->
</html>
```

**Authors Page** (`Authors.razor`, routes `/all/authors` and `/all/authors/{authorName}`):

```html
<html>
  <header>                           <!-- Rendered by MainLayout -->
  <main class="page-with-sidebar">   <!-- Main content wrapper -->
    <aside class="sidebar">          <!-- SidebarToggle + one "Authors" panel: filter box + author list with item counts -->
    <section>                        <!-- Prompt to pick an author, or that author's ContentItemsGrid -->
  </main>
  <footer>                           <!-- Rendered by MainLayout -->
</html>
```

The author list is shared in a short-lived Web cache. The sidebar displays at most 50 authors per page, with pagination above and below the list, and the persisted prerender state contains only that page. Typing filters the complete list without another API call; the search form and page links also work without JavaScript. Each author link navigates to `/all/authors/{authorName}`. The `authors` entry in the `all` section is a custom collection, not a content type.

**About Page** (`About.razor`):

```html
<html>
  <header>                           <!-- Rendered by MainLayout (NavHeader + section banner) -->
  <main class="page-without-sidebar">  <!-- Main content wrapper (no sidebar) -->
    <section>                        <!-- Team member grid -->
  </main>
  <footer>                           <!-- Rendered by MainLayout -->
</html>
```

## Semantic Element Usage

### Element Guidelines

| Element | Purpose | Example Usage |
|---------|---------|---------------|
| `<header>` | Site-wide navigation and page headers | NavHeader, SectionBanner, SubNav |
| `<main>` | Primary content wrapper (one per page) | Container for sidebar + main content |
| `<aside>` | Sidebar content (supplementary) | Tag clouds, RSS links, table of contents |
| `<section>` | Thematic grouping of content | Section cards grid, content items grid |
| `<article>` | Self-contained, distributable content | Blog posts, videos, content item details |
| `<footer>` | Site footer | Copyright, links, authorship |

### Choosing Between `<section>` and `<article>`

**Use `<section>` when**:

- Content is a thematic grouping (grid of cards, list of items)
- Content depends on surrounding context
- Examples: Section cards grid, content items grid, team members grid

**Use `<article>` when**:

- Content is self-contained and independently distributable
- Could be extracted and still make sense
- Examples: Blog post detail, video detail, content item detail

### Common Mistakes to Avoid

| Wrong | Correct |
|-------|---------|
| `<div>content</div>` inside `<main>` | `<section>content</section>` or `<article>content</article>` |
| `<div class="home-main-content">` | `<section class="home-main-content">` |
| `<main><div>content</div></main>` | `<main><section>content</section></main>` |

## Page Layout Classes

**CSS Classes** (defined in `page-container.css`):

- **`.page-with-sidebar`** - Applied to `<main>` for two-column grid layout (300px sidebar + 1fr content). The sidebar column shrinks to 48px when the sidebar is collapsed (see [Desktop Sidebar Collapse](#desktop-sidebar-collapse))
- **`.page-without-sidebar`** - Applied to `<main>` for single-column centered layout
- **`.article-body`** - Applied to content container within `<article>` for typography styling

A `.hero-banner` placed directly inside `.page-with-sidebar` sits in the content column on desktop and above the sidebar toolbar on mobile (see [Hero Banner](#hero-banner)).

**Why `<aside>` is INSIDE `<main>`**: Per WAI-ARIA best practices, complementary content (`<aside>`) that's directly related to the main content should be nested within the `<main>` landmark. This helps assistive technologies understand the page structure.

## Sticky Header Architecture

The navigation uses `display: contents` to achieve proper sticky behavior across the full page scroll.

### The Problem

By default, `position: sticky` elements only stick while their parent container is visible. With a traditional `<header>` wrapper, navigation would disappear once you scrolled past the section banner.

### The Solution

Use `display: contents` on the `<header>` element to "remove" it from the box tree, allowing sticky children to stick relative to `<body>` instead of `<header>`.

```css
/* Header.razor.css */
header {
    display: contents;
    /* Removes header from box tree - nav/subnav become direct children of body */
}

/* NavHeader.razor.css */
.main-nav {
    position: sticky;
    top: 0;              /* Sticks to very top of viewport */
    z-index: 1000;       /* Above scrolling content (raised to 1002 on mobile) */
}

/* SubNav.razor.css */
.sub-nav {
    position: sticky;
    top: 76px;          /* Desktop: sticks below main-nav (76px = main-nav height) */
    z-index: 999;       /* Slightly lower than main-nav */
    /* Mobile (≤ 1292px): top: var(--mobile-nav-height) (64px) to sit below the compact header */
}
```

### How It Works

1. `display: contents` makes the browser treat `<nav>`, `<section-banner>`, and `<subnav>` as direct children of `<body>` for layout purposes
2. `position: sticky` on navigation elements makes them stick relative to the viewport scroll
3. Section banner scrolls normally and slides underneath the navigation
4. Layered sticking achieved through `top` offsets: main-nav at `0`, sub-nav at `76px`

### Benefits

- Navigation remains visible during entire page scroll
- Section banner scrolls away naturally, revealing content
- Clean HTML structure maintained (semantic `<header>` wrapper)
- No JavaScript required

## Sidebar Component Architecture

Pages define layout structure with `<aside class="sidebar">`, sidebar components only render their content.

### Responsibility Pattern

**Pages** (`SectionCollection.razor`, `Home.razor`, `ContentItem.razor`):

- Use `.page-with-sidebar` container class
- Define the `<aside class="sidebar">` container
- Render `SidebarToggle` (desktop collapse button) and a `MobileSidebarToolbar`
- Determine which sidebar components to render
- Control component order and composition
- Pass required parameters to components

**Sidebar Components** (`SidebarSearch.razor`, `SidebarTagCloud.razor`, `SidebarToc.razor`, `DateRangeSlider.razor`):

- Render their specific content (search box, tag cloud, table of contents, date slider)
- Use semantic HTML appropriate to their purpose (`<nav>`, `<div>`, etc.)
- Apply shared sidebar styles (`.sidebar-section`, `.sidebar-link-button`, etc.)
- DO NOT wrap themselves in `<aside class="sidebar">`
- DO NOT define their own container positioning

### Example Page with Sidebar

All pages with sidebars wrap their sidebar components in `MobileSidebarToolbar` and `MobileSidebarPanel`. On desktop, the toolbar is invisible (`display: contents`); on mobile, it renders a button bar for toggling individual panels.

```razor
<main class="page-with-sidebar">
    <!-- Page defines sidebar container -->
    <aside class="sidebar">
        <SidebarToggle />
        <MobileSidebarToolbar>
            <MobileSidebarPanel Label="Search" Icon="search">
                <SidebarSearch ... />
            </MobileSidebarPanel>
            <MobileSidebarPanel Label="Tags" Icon="tags">
                <SidebarTagCloud ... />
            </MobileSidebarPanel>
        </MobileSidebarToolbar>
    </aside>
    
    <!-- Use section for listing/grid content -->
    <section>
        <ContentItemsGrid ... />
    </section>
</main>
```

The site header (`Header`) is rendered by `MainLayout`, so pages never include it.

### Available Sidebar Components

| Component | Purpose | Parameters |
|-----------|---------|------------|
| `SidebarSearch` | Search box with exact-match toggle | `SearchQuery`, `ExactMatch` (plus change callbacks) |
| `DateRangeSlider` | Date range filter | `FromDate`, `ToDate`, `DefaultLastDays` (plus change callback) |
| `SidebarTagCloud` | Interactive tag cloud for filtering | `SectionName` (fetches from API), `Tags` (optional, shows real counts for specific tags) |
| `SidebarToc` | Table of contents from HTML headings | `HtmlContent`, `Title`, `MinLevel`, `MaxLevel` (see [toc-component.md](toc-component.md)) |
| `SidebarToggle` | Desktop sidebar collapse button | None |
| `MobileSidebarToolbar` | Wraps the panels; button bar on mobile, invisible on desktop | `ChildContent` |
| `MobileSidebarPanel` | One toggleable panel inside the toolbar | `Label`, `Icon`, `HasActiveFilter` |

`SidebarRssLinks` and `MobileSidebarCollapse` exist in the codebase but no page uses them today.

### Sidebar Component Semantic HTML

Each component chooses its own semantic wrapper:

- `<nav>` - For site navigation and the table of contents
- `<div>` - For non-navigational content (search, tag cloud, metadata)
- `<aside>` - ONLY used by pages for the outer sidebar container

Multiple `<nav>` elements per page are valid. Screen readers can distinguish between different navigation sections.

## Desktop Sidebar Collapse

On desktop (> 1292px) users can collapse the sidebar to a narrow rail with the `SidebarToggle` button at the top of the sidebar, which gives the content column more room.

- **State**: Persisted in the `sidebar-collapsed` cookie (1 year, `SameSite=Lax`) so the choice survives page loads and browser sessions
- **Server rendering**: `App.razor` reads the cookie during SSR and adds the `sidebar-collapsed` class to `<html>`, so the first paint already shows the right layout (no flash, no inline script). `SidebarToggle` reads the same cookie to pick its initial icon and label
- **Toggle**: Clicking the button calls `TechHub.sidebar.toggle()` in `sidebar-toggle.js`, which flips the class on `<html>` and rewrites the cookie
- **Layout**: With `html.sidebar-collapsed`, `.page-with-sidebar` uses a 48px first column and a wider section card grid (`page-container.css`), and `sidebar.css` hides everything in the sidebar except the toggle button
- **Mobile and tablet**: The collapsed state is ignored at ≤ 1292px, where the toolbar-based sidebar applies

Every page that uses `.page-with-sidebar` renders `SidebarToggle`.

## Hero Banner

`HeroBanner` is a collapsible announcement banner shown above the content on section pages whose configuration enables it (currently used by `SectionCollection`). It renders nothing when no cards are active.

- **Data**: Cards come from `HeroBannerCache`, an in-process singleton populated at startup and refreshed every 5 minutes by `HeroBannerCacheRefreshService`, so rendering needs no per-request API call. The data originates from the custom pages API (see [custom-pages.md](custom-pages.md))
- **Active cards**: A card shows when today's date (Europe/Brussels) falls between its start and end date (inclusive), and its optional section list contains the current section
- **Collapse state**: Stored in the `hero-banner-collapsed` cookie
- **Auto-expand on new content**: A hash of the active card titles is stored in the `hero-banner-hash` cookie. When the hash differs (new cards appeared), the banner opens even if the visitor collapsed it earlier, and the hash cookie is updated so it stays closed on the next visit if collapsed again
- **Persistence**: The component state is persisted across prerender and hydration with `PersistentComponentState`
- **Layout**: See [Page Layout Classes](#page-layout-classes) for placement on desktop and mobile

## Reconnect Modal

`ReconnectModal` (in `Components/Layout`) is a `<dialog>` that Blazor shows when the interactive circuit is lost. Its companion module `ReconnectModal.razor.js` handles the circuit states:

| State | Behavior |
|-------|----------|
| Show | Opens the dialog with "Rejoining the server..." and a countdown between attempts |
| Failed | Shows **Retry** and **Reload Page** buttons, and retries automatically when the tab becomes visible again |
| Paused | Offers a **Resume** button for sessions paused by the server |
| Rejected | Reloads the page, because the circuit no longer exists |
| Hide | Fades the dialog out before closing it so content resizing is not visible |

`App.razor` renders the modal once for the whole site.

## Skeleton Loading States

Skeleton loading states provide immediate visual feedback that navigation completed and content is loading.

### When to Use Skeletons

| Use Case | Use Skeleton? |
|----------|---------------|
| Content pages (Section, article detail) | Yes |
| API-dependent components | Yes |
| Heavy data pages | Yes |
| Home page (lightweight data) | No |
| Static pages without API calls | No |
| Fast-loading components (<100ms) | No |

### Why Skeletons Matter

1. **Immediate feedback** - Users know navigation completed
2. **Page structure visible** - Shows layout immediately
3. **Better perceived performance** - Feels faster than blank page
4. **Prevents layout shift** - Skeleton reserves space for content

### Skeleton Layout Architecture

Use CSS Grid with three independently-loading components that maintain stable positions. Each component shows skeleton placeholders while loading.

**Key Principles**:

1. CSS Grid areas have fixed positions that never change
2. Each component loads its own data asynchronously
3. Show loading state without layout shift
4. Use `@key` directive to force component re-render on navigation

## Mobile Navigation

On mobile devices (≤ 1292px), the layout adapts with a hamburger menu, dropdown SubNav, and a sidebar toolbar with expandable panels.

### Responsive Behavior

- **Navigation**: Desktop nav links hidden; hamburger button shown instead
- **SubNav**: Switches from horizontal button bar to a dropdown menu (remains sticky below the compact header)
- **Sidebar**: Replaced by a `MobileSidebarToolbar` with per-panel toggle buttons; all panels hidden by default
- **Grid**: Changes from two-column (300px sidebar + content) to single-column layout
- **Touch targets**: Minimum 44px (`--touch-target-min-size`) for accessibility

### Breakpoints

| Breakpoint | Behavior |
|---|---|
| ≤ 1292px | Hamburger menu, compact header (`--mobile-nav-height`, 64px), SubNav dropdown, sidebar toolbar, single-column grid |
| ≤ 768px | Reduced padding, secondary layout adjustments |

### Hamburger Menu

The `NavHeader` component includes a hamburger button (three-line icon) that opens a slide-out menu panel with hierarchical navigation. Each section expands to show its collections and custom pages.

**DOM structure**:

```html
<nav class="main-nav">              <!-- Sticky nav bar, z-index 1002 on mobile -->
    <div class="main-nav-content">
        <a class="site-logo">
            <!-- Copilot logo (only on tech.xebia.ms) -->
            <img class="logo-copilot-icon" />
            <span class="logo-text">...</span>  <!-- "Xebia" or "Tech Hub" based on domain -->
        </a>
        <div class="nav-links">...</div>    <!-- Hidden on mobile -->
        <button class="hamburger-btn">...</button>  <!-- Visible on mobile -->
    </div>
</nav>
<div id="mobile-menu" class="mobile-menu">  <!-- Fixed panel, z-index 1001, slides from right -->
    <!-- Expandable section headers with sub-items -->
</div>
<div class="mobile-menu-overlay">...</div>  <!-- z-index 1000 -->
```

**Key behaviors**:

- Hamburger animates to X when open (CSS `rotate` transition on three `<span>` lines)
- Menu panel slides in from right (`min(320px, 85vw)` width, starts at `top: var(--mobile-nav-height)`)
- Background overlay blocks interaction with page content
- Body scroll locked via JS interop (`mobile-nav.js`)
- Clicking a link closes the menu and navigates
- Menu closes on `NavigationManager.LocationChanged`
- Active section and sub-item highlighted with `var(--color-purple-bright)`

### Z-Index Stacking (Mobile)

| Layer | z-index | Element |
|---|---|---|
| Nav header | 1002 | `.main-nav` (contains hamburger button) |
| Menu panel | 1001 | `.mobile-menu.open` (slide-out panel) |
| Overlay | 1000 | `.mobile-menu-overlay` (click-to-close backdrop) |

The `.main-nav` z-index is raised to 1002 on mobile so the hamburger button remains clickable above the open menu panel. The menu panel starts at `top: var(--mobile-nav-height)` to sit below the compact nav header.

### Compact Header

On mobile (≤ 1292px) the NavHeader shrinks to `--mobile-nav-height` (64px) showing only the logo and hamburger button. On desktop (> 1292px) the full 76px header (`--main-nav-height`) with horizontal nav links is displayed.

### SubNav on Mobile

The SubNav remains sticky on mobile but switches from a horizontal button bar to a dropdown menu:

- **Desktop**: Horizontal button bar at `position: sticky; top: 76px`
- **Mobile**: Dropdown toggle at `position: sticky; top: var(--mobile-nav-height)` (below compact header)
- The dropdown shows the currently active collection label with a chevron
- Clicking opens an absolute-positioned menu with all collection and custom page links
- Each dropdown item has `min-height: 44px` touch target

**Homepage and About page**: The SubNav shows action buttons on desktop and mobile, without a dropdown. The homepage has buttons such as Home, Newsletter, MCP and the content statistics; the About page shows the Discord button and no statistics.

### Sidebar Toolbar (`MobileSidebarToolbar` + `MobileSidebarPanel`)

On mobile, sidebar content is organized into individually toggleable panels accessed via a button toolbar (see [Sidebar Component Architecture](#sidebar-component-architecture) for the Razor composition pattern).

**How it works**:

- **Desktop (> 1292px)**: Toolbar uses `display: contents`, buttons are `display: none` — all panels are always visible as a standard 300px sidebar column
- **Mobile (≤ 1292px)**: A horizontal scrollable button bar appears with icon + label for each panel. All panels are hidden by default. Clicking a button toggles that panel; only one panel can be open at a time

**Available icons**: `search`, `calendar`, `tags`, `rss`, `toc`, `latest`, `updates`, `filter`

**Active filter indicator**: Panels accept a `HasActiveFilter` boolean parameter. When `true`, the toolbar button shows a small purple dot and a subtle border highlight, giving users a visual cue that filters are active in that panel — even when the panel is collapsed on mobile.

**Panel configuration by page**:

| Page | Panels (Label / Icon) |
|---|---|
| Home | "Latest" / `latest`, "Tags" / `tags` |
| SectionCollection (Browse page `/section/all`) | "Content" / `filter` *(conditional)*, "Search" / `search`, "Date" / `calendar`, "Tags" / `tags` |
| SectionCollection (collection page `/section/collection`) | "Search" / `search`, "Date" / `calendar`, "Tags" / `tags` |
| ContentItem | "Tags" / `tags`, "Table of Contents" / `toc` |
| GitHubCopilotFeatures | "Subscriptions" / `filter` (no table of contents) |
| GitHubCopilotVSCodeUpdates | "Recent Updates" / `updates`, "Table of Contents" / `toc` |
| SectionTimeline | "Show" / `filter` |
| Authors (`/all/authors`) | "Authors" / `filter` (with `HasActiveFilter` while the name filter is set) |
| Custom Pages (Levels, Handbook, Getting Started, GenAI, DXSpace, AISDLC) | "Table of Contents" / `toc` |

### Mobile CSS Architecture

Mobile navigation styles are in component-scoped CSS:

- **Hamburger + menu panel**: `NavHeader.razor.css` — all mobile styles in `@media (max-width: 1292px)` block
- **SubNav dropdown**: `SubNav.razor.css` — dropdown toggle and menu at `@media (max-width: 1292px)`
- **Sidebar toolbar + panels**: `wwwroot/css/sidebar.css` — toolbar button bar visibility, panel show/hide
- **JS scroll lock**: `wwwroot/js/mobile-nav.js` — `lockScroll()` / `unlockScroll()` for body positioning during menu open
- **Reduced motion**: All animations respect `prefers-reduced-motion: reduce`

## Load More Pagination

Long content lists use a "Load more" button for progressive loading.

### Configuration

- **Implementation**: `ContentItemsGrid.razor` (used by section and collection pages, and the Authors page)
- **Items per batch**: 40 items
- **URL parameter preservation**: Maintains filters/search when loading more
- **Back navigation**: Loaded batches are kept in a circuit-scoped cache (`ContentGridStateCache`), so returning from a detail page restores all previously loaded items instead of only the first batch

### Pattern

```razor
@if (hasMoreContent)
{
    <div class="load-more-container">
        <button class="load-more-btn" @onclick="LoadNextBatch" disabled="@isLoadingMore">
            @if (isLoadingMore) { <span>Loading…</span> }
            else { <span>Load more</span> }
        </button>
    </div>
}
else if (contentItems.Any())
{
    <div class="end-of-content" role="status">
        <p>End of content</p>
    </div>
}

@code {
    private const int BatchSize = 40;
    private bool hasMoreContent = true;
    private bool isLoadingMore;

    private async Task LoadNextBatch()
    {
        if (isLoadingMore || !hasMoreContent) return;
        isLoadingMore = true;
        StateHasChanged();
        try { await LoadBatch(currentBatch + 1); }
        finally { isLoadingMore = false; StateHasChanged(); }
    }
}
```

No JavaScript is needed — the button is a pure Blazor server-side interaction.

## Implementation Reference

- **Page container CSS**: [src/TechHub.Web/wwwroot/css/page-container.css](../src/TechHub.Web/wwwroot/css/page-container.css)
- **Sidebar CSS**: [src/TechHub.Web/wwwroot/css/sidebar.css](../src/TechHub.Web/wwwroot/css/sidebar.css)
- **Blazor component patterns**: [src/TechHub.Web/AGENTS.md](../src/TechHub.Web/AGENTS.md)
