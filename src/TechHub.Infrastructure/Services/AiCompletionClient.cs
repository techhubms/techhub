using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TechHub.Core.Configuration;
using TechHub.Core.Interfaces;

namespace TechHub.Infrastructure.Services;

/// <summary>
/// Typed HTTP client that sends chat completion requests to Azure AI Foundry (OpenAI).
/// Authenticates using an injected <see cref="TokenCredential"/> or a shared <see cref="DefaultAzureCredential"/>
/// with the <c>https://cognitiveservices.azure.com/.default</c> scope.
/// In production, the App Service site's user-assigned managed identity is granted the
/// <c>Cognitive Services OpenAI User</c> role on the AI Foundry account.
/// Locally, developers use <c>az login</c> and are granted the same RBAC role.
/// </summary>
public sealed class AiCompletionClient : IAiCompletionClient
{
    // Azure Cognitive Services token scope for Azure AI Foundry (OpenAI) inference.
    private static readonly string[] _cognitiveServicesScope =
        ["https://cognitiveservices.azure.com/.default"];

    // DefaultAzureCredential is thread-safe and reusable; share a single instance.
    // In production: picks up the App Service site's user-assigned managed identity.
    // Locally: uses 'az login' credentials after the developer is granted the RBAC role.
    private static readonly DefaultAzureCredential _sharedCredential = new();

    private readonly HttpClient _httpClient;
    private readonly AiCategorizationOptions _options;
    private readonly ILogger<AiCompletionClient> _logger;
    private readonly TokenCredential _credential;
    private readonly AiFlexCapacityTracker _flexCapacity;

    public AiCompletionClient(
        HttpClient httpClient,
        IOptions<AiCategorizationOptions> options,
        ILogger<AiCompletionClient> logger,
        TokenCredential? credential = null,
        AiFlexCapacityTracker? flexCapacity = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
        _credential = credential ?? _sharedCredential;
        _flexCapacity = flexCapacity ?? new AiFlexCapacityTracker();
    }

    /// <inheritdoc />
    public async Task<AiCompletionResult> SendCompletionAsync(string jsonBody, CancellationToken ct = default)
    {
        if (!IsFlexRequest(jsonBody))
        {
            return await SendStandardAsync(jsonBody, ct);
        }

        // Flex has no guaranteed capacity: a 429 means "no capacity right now", not "slow down".
        // Keep trying on Flex (it is half the price) and only pay the Standard price when it stays unavailable.
        // While Flex is known to be unavailable, only one probe is made so a queue of items does not wait in turn.
        var started = Stopwatch.GetTimestamp();
        var attempt = 0;
        var maxWait = _flexCapacity.IsUnavailable ? TimeSpan.Zero : _options.FlexMaxWait;

        while (true)
        {
            var result = await SendOnceAsync(jsonBody, ct);
            if (!result.IsRateLimited)
            {
                _flexCapacity.MarkAvailable();
                return result;
            }

            var delay = GetFlexRetryDelay(result.RetryAfterSeconds, attempt++);
            var elapsed = Stopwatch.GetElapsedTime(started);
            if (elapsed + delay > maxWait)
            {
                break;
            }

            _logger.LogInformation("AI Flex capacity unavailable, retrying on Flex in {Delay}s (waited {Elapsed}s so far)",
                (int)delay.TotalSeconds, (int)elapsed.TotalSeconds);
            await Task.Delay(delay, ct);
        }

        _flexCapacity.MarkUnavailable(_options.FlexUnavailableCooldown);

        if (!_options.FlexFallbackToDefaultTier)
        {
            _logger.LogWarning("AI completion unavailable: Flex capacity unavailable after {Wait}s and Standard fallback is disabled",
                (int)maxWait.TotalSeconds);
            return new AiCompletionResult(IsRateLimited: true, ResponseBody: null);
        }

        _logger.LogWarning("AI Flex capacity still unavailable after {Wait}s, falling back to the Standard tier",
            (int)maxWait.TotalSeconds);
        return await SendStandardAsync(RemoveServiceTier(jsonBody), ct);
    }

    private async Task<AiCompletionResult> SendStandardAsync(string jsonBody, CancellationToken ct)
    {
        var result = await SendOnceAsync(jsonBody, ct);
        if (result.IsRateLimited)
        {
            _logger.LogWarning("AI completion unavailable: Standard tier returned HTTP 429");
        }

        return result;
    }

    private TimeSpan GetFlexRetryDelay(int? retryAfterSeconds, int attempt)
    {
        // A server-provided Retry-After is honored in full (the FlexMaxWait check decides whether to keep waiting);
        // only the locally calculated backoff is capped.
        if (retryAfterSeconds.HasValue)
        {
            var requested = TimeSpan.FromSeconds(retryAfterSeconds.Value);
            return requested < _options.FlexMinRetryDelay ? _options.FlexMinRetryDelay : requested;
        }

        var backoff = TimeSpan.FromTicks(_options.FlexMinRetryDelay.Ticks * (1L << Math.Min(attempt, 10)));
        return backoff > _options.FlexMaxRetryDelay ? _options.FlexMaxRetryDelay : backoff;
    }

    private static bool IsFlexRequest(string jsonBody)
    {
        try
        {
            return JsonNode.Parse(jsonBody) is JsonObject body
                && string.Equals(body["service_tier"]?.GetValue<string>(), AiProfileOptions.FlexTier, StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static string RemoveServiceTier(string jsonBody)
    {
        var body = JsonNode.Parse(jsonBody)!.AsObject();
        body.Remove("service_tier");
        return body.ToJsonString();
    }

    private async Task<AiCompletionResult> SendOnceAsync(string jsonBody, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            string.Create(CultureInfo.InvariantCulture,
                $"{_options.Endpoint.TrimEnd('/')}/openai/v1/chat/completions"));

        // Acquire a managed identity / user token for the Cognitive Services scope.
        // DefaultAzureCredential caches the token internally and refreshes it before expiry,
        // so this call is cheap on subsequent requests.
        var tokenRequestContext = new TokenRequestContext(_cognitiveServicesScope);
        var accessToken = await _credential.GetTokenAsync(tokenRequestContext, ct);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken.Token);

        request.Content = new StringContent(jsonBody, Encoding.UTF8, new MediaTypeHeaderValue("application/json"));

        using var response = await _httpClient.SendAsync(request, ct);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retryAfter = ExtractRetryAfterSeconds(response);
            _logger.LogWarning("AI rate limit hit{RetryInfo}",
                retryAfter.HasValue ? $", retry-after: {retryAfter}s" : "");
            return new AiCompletionResult(IsRateLimited: true, ResponseBody: null, RetryAfterSeconds: retryAfter);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(ct);
            _logger.LogError("AI API returned {StatusCode}: {ErrorBody}", (int)response.StatusCode, errorBody);

            // Detect content filter violations and context length exceeded (400) — no point retrying these
            if (response.StatusCode == HttpStatusCode.BadRequest && !string.IsNullOrEmpty(errorBody))
            {
                var errorLower = errorBody.ToLowerInvariant();
                if (errorLower.Contains("content_filter", StringComparison.Ordinal)
                    || errorLower.Contains("content filter", StringComparison.Ordinal)
                    || errorLower.Contains("responsibleaipolicyviolation", StringComparison.Ordinal)
                    || errorLower.Contains("jailbreak", StringComparison.Ordinal))
                {
                    var detail = ExtractErrorMessage(errorBody);
                    return new AiCompletionResult(IsRateLimited: false, ResponseBody: null,
                        ContentFilterMessage: $"Content blocked by Azure AI content filter — {detail}");
                }

                if (errorLower.Contains("context_length_exceeded", StringComparison.Ordinal)
                    || errorLower.Contains("too many tokens", StringComparison.Ordinal))
                {
                    var detail = ExtractErrorMessage(errorBody);
                    return new AiCompletionResult(IsRateLimited: false, ResponseBody: null,
                        ContentFilterMessage: $"Content too large for AI model context window — {detail}");
                }
            }
        }

        response.EnsureSuccessStatusCode();
        var responseJson = await response.Content.ReadAsStringAsync(ct);
        LogUsage(jsonBody, responseJson);
        return new AiCompletionResult(IsRateLimited: false, ResponseBody: responseJson);
    }

    /// <summary>
    /// Logs token usage and the tier that actually served the call, so the real cost of each step can be checked.
    /// Never throws: a response without usage information is simply not logged.
    /// </summary>
    private void LogUsage(string requestJson, string responseJson)
    {
        try
        {
            var request = JsonNode.Parse(requestJson) as JsonObject;
            if (JsonNode.Parse(responseJson) is not JsonObject response || response["usage"] is not JsonObject usage)
            {
                return;
            }

            _logger.LogInformation(
                "AI usage: model {Model}, requested tier {RequestedTier}, served tier {ServedTier}, prompt {PromptTokens} tokens (cached {CachedTokens}), completion {CompletionTokens} tokens (reasoning {ReasoningTokens})",
                response["model"]?.GetValue<string>() ?? request?["model"]?.GetValue<string>() ?? "unknown",
                request?["service_tier"]?.GetValue<string>() ?? "default",
                response["service_tier"]?.GetValue<string>() ?? "unknown",
                usage["prompt_tokens"]?.GetValue<int>() ?? 0,
                (usage["prompt_tokens_details"] as JsonObject)?["cached_tokens"]?.GetValue<int>() ?? 0,
                usage["completion_tokens"]?.GetValue<int>() ?? 0,
                (usage["completion_tokens_details"] as JsonObject)?["reasoning_tokens"]?.GetValue<int>() ?? 0);
        }
        catch (JsonException)
        {
            // Usage logging is best-effort; the caller reports malformed responses.
        }
        catch (InvalidOperationException)
        {
            // Same: unexpected usage shape must not fail the call.
        }
    }

    /// <summary>
    /// Extracts the inner error message from an Azure OpenAI JSON error response.
    /// Falls back to the raw body (truncated) if the JSON structure is unexpected.
    /// </summary>
    private static string ExtractErrorMessage(string errorBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(errorBody);
            if (doc.RootElement.TryGetProperty("error", out var errorObj))
            {
                var message = errorObj.TryGetProperty("message", out var msgProp) ? msgProp.GetString() : null;
                var code = errorObj.TryGetProperty("code", out var codeProp) ? codeProp.GetString() : null;

                if (!string.IsNullOrWhiteSpace(message))
                {
                    return string.IsNullOrWhiteSpace(code) ? message : $"{code}: {message}";
                }
            }
        }
        catch (JsonException)
        {
            // Not valid JSON, fall through
        }

        // Truncate raw body to avoid excessively long messages
        return errorBody.Length > 200 ? string.Concat(errorBody.AsSpan(0, 200), "…") : errorBody;
    }

    /// <summary>
    /// Extracts the number of seconds to wait from rate-limit response headers.
    /// Checks <c>Retry-After</c>, <c>x-ratelimit-reset-requests</c>, and <c>x-ratelimit-timeremaining</c>.
    /// </summary>
    private static int? ExtractRetryAfterSeconds(HttpResponseMessage response)
    {
        // Standard Retry-After header (seconds or HTTP-date)
        if (response.Headers.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta.HasValue)
            {
                return (int)retryAfter.Delta.Value.TotalSeconds;
            }

            if (retryAfter.Date.HasValue)
            {
                var wait = (int)(retryAfter.Date.Value - DateTimeOffset.UtcNow).TotalSeconds;
                return wait > 0 ? wait : null;
            }
        }

        // Azure OpenAI custom headers
        foreach (var headerName in new[] { "x-ratelimit-reset-requests", "x-ratelimit-timeremaining", "retry-after-ms" })
        {
            if (response.Headers.TryGetValues(headerName, out var values))
            {
                var value = values.FirstOrDefault();
                if (int.TryParse(value, out var seconds) && seconds > 0)
                {
                    // retry-after-ms is in milliseconds
                    return headerName == "retry-after-ms" ? Math.Max(1, seconds / 1000) : seconds;
                }
            }
        }

        return null;
    }
}
