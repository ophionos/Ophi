using FluentAssertions;
using Ophi.Domain.Entities;
using Ophi.Domain.Enums;

namespace Ophi.Domain.Tests;

public class ProductUrlTests
{
    private static readonly DateTime Now = new(2026, 5, 17, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void RecordSuccessfulScrape_StoresPriceCurrencyAndClearsErrorState()
    {
        var url = new ProductUrl
        {
            Currency = "USD",
            FailureCount = 4,
            LastError = "previous failure",
            IsOutOfStock = true
        };

        url.RecordSuccessfulScrape(99.99m, "EUR", Now);

        url.CurrentPrice.Should().Be(99.99m);
        url.Currency.Should().Be("EUR");
        url.LastCheckedAt.Should().Be(Now);
        url.LastError.Should().BeNull();
        url.FailureCount.Should().Be(0);
        url.IsOutOfStock.Should().BeFalse();
    }

    [Fact]
    public void LastSucceededAt_MovesOnlyOnASuccessfulScrape()
    {
        // LastCheckedAt also moves on a failure, so it cannot say how old the price is.
        var url = new ProductUrl();
        url.RecordSuccessfulScrape(10m, "USD", Now);

        url.RecordFailure("HTTP 500", Now.AddHours(1), ScrapeErrorCategory.ServerError);
        url.RecordTransientFailure("429", Now.AddHours(2));
        url.MarkOutOfStock(Now.AddHours(3));

        url.LastSucceededAt.Should().Be(Now);
        url.LastCheckedAt.Should().Be(Now.AddHours(3));
    }

    [Fact]
    public void RecordSuccessfulScrape_KeepsExistingCurrencyWhenResultCurrencyIsNull()
    {
        var url = new ProductUrl { Currency = "GBP" };

        url.RecordSuccessfulScrape(50m, null, Now);

        url.Currency.Should().Be("GBP");
    }

    [Fact]
    public void RecordSuccessfulScrape_DoesNotTouchSuspiciousState()
    {
        // Suspicious state is managed separately so the handler's health-analyzer logic stays
        // authoritative. A successful scrape with a suspicious URL keeps the marks until the
        // caller decides whether to ClearSuspicious().
        var url = new ProductUrl
        {
            Status = ProductUrlStatus.Suspicious,
            SuspiciousCount = 2,
            SuspiciousReason = "redirected"
        };

        url.RecordSuccessfulScrape(10m, "USD", Now);

        url.Status.Should().Be(ProductUrlStatus.Suspicious);
        url.SuspiciousCount.Should().Be(2);
        url.SuspiciousReason.Should().Be("redirected");
    }

    [Fact]
    public void RecordFailure_IncrementsCountAndStoresError()
    {
        var url = new ProductUrl { FailureCount = 2 };

        url.RecordFailure("HTTP 500", Now);

        url.FailureCount.Should().Be(3);
        url.LastError.Should().Be("HTTP 500");
        url.LastCheckedAt.Should().Be(Now);
    }

    [Fact]
    public void RecordTransientFailure_DoesNotIncrementCount()
    {
        // Rate-limited errors are expected to recover; bumping FailureCount would drag the URL
        // toward auto-pause unfairly.
        var url = new ProductUrl { FailureCount = 2 };

        url.RecordTransientFailure("HTTP 429", Now);

        url.FailureCount.Should().Be(2);
        url.LastError.Should().Be("HTTP 429");
        url.LastCheckedAt.Should().Be(Now);
    }

    [Fact]
    public void RecordFailure_StoresTheErrorCategory()
    {
        var url = new ProductUrl();

        url.RecordFailure("Blocked by anti-bot protection", Now, ScrapeErrorCategory.AntiBot);

        url.LastErrorCategory.Should().Be(ScrapeErrorCategory.AntiBot);
    }

    [Fact]
    public void RecordFailure_WithoutACategory_StoresUnknown()
    {
        var url = new ProductUrl();

        url.RecordFailure("boom", Now);

        url.LastErrorCategory.Should().Be(ScrapeErrorCategory.Unknown);
    }

    [Fact]
    public void RecordTransientFailure_StoresRateLimited()
    {
        var url = new ProductUrl();

        url.RecordTransientFailure("Rate limited", Now);

        url.LastErrorCategory.Should().Be(ScrapeErrorCategory.RateLimited);
    }

    [Fact]
    public void LastErrorCategory_IsClearedWheneverTheErrorIs()
    {
        // The category describes LastError; it must never outlive it.
        static ProductUrl Failed()
        {
            var url = new ProductUrl { Status = ProductUrlStatus.Paused };
            url.RecordFailure("Blocked", Now, ScrapeErrorCategory.AntiBot);
            return url;
        }

        var scraped = Failed();
        scraped.RecordSuccessfulScrape(10m, "USD", Now);
        var outOfStock = Failed();
        outOfStock.MarkOutOfStock(Now);
        var resumed = Failed();
        resumed.Resume();

        scraped.LastErrorCategory.Should().BeNull();
        outOfStock.LastErrorCategory.Should().BeNull();
        resumed.LastErrorCategory.Should().BeNull();
    }

    [Fact]
    public void MarkOutOfStock_FromInStock_ReturnsTrueAndPreservesPrice()
    {
        var url = new ProductUrl
        {
            CurrentPrice = 25m,
            FailureCount = 1,
            LastError = "transient",
            IsOutOfStock = false
        };

        var wasInStock = url.MarkOutOfStock(Now);

        wasInStock.Should().BeTrue();
        url.IsOutOfStock.Should().BeTrue();
        url.CurrentPrice.Should().Be(25m); // Last-known price preserved
        url.FailureCount.Should().Be(0);
        url.LastError.Should().BeNull();
        url.LastCheckedAt.Should().Be(Now);
    }

    [Fact]
    public void MarkOutOfStock_AlreadyOutOfStock_ReturnsFalse()
    {
        // Transition signal — caller uses this to skip publishing a duplicate notification.
        var url = new ProductUrl { IsOutOfStock = true };

        var wasInStock = url.MarkOutOfStock(Now);

        wasInStock.Should().BeFalse();
    }

    [Fact]
    public void MarkOutOfStock_WithoutAPrice_AdoptsTheScrapedCurrency()
    {
        var url = new ProductUrl { Currency = "USD", CurrentPrice = null };

        url.MarkOutOfStock(Now, "EUR");

        url.Currency.Should().Be("EUR");
    }

    [Fact]
    public void MarkOutOfStock_WithAPrice_KeepsTheCurrencyOfThatPrice()
    {
        // The last-known price is preserved, so its denomination must be too: relabelling USD 25
        // as EUR 25 would feed a wrong amount into the next aggregate.
        var url = new ProductUrl { Currency = "USD", CurrentPrice = 25m };

        url.MarkOutOfStock(Now, "EUR");

        url.Currency.Should().Be("USD");
        url.CurrentPrice.Should().Be(25m);
    }

    [Fact]
    public void MarkSuspicious_OnPausedUrl_StaysPaused()
    {
        // Mirrors ClearSuspicious: only Resume() leaves Paused. A suspicious scrape of a paused URL
        // must not un-pause it by flipping Status to Suspicious.
        var url = new ProductUrl { Status = ProductUrlStatus.Paused, SuspiciousCount = 3 };

        url.MarkSuspicious("redirected");

        url.Status.Should().Be(ProductUrlStatus.Paused);
        url.SuspiciousCount.Should().Be(4);
    }

    [Fact]
    public void MarkSuspicious_IncrementsCountAndFlipsStatus()
    {
        var url = new ProductUrl { Status = ProductUrlStatus.Active, SuspiciousCount = 0 };

        url.MarkSuspicious("possible soft-404");

        url.SuspiciousCount.Should().Be(1);
        url.SuspiciousReason.Should().Be("possible soft-404");
        url.Status.Should().Be(ProductUrlStatus.Suspicious);
    }

    [Fact]
    public void MarkSuspicious_AccumulatesAcrossCalls()
    {
        var url = new ProductUrl { SuspiciousCount = 1, SuspiciousReason = "old reason" };

        url.MarkSuspicious("new reason");

        url.SuspiciousCount.Should().Be(2);
        url.SuspiciousReason.Should().Be("new reason");
    }

    [Fact]
    public void ClearSuspicious_ResetsStateOnActiveUrl()
    {
        var url = new ProductUrl
        {
            Status = ProductUrlStatus.Suspicious,
            SuspiciousCount = 2,
            SuspiciousReason = "reason"
        };

        url.ClearSuspicious();

        url.SuspiciousCount.Should().Be(0);
        url.SuspiciousReason.Should().BeNull();
        url.Status.Should().Be(ProductUrlStatus.Active);
    }

    [Fact]
    public void ClearSuspicious_OnPausedUrl_DoesNotResume()
    {
        // A paused URL stays paused even after a clean scrape — the user must resume explicitly.
        var url = new ProductUrl
        {
            Status = ProductUrlStatus.Paused,
            SuspiciousCount = 3,
            SuspiciousReason = "auto-paused"
        };

        url.ClearSuspicious();

        url.Status.Should().Be(ProductUrlStatus.Paused);
        url.SuspiciousCount.Should().Be(3); // Untouched
    }

    [Fact]
    public void Pause_SetsStatusPaused()
    {
        var url = new ProductUrl { Status = ProductUrlStatus.Active };

        url.Pause();

        url.Status.Should().Be(ProductUrlStatus.Paused);
    }

    [Fact]
    public void Resume_RestoresActiveAndClearsSuspicious()
    {
        var url = new ProductUrl
        {
            Status = ProductUrlStatus.Paused,
            SuspiciousCount = 3,
            SuspiciousReason = "auto-paused"
        };

        url.Resume();

        url.Status.Should().Be(ProductUrlStatus.Active);
        url.SuspiciousCount.Should().Be(0);
        url.SuspiciousReason.Should().BeNull();
    }

    [Fact]
    public void Resume_AlsoZeroesFailureCountAndLastError()
    {
        // User-initiated resume means "I think this is fixed" — the retry budget should reset,
        // otherwise a URL with FailureCount = N-1 trips the auto-pause threshold on its next bad
        // scrape, contradicting the resume intent.
        var url = new ProductUrl
        {
            Status = ProductUrlStatus.Paused,
            FailureCount = 4,
            LastError = "HTTP 500"
        };

        url.Resume();

        url.FailureCount.Should().Be(0);
        url.LastError.Should().BeNull();
    }

    [Fact]
    public void RequestImmediateRescrape_MarksDueAndResumes()
    {
        // The manual retry path: the URL must be due now (LastCheckedAt null so the dispatcher's
        // due query takes it) and active with a clean budget so a previously paused/errored
        // URL is picked up again.
        var url = new ProductUrl
        {
            Status = ProductUrlStatus.Paused,
            FailureCount = 3,
            LastError = "HTTP 500",
            LastCheckedAt = DateTime.UtcNow.AddMinutes(-1)
        };

        url.RequestImmediateRescrape();

        url.LastCheckedAt.Should().BeNull();
        url.Status.Should().Be(ProductUrlStatus.Active);
        url.FailureCount.Should().Be(0);
        url.LastError.Should().BeNull();
    }

    [Fact]
    public void RecordFailure_FirstFailure_SetsNoBackoff()
    {
        // One failure can be a blip; the normal check interval handles the next attempt.
        var url = new ProductUrl();

        url.RecordFailure("HTTP 500", Now);

        url.ConsecutiveFailures.Should().Be(1);
        url.BackoffUntil.Should().BeNull();
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 8)]
    [InlineData(5, 16)]
    [InlineData(6, 24)]
    [InlineData(20, 24)]
    public void RecordFailure_RepeatedFailures_DoublesBackoffUpToADay(int failures, int expectedHours)
    {
        var url = new ProductUrl();

        for (var i = 0; i < failures; i++)
            url.RecordFailure("HTTP 500", Now);

        url.BackoffUntil.Should().Be(Now.AddHours(expectedHours));
    }

    [Fact]
    public void RecordTransientFailure_RepeatedRateLimits_BacksOffWithoutSpendingFailureBudget()
    {
        // A 429 never counts toward auto-pause, so without its own backoff a rate-limited URL was
        // retried at the normal interval forever.
        var url = new ProductUrl();

        url.RecordTransientFailure("Rate limited", Now);
        url.RecordTransientFailure("Rate limited", Now);
        url.RecordTransientFailure("Rate limited", Now);

        url.FailureCount.Should().Be(0);
        url.ConsecutiveFailures.Should().Be(3);
        url.BackoffUntil.Should().Be(Now.AddHours(4));
    }

    public static TheoryData<string> StreakEnders => new() { "success", "outOfStock", "resume", "rescrape" };

    [Theory]
    [MemberData(nameof(StreakEnders))]
    public void EndingTheFailureStreak_ClearsBackoff(string streakEnder)
    {
        var url = new ProductUrl();
        url.RecordFailure("HTTP 500", Now);
        url.RecordFailure("HTTP 500", Now);

        switch (streakEnder)
        {
            case "success": url.RecordSuccessfulScrape(10m, "USD", Now); break;
            case "outOfStock": url.MarkOutOfStock(Now); break;
            case "resume": url.Resume(); break;
            case "rescrape": url.RequestImmediateRescrape(); break;
        }

        url.ConsecutiveFailures.Should().Be(0);
        url.BackoffUntil.Should().BeNull();
    }

    [Theory]
    [InlineData(ProductUrlStatus.Paused, null)]
    [InlineData(ProductUrlStatus.Active, 25)]
    public void Resume_ForgetsThePriceOnlyWhenItFrozeAtAPause(ProductUrlStatus status, int? expected)
    {
        var url = new ProductUrl { Status = status, CurrentPrice = 25m };

        url.Resume();

        url.CurrentPrice.Should().Be(expected);
    }
}
