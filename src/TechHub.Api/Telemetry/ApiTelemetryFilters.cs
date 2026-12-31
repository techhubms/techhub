using System.Diagnostics;

namespace TechHub.Api.Telemetry;

/// <summary>
/// OpenTelemetry trace filter helpers specific to the API, passed to <c>AddServiceDefaults</c> in Program.cs.
/// </summary>
public static class ApiTelemetryFilters
{
    /// <summary>
    /// Response enricher that drops the trace of a request when the caller did not record its own trace, which it says
    /// in the <c>traceparent</c> header. The Web frontend does not record page views by crawlers; without this, the API
    /// still logs every call those page views make, because the Azure Monitor sampler ignores the caller's decision.
    /// Server errors are not dropped here, so crawler traffic can still reveal a broken endpoint.
    /// </summary>
    public static void SuppressIfCallerNotRecorded(Activity activity, HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(response);

        // The status is also checked on the activity: a request that fails after its headers were sent still reports 200.
        if (response.StatusCode < StatusCodes.Status500InternalServerError
            && activity.Status != ActivityStatusCode.Error
            && ActivityContext.TryParse(response.HttpContext.Request.Headers.TraceParent, null, out var caller)
            && !caller.TraceFlags.HasFlag(ActivityTraceFlags.Recorded))
        {
            // The exporter skips activities without this flag, see WebTelemetryFilters.SuppressIfClientError.
            activity.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
        }
    }
}
