using FluentAssertions;
using Ophi.Domain.Entities;

namespace Ophi.Domain.Tests;

public class WorkerHeartbeatTests
{
    private static readonly DateTime Started = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void StalledSince_WorkerRunning_IsNull()
    {
        var now = Started.AddHours(5);
        var beat = new WorkerHeartbeat { LastSeenAt = now.AddMinutes(-2), StaleAfter = now.AddMinutes(8) };
        WorkerHeartbeat.StalledSince(beat, Started, now).Should().BeNull();
    }

    [Fact]
    public void StalledSince_PastStaleAfter_IsTheLastCycle()
    {
        var now = Started.AddHours(5);
        var beat = new WorkerHeartbeat { LastSeenAt = now.AddMinutes(-11), StaleAfter = now.AddMinutes(-1) };
        WorkerHeartbeat.StalledSince(beat, Started, now).Should().Be(beat.LastSeenAt);
    }

    [Fact]
    public void StalledSince_NoWorkerEverRan_IsTheApiStart_AfterTheGrace()
    {
        WorkerHeartbeat.StalledSince(null, Started, Started.AddMinutes(4)).Should().BeNull();
        WorkerHeartbeat.StalledSince(null, Started, Started.AddMinutes(6)).Should().Be(Started);
    }

    [Fact]
    public void StalledSince_ServerJustCameBack_WaitsForTheFirstCycle()
    {
        var beat = new WorkerHeartbeat { LastSeenAt = Started.AddDays(-1), StaleAfter = Started.AddDays(-1) };
        WorkerHeartbeat.StalledSince(beat, Started, Started.AddMinutes(1)).Should().BeNull();
    }

    [Theory]
    [InlineData(1, 10)]
    [InlineData(30, 90)]
    public void StaleAfterFor_AllowsThreeCycles_AndAtLeastTenMinutes(int intervalMinutes, int expectedMinutes) =>
        WorkerHeartbeat.StaleAfterFor(Started, TimeSpan.FromMinutes(intervalMinutes)).Should().Be(Started.AddMinutes(expectedMinutes));
}
