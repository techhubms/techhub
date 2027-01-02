import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';

const MODULE_PATH = '../../src/TechHub.Web/wwwroot/js/page-scripts.js';

describe('page-scripts.js', () => {
    beforeEach(() => {
        document.body.innerHTML = '';
        delete window.initHighlighting;
        delete window.initMermaid;
        delete window.initTocScrollSpy;
        delete window.initCustomPages;
        delete window.markScriptsLoading;
        delete window.markScriptsReady;
        delete window.__scriptsReady;
        delete window.__scriptsReadyCount;
        delete window.__e2eSignal;

        // Provide CDN config that page-scripts.js expects
        window.TechHubCDN = {
            highlightJs: {
                cdnUrl: 'https://cdn.example.com/hljs',
                coreIntegrity: 'sha384-core',
                themeIntegrity: 'sha384-theme',
                themeFile: 'styles/dark.min.css',
                languages: { javascript: 'sha384-javascript', csharp: 'sha384-csharp' },
                thirdPartyLanguages: {
                    terraform: { url: 'https://cdn.example.com/terraform.js', integrity: 'sha384-terraform' },
                },
            },
            mermaid: {
                sources: {
                    'https://cdn.example.com/mermaid.js': 'sha384-primary',
                    'https://fallback.example.com/mermaid.js': 'sha384-fallback',
                },
            },
        };

        vi.resetModules();
    });

    afterEach(() => {
        delete window.TechHubCDN;
        delete window.hljs;
        delete window.mermaid;
        document.head.querySelectorAll('link[href^="https://cdn.example.com/"]').forEach(link => link.remove());
        vi.useRealTimers();
        vi.restoreAllMocks();
    });

    it('should export initHighlighting, initMermaid, initTocScrollSpy, initCustomPages', async () => {
        const mod = await import(MODULE_PATH);

        expect(typeof mod.initHighlighting).toBe('function');
        expect(typeof mod.initMermaid).toBe('function');
        expect(typeof mod.initTocScrollSpy).toBe('function');
        expect(typeof mod.initCustomPages).toBe('function');
    });

    it('should expose init functions globally on window', async () => {
        await import(MODULE_PATH);

        expect(typeof window.initHighlighting).toBe('function');
        expect(typeof window.initMermaid).toBe('function');
        expect(typeof window.initTocScrollSpy).toBe('function');
        expect(typeof window.initCustomPages).toBe('function');
    });

    describe('markScriptsLoading / markScriptsReady', () => {
        it('should expose markScriptsLoading and markScriptsReady', async () => {
            await import(MODULE_PATH);

            expect(typeof window.markScriptsLoading).toBe('function');
            expect(typeof window.markScriptsReady).toBe('function');
        });

        it('should set __scriptsReady=false on loading', async () => {
            await import(MODULE_PATH);

            window.markScriptsLoading();

            expect(window.__scriptsReady).toBe(false);
        });

        it('should set __scriptsReady=true on ready', async () => {
            await import(MODULE_PATH);

            window.markScriptsLoading();
            window.markScriptsReady();

            expect(window.__scriptsReady).toBe(true);
        });

        it('should count completed ready signals so the circuit start can tell a ready page apart', async () => {
            await import(MODULE_PATH);

            window.markScriptsLoading();
            window.markScriptsReady();

            expect(window.__scriptsReadyCount).toBe(1);
        });

        it('should fire e2eSignal events', async () => {
            await import(MODULE_PATH);

            const signals = [];
            window.__e2eSignal = (name) => signals.push(name);

            window.markScriptsLoading();
            window.markScriptsReady();

            expect(signals).toContain('scripts-loading');
            expect(signals).toContain('scripts-ready');
        });

        it('should notify __onScriptsReadySignal on every call, even when already ready', async () => {
            await import(MODULE_PATH);
            const onSignal = vi.fn();
            window.__onScriptsReadySignal = onSignal;

            window.markScriptsReady();
            window.markScriptsReady();

            expect(onSignal).toHaveBeenCalledTimes(2);
            delete window.__onScriptsReadySignal;
        });
    });

    describe('initHighlighting', () => {
        it('loads the theme and every script with its own integrity hash', async () => {
            document.body.innerHTML = '<pre><code>hello</code></pre>';
            window.hljs = { highlightAll: vi.fn() };
            const scripts = [];
            vi.spyOn(document.body, 'appendChild').mockImplementation(script => {
                scripts.push(script);
                queueMicrotask(() => script.onload());
                return script;
            });
            const mod = await import(MODULE_PATH);

            await mod.initHighlighting();

            const theme = document.head.querySelector('link[href="https://cdn.example.com/hljs/styles/dark.min.css"]');
            expect(theme.integrity).toBe('sha384-theme');
            expect(theme.crossOrigin).toBe('anonymous');
            expect(scripts.map(script => [script.src, script.integrity, script.crossOrigin])).toEqual([
                ['https://cdn.example.com/hljs/highlight.min.js', 'sha384-core', 'anonymous'],
                ['https://cdn.example.com/hljs/languages/javascript.min.js', 'sha384-javascript', 'anonymous'],
                ['https://cdn.example.com/hljs/languages/csharp.min.js', 'sha384-csharp', 'anonymous'],
                ['https://cdn.example.com/terraform.js', 'sha384-terraform', 'anonymous'],
            ]);
            expect(window.hljs.highlightAll).toHaveBeenCalledOnce();
        });

        it('should return early if no pre code elements exist', async () => {
            const mod = await import(MODULE_PATH);

            // No <pre><code> in DOM — should not throw or load anything
            await mod.initHighlighting();

            // No scripts should have been appended
            const scripts = document.querySelectorAll('script');
            expect(scripts.length).toBe(0);
        });
    });

    describe('initMermaid', () => {
        it('retains the source integrity through retries and fallback', async () => {
            vi.useFakeTimers();
            document.body.innerHTML = '<div class="mermaid">graph TD</div>';
            window.mermaid = { initialize: vi.fn(), run: vi.fn().mockResolvedValue() };
            const scripts = [];
            vi.spyOn(console, 'warn').mockImplementation(() => {});
            vi.spyOn(document.body, 'appendChild').mockImplementation(script => {
                scripts.push(script);
                queueMicrotask(() => script.src.includes('fallback') ? script.onload() : script.onerror(new Event('error')));
                return script;
            });
            const mod = await import(MODULE_PATH);

            const initialization = mod.initMermaid();
            await vi.runAllTimersAsync();
            await initialization;

            expect(scripts.map(script => [script.src, script.integrity, script.crossOrigin])).toEqual([
                ['https://cdn.example.com/mermaid.js', 'sha384-primary', 'anonymous'],
                ['https://cdn.example.com/mermaid.js', 'sha384-primary', 'anonymous'],
                ['https://fallback.example.com/mermaid.js', 'sha384-fallback', 'anonymous'],
            ]);
            expect(window.mermaid.initialize).toHaveBeenCalledOnce();
            expect(window.mermaid.run).toHaveBeenCalledOnce();
        });

        it('should return early if no unprocessed mermaid elements exist', async () => {
            const mod = await import(MODULE_PATH);

            // No .mermaid elements
            await mod.initMermaid();

            const scripts = document.querySelectorAll('script');
            expect(scripts.length).toBe(0);
        });

        it('should skip already-processed mermaid elements', async () => {
            document.body.innerHTML = '<div class="mermaid" data-processed="true">graph TD</div>';

            const mod = await import(MODULE_PATH);
            await mod.initMermaid();

            // Should not attempt to load mermaid CDN
            const scripts = document.querySelectorAll('script');
            expect(scripts.length).toBe(0);
        });
    });

    describe('initTocScrollSpy', () => {
        it('should return early if no [data-toc-scroll-spy] element exists', async () => {
            const mod = await import(MODULE_PATH);

            // Should not throw
            await mod.initTocScrollSpy();
        });
    });

    describe('initCustomPages', () => {
        it('should return early if no collapsible or expandable elements exist', async () => {
            const mod = await import(MODULE_PATH);

            // Should not throw
            await mod.initCustomPages();
        });
    });
});
