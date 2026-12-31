using System.Diagnostics;
using OpenTelemetry;

namespace TechHub.Web.Telemetry;

/// <summary>
/// OpenTelemetry activity processor that keeps Blazor activities without diagnostic value out of the
/// trace export pipeline: <em>failed</em> Blazor Server hub method calls and the component routes of page requests.
///
/// <para>
/// When the client has already disconnected (navigated away, closed the tab), the server still
/// attempts to push a component update, which fails because the circuit is gone. This produces
/// a <c>ComponentHub/UpdateRootComponents</c> activity with
/// <see cref="ActivityStatusCode.Error"/> — no HTTP status code, so Application Insights
/// records it as <c>success = false, resultCode = 0</c>. These are structurally expected and
/// have no diagnostic value; they are a normal side-effect of Blazor Server's server-driven
/// rendering model.
/// </para>
///
/// <para>
/// Successful hub invocations (circuit still connected, update delivered) are left untouched
/// so they remain visible in Application Insights for performance analysis.
/// </para>
///
/// <para>
/// Blazor also emits a <c>Route {template} -&gt; {component}</c> activity for every page view. It covers
/// only the route lookup (about 0.01 ms) and repeats the request that is already recorded. It is a separate
/// trace, so it is even created for crawler requests that the trace filter skips. Failed ones are kept, and
/// so are those with a circuit ID: navigating inside an open circuit sends no page request to repeat.
/// </para>
///
/// <para>
/// This processor clears <see cref="ActivityTraceFlags.Recorded"/> in <c>OnEnd</c> for these
/// activities, so the Azure Monitor <c>BatchExportProcessor</c> does not queue
/// them for export. Consistent with the approach in
/// <see cref="WebTelemetryFilters.SuppressIfClientError"/> for 404/405 HTTP responses.
/// </para>
/// </summary>
internal sealed class BlazorNoiseSuppressor : BaseProcessor<Activity>
{
    // All Blazor Server circuit hub invocations share this prefix in their display name.
    // Examples:
    //   Microsoft.AspNetCore.Components.Server.ComponentHub/UpdateRootComponents
    //   Microsoft.AspNetCore.Components.Server.ComponentHub/BeginInvokeDotNetFromJS
    private const string ComponentHubPrefix = "Microsoft.AspNetCore.Components.Server.ComponentHub";

    private const string ComponentsSourceName = "Microsoft.AspNetCore.Components";
    private const string RoutePrefix = "Route ";
    private const string CircuitIdTag = "aspnetcore.components.circuit.id";

    public override void OnEnd(Activity activity)
    {
        var failed = activity.Status == ActivityStatusCode.Error;
        var isFailedHubCall = failed
            && activity.DisplayName.StartsWith(ComponentHubPrefix, StringComparison.Ordinal);
        var isRouteOfPageRequest = !failed
            && activity.Source.Name == ComponentsSourceName
            && activity.DisplayName.StartsWith(RoutePrefix, StringComparison.Ordinal)
            && activity.GetTagItem(CircuitIdTag) is null;

        if (isFailedHubCall || isRouteOfPageRequest)
        {
            activity.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
        }
    }
}
