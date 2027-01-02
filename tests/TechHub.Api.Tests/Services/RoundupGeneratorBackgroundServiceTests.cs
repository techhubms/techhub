using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using TechHub.Api.Services;
using TechHub.Core.Configuration;
using TechHub.Core.Interfaces;
using TechHub.Core.Models.ContentProcessing;

namespace TechHub.Api.Tests.Services;

/// <summary>
/// Unit tests for <see cref="RoundupGeneratorBackgroundService"/>.
/// Validates the scheduling logic that computes the delay until the next Monday run.
/// </summary>
public class RoundupGeneratorBackgroundServiceTests
{
    private static RoundupGeneratorBackgroundService CreateSut(int runHourUtc = 8) =>
        new(
            Mock.Of<IServiceProvider>(),
            Options.Create(new RoundupGeneratorOptions { RunHourUtc = runHourUtc }),
            new StartupStateService(),
            TimeProvider.System,
            NullLogger<RoundupGeneratorBackgroundService>.Instance);

    [Theory]
    [InlineData("2025-01-05T23:30:00Z", "2024-12-30", "2025-01-05", false)]
    [InlineData("2025-07-06T22:30:00Z", "2025-06-30", "2025-07-06", false)]
    [InlineData("2025-07-06T21:30:00Z", "2025-06-23", "2025-06-29", false)]
    [InlineData("2025-01-05T23:30:00Z", "2024-12-09", "2024-12-15", true)]
    public async Task ManualRun_SelectsPreviousBrusselsWeek_UnlessRegenerating(
        string utcNow, string expectedStart, string expectedEnd, bool regenerate)
    {
        // Arrange
        var clock = new Mock<TimeProvider>();
        clock.Setup(c => c.GetUtcNow()).Returns(DateTimeOffset.Parse(utcNow, System.Globalization.CultureInfo.InvariantCulture));
        var startup = new StartupStateService();
        startup.MarkStartupCompleted();
        var jobs = new Mock<IContentProcessingJobRepository>();
        jobs.Setup(r => r.CreateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1L);
        var generated = new TaskCompletionSource<(DateOnly Start, DateOnly End)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var generator = new Mock<IRoundupGeneratorService>();
        generator.Setup(g => g.GenerateAsync(It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<IProgress<string>?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
            .Returns((DateOnly start, DateOnly end, IProgress<string>? _, long? _, CancellationToken _) =>
            {
                generated.TrySetResult((start, end));
                return Task.FromResult(RoundupGenerationOutcome.NoArticles);
            });
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock.Object);
        services.AddSingleton(startup);
        services.AddSingleton(Options.Create(new RoundupGeneratorOptions { Enabled = false }));
        services.AddSingleton<Microsoft.Extensions.Logging.ILogger<RoundupGeneratorBackgroundService>>(NullLogger<RoundupGeneratorBackgroundService>.Instance);
        services.AddScoped(_ => jobs.Object);
        services.AddScoped(_ => generator.Object);
        using var provider = services.BuildServiceProvider();
        using var sut = ActivatorUtilities.CreateInstance<RoundupGeneratorBackgroundService>(provider);
        var startDate = DateOnly.Parse(expectedStart, System.Globalization.CultureInfo.InvariantCulture);
        var endDate = DateOnly.Parse(expectedEnd, System.Globalization.CultureInfo.InvariantCulture);

        // Act
        await sut.StartAsync(CancellationToken.None);
        if (regenerate)
        {
            sut.TriggerRegenerateRun(startDate, endDate);
        }
        else
        {
            sut.TriggerImmediateRun();
        }

        var actual = await generated.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await sut.StopAsync(CancellationToken.None);

        // Assert
        actual.Should().Be((startDate, endDate));
    }

    // ── ComputeDelayUntilNextRun ──────────────────────────────────────────────

    [Fact]
    public void ComputeDelayUntilNextRun_OnMondayBeforeRunHour_ReturnsDelayUntilSameDay()
    {
        // Arrange — Monday at 6:00 AM UTC, run hour is 8:00 AM
        var nowUtc = new DateTime(2025, 3, 24, 6, 0, 0, DateTimeKind.Utc); // Monday

        var sut = CreateSut(runHourUtc: 8);

        // Act
        var delay = sut.ComputeDelayUntilNextRun(nowUtc);

        // Assert — should fire in 2 hours (same day)
        delay.Should().BeCloseTo(TimeSpan.FromHours(2), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void ComputeDelayUntilNextRun_OnMondayAfterRunHour_ReturnsDelayUntilNextMonday()
    {
        // Arrange — Monday at 10:00 AM UTC, run hour already passed
        var nowUtc = new DateTime(2025, 3, 24, 10, 0, 0, DateTimeKind.Utc); // Monday

        var sut = CreateSut(runHourUtc: 8);

        // Act
        var delay = sut.ComputeDelayUntilNextRun(nowUtc);

        // Assert — should be approximately 7 days - 2 hours = 166 hours
        delay.Should().BeCloseTo(TimeSpan.FromHours(166), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void ComputeDelayUntilNextRun_OnTuesday_ReturnsDelayUntilNextMonday()
    {
        // Arrange — Tuesday at 12:00 PM UTC
        var nowUtc = new DateTime(2025, 3, 25, 12, 0, 0, DateTimeKind.Utc); // Tuesday

        var sut = CreateSut(runHourUtc: 8);

        // Act
        var delay = sut.ComputeDelayUntilNextRun(nowUtc);

        // Assert — 6 days minus 4 hours = 140 hours
        delay.Should().BeCloseTo(TimeSpan.FromHours(140), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void ComputeDelayUntilNextRun_OnSunday_ReturnsDelayUntilTomorrow()
    {
        // Arrange — Sunday at 6:00 AM UTC
        var nowUtc = new DateTime(2025, 3, 30, 6, 0, 0, DateTimeKind.Utc); // Sunday

        var sut = CreateSut(runHourUtc: 8);

        // Act
        var delay = sut.ComputeDelayUntilNextRun(nowUtc);

        // Assert — 1 day + 2 hours = 26 hours
        delay.Should().BeCloseTo(TimeSpan.FromHours(26), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void ComputeDelayUntilNextRun_NeverReturnsNegativeDelay()
    {
        // Arrange — even if something is slightly off, delay should be >= 0
        var nowUtc = new DateTime(2025, 3, 24, 8, 0, 0, DateTimeKind.Utc); // Monday exactly at run time

        var sut = CreateSut(runHourUtc: 8);

        // Act
        var delay = sut.ComputeDelayUntilNextRun(nowUtc);

        // Assert — no negative delays
        delay.Should().BeGreaterThanOrEqualTo(TimeSpan.Zero);
    }

    [Fact]
    public void ComputeDelayUntilNextRun_RespectsConfiguredRunHour()
    {
        // Arrange — Monday at midnight UTC, run hour is 6
        var nowUtc = new DateTime(2025, 3, 24, 0, 0, 0, DateTimeKind.Utc); // Monday midnight

        var sut = CreateSut(runHourUtc: 6);

        // Act
        var delay = sut.ComputeDelayUntilNextRun(nowUtc);

        // Assert — should be 6 hours
        delay.Should().BeCloseTo(TimeSpan.FromHours(6), TimeSpan.FromSeconds(1));
    }
}
