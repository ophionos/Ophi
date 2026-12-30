using FluentAssertions;
using Ophi.Worker.Handlers;

namespace Ophi.Infrastructure.Tests.Handlers;

public class ScrapeOutcomeWriterTests
{
    [Fact]
    public void BuildLogs_AnyOutcome_UseTimeOrderedIds()
    {
        var success = ScrapeOutcomeWriter.BuildSuccessLog(Guid.NewGuid(), Guid.NewGuid(), 1m, 10, "shop.example");
        var failure = ScrapeOutcomeWriter.BuildFailureLog(Guid.NewGuid(), Guid.NewGuid(), "timeout", 10, "shop.example");

        success.Id.Version.Should().Be(7);
        failure.Id.Version.Should().Be(7);
    }
}
