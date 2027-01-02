namespace TechHub.Web.Configuration;

/// <summary>
/// Configuration for external CDN libraries used in the application.
/// Centralizes version management and SRI (Subresource Integrity) hashes.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why This Exists</strong>
/// </para>
/// <para>
/// External libraries (Highlight.js, Mermaid) are loaded from CDNs for performance.
/// This file centralizes all version numbers and SRI hashes so updates are made in ONE place.
/// </para>
/// <para>
/// <strong>Security: SRI Hashes</strong>
/// </para>
/// <para>
/// Subresource Integrity (SRI) hashes ensure CDN-served files haven't been tampered with.
/// When updating versions, you MUST update the corresponding SRI hashes.
/// </para>
/// <para>
/// To get SRI hashes:
/// <list type="bullet">
/// <item>Use <see href="https://www.srihash.org/">srihash.org</see></item>
/// <item>Or run: <c>curl -s [URL] | openssl dgst -sha512 -binary | openssl base64 -A</c></item>
/// </list>
/// </para>
/// <para>
/// <strong>Updating Versions</strong>
/// </para>
/// <para>
/// 1. Update the version constant (e.g., <see cref="HighlightJs.Version"/>)
/// 2. Update the SRI hash (e.g., <see cref="HighlightJs.CoreIntegrity"/>)
/// 3. Test locally to verify the library loads correctly
/// 4. Commit the changes
/// </para>
/// </remarks>
#pragma warning disable CA1034 // Nested types should not be visible - intentional for configuration grouping
public static class CdnLibraries
{
    /// <summary>
    /// Highlight.js configuration for syntax highlighting
    /// </summary>
    /// <remarks>
    /// <para>Latest version check: https://github.com/highlightjs/highlight.js/releases</para>
    /// <para>CDN: https://cdnjs.com/libraries/highlight.js</para>
    /// </remarks>
    public static class HighlightJs
    {
        /// <summary>
        /// Highlight.js version number
        /// </summary>
        public const string Version = "11.11.1";

        /// <summary>
        /// Base CDN URL (without version)
        /// </summary>
        public const string CdnBase = "https://cdnjs.cloudflare.com/ajax/libs/highlight.js";

        /// <summary>
        /// Full CDN URL including version
        /// </summary>
        public static string CdnUrl => $"{CdnBase}/{Version}";

        /// <summary>
        /// SRI hash for the core highlight.min.js library
        /// </summary>
        public const string CoreIntegrity = "sha512-EBLzUL8XLl+va/zAsmXwS7Z2B1F9HUHkZwyS/VKwh3S7T/U0nF4BaU29EP/ZSf6zgiIxYAnKLu6bJ8dqpmX5uw==";

        /// <summary>
        /// SRI hash for the github-dark.min.css theme
        /// </summary>
        public const string ThemeIntegrity = "sha512-rO+olRTkcf304DQBxSWxln8JXCzTHlKnIdnMUwYvQa9/Jd4cQaNkItIUj6Z4nvW1dqK0SKXLbn9h4KwZTNtAyw==";

        /// <summary>
        /// Theme CSS file name
        /// </summary>
        public const string ThemeFile = "styles/github-dark.min.css";

        /// <summary>
        /// Core languages to load for syntax highlighting (bundled with highlight.js)
        /// </summary>
        /// <remarks>
        /// These languages are included in the standard highlight.js CDN build.
        /// </remarks>
        public static readonly IReadOnlyDictionary<string, string> Languages = new Dictionary<string, string>
        {
            ["csharp"] = "sha512-E508cDPDWSFwXbo0jUpAxAuDtuKyg3qzALy/oyrTBcP07/Xz79ajxXl4LzoNAZw+hr4NAnjPhAdwN0qtmJ9ukg==",
            ["javascript"] = "sha512-yfJUrNGEC39mHLjZ37CZG69Ij9Vnan7NHxXVuuBxafgfk4F+n7j/NhNWtyhKGTYEgWfgUqzPYMZJZY1HIsPCbQ==",
            ["typescript"] = "sha512-boNfTX+JS3EKGz5StKSBao0E9B3W3/4UR6M8dUKy1SLIdiQ4SpXoBtD9IffOkut6N4quRr4uUWf8K4qXPu2YAA==",
            ["python"] = "sha512-/uCTceIDOniHf+VUKbCnP/x6GQSRrm4GwUtQYMgKa9yIZPGzlR04flSsD+2or7Pn44VY9inIHI4cwNCcZmJDw==",
            ["bash"] = "sha512-nQ9BQEzuov+Ry6EIH8ve7VKKdOG91Ix3SAQcFmOiBR5qG8sJONrph1InWTJOGjfP5QkSTSy4VnkEsPMoFYRsUQ==",
            ["yaml"] = "sha512-Y8GzCpg2u9P2M//u+lBP4ogNs3YtllnXlOlintElAyphfK8vOHAju9MlnDakr64cMa9ARpO1IUs51FjwY33g2Q==",
            ["json"] = "sha512-f2/ljYb/tG4fTHu6672tyNdoyhTIpt4N1bGrBE8ZjwIgrjDCd+rljLpWCZ2Vym9PBWQy2Tl9O22Pp2rMOMvH4g==",
            ["sql"] = "sha512-RzK8J6sL3xE7eyppcm7hjCq6fpW1kDlnKPO5jX+Z++/ChYXqsq5AoFq0z78g3jf/1DV5wMBZukqIyb+0xPkCVw==",
            ["powershell"] = "sha512-J5RVPDNPGNQPjzhjtYPsrLHTX/7GPhPU1AvmyCo/hjKWBecwfX6ByD0oG/NAS5VU3hwk8A/DVVxjXm4ZEBJwhg==",
            ["xml"] = "sha512-G6iETlA7Rg1Z7KZFmG68IxKR81lXlDYESQ3wxy/aeKHaowjIHBGG03C79OveDgTsBN6h/2GNtQFNi8QDOAgmHg==",
            ["css"] = "sha512-fQhadp2Av4sRhTYd9TEggQW4NrosThwDUXIMLin90uepvmCZG0mRTdPVtHujrXD22qMTtdQlrAEdvWocezI8ow==",
            ["markdown"] = "sha512-j4HfSOGvYNRQiq8wvftDi9oVmhSqJuh2dALD+Btn53looHt+e1aaNX9gcQsnUAi42694fFhmmU4fx8nzs6VN7Q==",
            ["dockerfile"] = "sha512-I2W0xPYARYkIy70gPRp7+04UsyKccIdvUSR7WI+7L8n9h7hVT/cg4+3QDBoiQZKMQVdefkdh+J5VieA48ziT4A==",
            ["http"] = "sha512-7wE5DCSJGCot8eH0ZHIVkwOMYLTpOrFzPZyaNChkiHczsPsaqem7kld4jXYcQB7phIbB0e/t66EIoLFkl02B+Q==",
            ["plaintext"] = "sha512-8G3A7cgC22yWtFGqrwXjmznP+IcB9wYQRgsOVO4pQDpJ0HWgpD8lMMShOXdU225S4qww0bEUwsz+foINFWbwwQ=="
        };

        /// <summary>
        /// Third-party language plugins for highlight.js
        /// </summary>
        /// <remarks>
        /// <para>
        /// These languages require separate 3rd party plugins. They are loaded from GitHub via jsDelivr
        /// since most aren't published to npm.
        /// </para>
        /// <para>
        /// Available plugins for Azure/IaC languages:
        /// <list type="bullet">
        /// <item><c>highlightjs-terraform</c> - Terraform/HCL syntax (aliases: terraform, tf, hcl)</item>
        /// </list>
        /// </para>
        /// <para>
        /// <strong>Not Yet Available:</strong>
        /// <list type="bullet">
        /// <item>Bicep - Listed in SUPPORTED_LANGUAGES.md but plugin doesn't exist yet</item>
        /// <item>ARM templates - Just JSON, use built-in 'json' language</item>
        /// </list>
        /// </para>
        /// </remarks>
        public static class ThirdPartyLanguages
        {
            /// <summary>
            /// Terraform/HCL plugin configuration
            /// </summary>
            /// <remarks>
            /// Repository: https://github.com/highlightjs/highlightjs-terraform
            /// Loaded via jsDelivr GitHub CDN (not published to npm)
            /// </remarks>
            public const string TerraformCdnUrl = "https://cdn.jsdelivr.net/gh/highlightjs/highlightjs-terraform@73b76daa5a694000317ecc81c2715ff1537ce6a6/terraform.js";

            /// <summary>
            /// SRI hash for the Terraform language plugin.
            /// </summary>
            public const string TerraformIntegrity = "sha512-B86x9gdDzeHk5gxKRz65j1nkbnKinHcITIdr11v8OhQkXY0vKmJL3hn2esEjt7KzT4+dfh4dkZlEyusgR4M9bw==";

            // Note: Bicep plugin (highlightjs-bicep) is listed in highlight.js SUPPORTED_LANGUAGES.md
            // but the repository doesn't actually exist. ARM templates are JSON-based.
        }
    }

    /// <summary>
    /// Mermaid.js configuration for diagrams
    /// </summary>
    /// <remarks>
    /// <para>Latest version check: https://github.com/mermaid-js/mermaid/releases</para>
    /// <para>CDN: https://www.jsdelivr.com/package/npm/mermaid</para>
    /// </remarks>
    public static class Mermaid
    {
        /// <summary>
        /// Mermaid version number (pinned for stability)
        /// </summary>
        /// <remarks>
        /// Latest at time of writing: 11.13.0 (Mar 11, 2026)
        /// </remarks>
        public const string Version = "11.13.0";

        /// <summary>
        /// Full CDN URL for Mermaid (pinned version) — primary.
        /// </summary>
        public static string CdnUrl => $"https://cdn.jsdelivr.net/npm/mermaid@{Version}/dist/mermaid.min.js";

        /// <summary>
        /// Ordered list of CDN URLs for Mermaid. The loader tries each in order,
        /// falling back to the next one if the previous fails. This guards against
        /// transient outages of a single CDN (e.g., jsdelivr 5xx responses).
        /// </summary>
        public static readonly IReadOnlyDictionary<string, string> CdnUrls = new Dictionary<string, string>
        {
            [$"https://cdn.jsdelivr.net/npm/mermaid@{Version}/dist/mermaid.min.js"] = "sha512-dtJ3Ekirh8VcgixdsrjPuZ5rO6Hftz0ISFlQqcKbpyk+Qd0jkJX7K3I30m1UwMVMmdhdf1OrQnLOtatWPb6BPA==",
            [$"https://unpkg.com/mermaid@{Version}/dist/mermaid.min.js"] = "sha512-dtJ3Ekirh8VcgixdsrjPuZ5rO6Hftz0ISFlQqcKbpyk+Qd0jkJX7K3I30m1UwMVMmdhdf1OrQnLOtatWPb6BPA==",
        };
    }
}
#pragma warning restore CA1034
