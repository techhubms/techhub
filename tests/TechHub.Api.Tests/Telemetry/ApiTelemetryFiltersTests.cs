using System.Diagnostics;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using TechHub.Api.Telemetry;

namespace TechHub.Api.Tests.Telemetry;

/// <summary>
/// Tests for the API trace filter: calls made for page views the Web frontend does not record (crawlers) are dropped,
/// unless they fail.
/// </summary>
public class ApiTelemetryFiltersTests
{
    private const string NotRecorded = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-00";
    private const string Recorded = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    [Theory]
    [InlineData(NotRecorded, 200, false)]
    [InlineData(NotRecorded, 404, false)]
    [InlineData(NotRecorded, 500, true)]
    [InlineData(NotRecorded, 503, true)]
    [InlineData(Recorded, 200, true)]
    [InlineData(null, 200, true)]
    [InlineData("not-a-traceparent", 200, true)]
    public void SuppressIfCallerNotRecorded_CallerDecisionAndStatus_KeepsOrDropsTheTrace(string? traceParent, int statusCode, bool expectedKept)
    {
        // Arrange
        var context = new DefaultHttpContext();
        context.Request.Headers.TraceParent = traceParent;
        context.Response.StatusCode = statusCode;
        using var activity = new Activity("GET /api/sections") { ActivityTraceFlags = ActivityTraceFlags.Recorded };

        // Act
        ApiTelemetryFilters.SuppressIfCallerNotRecorded(activity, context.Response);

        // Assert
        activity.ActivityTraceFlags.HasFlag(ActivityTraceFlags.Recorded).Should().Be(expectedKept);
    }

    [Fact]
    public void SuppressIfCallerNotRecorded_FailedAfterHeadersWereSent_KeepsTheTrace()
    {
        // Arrange
        var context = new DefaultHttpContext();
        context.Request.Headers.TraceParent = NotRecorded;
        context.Response.StatusCode = StatusCodes.Status200OK;
        using var activity = new Activity("GET /api/sections") { ActivityTraceFlags = ActivityTraceFlags.Recorded };
        activity.SetStatus(ActivityStatusCode.Error);

        // Act
        ApiTelemetryFilters.SuppressIfCallerNotRecorded(activity, context.Response);

        // Assert
        activity.ActivityTraceFlags.HasFlag(ActivityTraceFlags.Recorded).Should().BeTrue();
    }
}
