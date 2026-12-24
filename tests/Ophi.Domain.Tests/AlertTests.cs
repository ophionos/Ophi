using FluentAssertions;
using Ophi.Domain.Entities;
using Ophi.Domain.Enums;

namespace Ophi.Domain.Tests;

public class AlertTests
{
    [Fact]
    public void Trigger_SetsLastTriggeredAtAndIncrementsTriggerCount()
    {
        var alert = new Alert { TargetPrice = 50m, Condition = AlertCondition.Below };
        var now = new DateTime(2026, 5, 17, 10, 0, 0, DateTimeKind.Utc);

        alert.Trigger(now);

        alert.LastTriggeredAt.Should().Be(now);
        alert.TriggerCount.Should().Be(1);
    }

    [Fact]
    public void Trigger_OnAlreadyTriggeredAlert_KeepsCountMonotonic()
    {
        var alert = new Alert { TargetPrice = 50m, TriggerCount = 5, LastTriggeredAt = DateTime.UtcNow.AddDays(-1) };
        var now = DateTime.UtcNow;

        alert.Trigger(now);

        alert.TriggerCount.Should().Be(6);
        alert.LastTriggeredAt.Should().Be(now);
    }

    [Fact]
    public void ClaimFiring_StampsLastTriggeredAtWithoutCounting()
    {
        // The checker's claim (xmin race) and the delivered count are two steps: the count moves only
        // once SendAlertNotificationHandler commits the notification, via Trigger().
        var alert = new Alert { TargetPrice = 50m, TriggerCount = 2 };
        var now = new DateTime(2026, 5, 17, 10, 0, 0, DateTimeKind.Utc);

        alert.ClaimFiring(now, 45m);

        alert.LastTriggeredAt.Should().Be(now);
        alert.TriggerCount.Should().Be(2);
    }

    [Fact]
    public void IsInCooldown_WithNoPriorTrigger_ReturnsFalse()
    {
        var alert = new Alert { TargetPrice = 50m };

        alert.IsInCooldown(TimeSpan.FromHours(1), DateTime.UtcNow).Should().BeFalse();
    }

    [Fact]
    public void IsInCooldown_WithinWindow_ReturnsTrue()
    {
        var now = new DateTime(2026, 5, 17, 10, 0, 0, DateTimeKind.Utc);
        var alert = new Alert { TargetPrice = 50m, LastTriggeredAt = now.AddMinutes(-30) };

        alert.IsInCooldown(TimeSpan.FromHours(1), now).Should().BeTrue();
    }

    [Fact]
    public void IsInCooldown_BeyondWindow_ReturnsFalse()
    {
        var now = new DateTime(2026, 5, 17, 10, 0, 0, DateTimeKind.Utc);
        var alert = new Alert { TargetPrice = 50m, LastTriggeredAt = now.AddHours(-2) };

        alert.IsInCooldown(TimeSpan.FromHours(1), now).Should().BeFalse();
    }

    [Fact]
    public void IsInCooldown_AtExactWindow_ReturnsFalse()
    {
        // The cooldown comparison is strict-less-than: at the boundary, the alert is past cooldown.
        var now = new DateTime(2026, 5, 17, 10, 0, 0, DateTimeKind.Utc);
        var alert = new Alert { TargetPrice = 50m, LastTriggeredAt = now.AddHours(-1) };

        alert.IsInCooldown(TimeSpan.FromHours(1), now).Should().BeFalse();
    }

    [Theory]
    [InlineData(45, true)]    // at-or-below target → fires
    [InlineData(50, true)]    // exact target → fires
    [InlineData(51, false)]   // above target → no fire
    public void ShouldTrigger_BelowCondition(decimal currentPrice, bool expected)
    {
        var alert = new Alert { TargetPrice = 50m, Currency = "USD", Condition = AlertCondition.Below };

        alert.ShouldTrigger(currentPrice, "USD").Should().Be(expected);
    }

    [Theory]
    [InlineData(75, false)]   // below target → no fire
    [InlineData(80, true)]    // exact target → fires
    [InlineData(90, true)]    // above target → fires
    public void ShouldTrigger_AboveCondition(decimal currentPrice, bool expected)
    {
        var alert = new Alert { TargetPrice = 80m, Currency = "USD", Condition = AlertCondition.Above };

        alert.ShouldTrigger(currentPrice, "USD").Should().Be(expected);
    }

    private static Alert PercentDrop(decimal target = 20m, decimal reference = 0, bool active = true) => new()
    {
        TargetPrice = target, ReferencePrice = reference, Currency = "USD", Condition = AlertCondition.PercentDrop, IsActive = active
    };

    private static bool Check(Alert alert, decimal price, decimal? old = null, string currency = "USD", string? oldCurrency = "USD")
    {
        alert.TrackReference(price, currency, old, oldCurrency);
        return alert.ShouldTrigger(price, currency);
    }

    [Theory]
    [InlineData(100, 80, true)]    // 20% drop hits the 20% target
    [InlineData(100, 70, true)]    // 30% drop exceeds the 20% target
    [InlineData(100, 90, false)]   // 10% drop doesn't reach the 20% target
    public void PercentDrop_OneDrop_FiresAtTheTarget(decimal oldPrice, decimal currentPrice, bool expected)
    {
        Check(PercentDrop(), currentPrice, oldPrice).Should().Be(expected);
        Check(PercentDrop(reference: oldPrice), currentPrice).Should().Be(expected);
    }

    [Fact]
    public void PercentDrop_ManySmallDrops_FireOnceTheyAddUp()
    {
        var alert = PercentDrop(reference: 100m);

        Check(alert, 92m, 100m).Should().BeFalse();
        Check(alert, 85m, 92m).Should().BeFalse();
        Check(alert, 80m, 85m).Should().BeTrue();
    }

    [Fact]
    public void PercentDrop_AfterARise_IsMeasuredFromTheHighestPrice()
    {
        var alert = PercentDrop(reference: 100m);

        Check(alert, 200m, 100m).Should().BeFalse();
        Check(alert, 170m, 200m).Should().BeFalse();
        Check(alert, 160m, 170m).Should().BeTrue();
    }

    [Fact]
    public void PercentDrop_AfterFiring_NeedsAnotherFullDrop()
    {
        var alert = PercentDrop(reference: 100m);
        Check(alert, 80m, 100m).Should().BeTrue();
        alert.ClaimFiring(DateTime.UtcNow, 80m);

        Check(alert, 80m, 80m).Should().BeFalse();
        Check(alert, 70m, 80m).Should().BeFalse();
        Check(alert, 64m, 70m).Should().BeTrue();
    }

    [Fact]
    public void PercentDrop_WithNoEarlierPrice_StartsFromTheFirstOne()
    {
        var alert = PercentDrop();

        alert.ShouldTrigger(80m, "USD").Should().BeFalse("nothing to compare with, and no division by zero");
        Check(alert, 80m).Should().BeFalse();
        alert.ReferencePrice.Should().Be(80m);
    }

    [Fact]
    public void PercentDrop_WhenTheProductChangesCurrency_StartsAgain()
    {
        var alert = PercentDrop(reference: 100m);

        // USD 100 to EUR 75 is arithmetic on two denominations, not a 25% drop.
        Check(alert, 75m, 100m, "EUR", "USD").Should().BeFalse();
        alert.ReferencePrice.Should().Be(75m);
        alert.Currency.Should().Be("EUR");
        Check(alert, 60m, 75m, "EUR", "EUR").Should().BeTrue();
    }

    [Fact]
    public void PercentDrop_WithUnknownOldCurrency_AssumesUnchanged() =>
        // Only messages queued before the field existed.
        Check(PercentDrop(), 80m, 100m, oldCurrency: null).Should().BeTrue();

    [Fact]
    public void PercentDrop_Resumed_IsMeasuredAnew()
    {
        var alert = PercentDrop(reference: 100m);
        alert.Resume();
        alert.ReferencePrice.Should().Be(100m, "it was not paused");

        alert.Pause();
        alert.Resume();

        Check(alert, 70m, 70m).Should().BeFalse("the price fell while the alert was paused");
        Check(alert, 56m, 70m).Should().BeTrue();
    }

    [Fact]
    public void TrackReference_OnAPriceTarget_ChangesNothing()
    {
        var alert = new Alert { TargetPrice = 50m, ReferencePrice = 60m, Currency = "USD", Condition = AlertCondition.Below };

        alert.TrackReference(90m, "EUR", 100m, "EUR").Should().BeFalse();
        alert.Resume();
        alert.ClaimFiring(DateTime.UtcNow, 90m);

        alert.ReferencePrice.Should().Be(60m);
        alert.Currency.Should().Be("USD");
    }

    [Fact]
    public void ShouldTrigger_InactiveAlert_NeverFires()
    {
        var alert = new Alert { TargetPrice = 50m, Currency = "USD", Condition = AlertCondition.Below, IsActive = false };

        alert.ShouldTrigger(40m, "USD").Should().BeFalse();
    }

    // ---- Currency guard -------------------------------------------------------------------
    // A price is a number *and* a denomination. Comparing the raw decimals across currencies is
    // meaningless, so an alert whose currency no longer matches the product's goes dormant rather
    // than firing on a number that happens to clear the threshold.

    [Theory]
    [InlineData(AlertCondition.Below, 75)]   // EUR 75 numerically clears a USD 80 "below" target
    [InlineData(AlertCondition.Above, 95)]   // EUR 95 numerically clears a USD 80 "above" target
    public void ShouldTrigger_WhenProductCurrencyDiffersFromAlert_DoesNotFire(
        AlertCondition condition, decimal currentPrice)
    {
        // The non-US-egress repro: a USD product re-anchors to EUR after a scrape, and the
        // re-denominated number clears the threshold that was set in USD.
        var alert = new Alert { TargetPrice = 80m, Currency = "USD", Condition = condition };

        alert.ShouldTrigger(currentPrice, "EUR").Should().BeFalse(
            "the target was set in USD and cannot be compared against a EUR price");
    }

    [Fact]
    public void ShouldTrigger_CurrencyComparisonIsCaseInsensitive()
    {
        // Scrapers and store overrides are not consistent about casing; "usd" and "USD" are the
        // same denomination and must not read as a mismatch.
        var alert = new Alert { TargetPrice = 80m, Currency = "USD", Condition = AlertCondition.Below };

        alert.ShouldTrigger(75m, "usd").Should().BeTrue();
    }

    [Fact]
    public void HasCurrencyMismatch_ReflectsWhetherTheAlertCanStillBeEvaluated()
    {
        var alert = new Alert { TargetPrice = 80m, Currency = "USD", Condition = AlertCondition.Below };

        alert.HasCurrencyMismatch("EUR").Should().BeTrue();
        alert.HasCurrencyMismatch("usd").Should().BeFalse();
    }

    [Fact]
    public void HasCurrencyMismatch_ForPercentDrop_IsAlwaysFalse()
    {
        // A percent-drop target is a percentage, not an amount — it stays meaningful whatever the
        // product is denominated in, so such an alert never goes dormant on a re-anchor.
        var alert = new Alert { TargetPrice = 20m, Currency = "USD", Condition = AlertCondition.PercentDrop };

        alert.HasCurrencyMismatch("EUR").Should().BeFalse();
    }

    [Fact]
    public void Redenominate_AdoptsTheNewCurrencyAndTarget_AndWakesTheAlert()
    {
        var alert = new Alert { TargetPrice = 80m, Currency = "USD", Condition = AlertCondition.Below };

        alert.Redenominate(75m, "EUR");

        alert.Currency.Should().Be("EUR");
        alert.TargetPrice.Should().Be(75m);
        alert.HasCurrencyMismatch("EUR").Should().BeFalse("re-denominating is what ends dormancy");
        alert.ShouldTrigger(70m, "EUR").Should().BeTrue("the alert evaluates against the new target");
    }

    [Fact]
    public void Redenominate_DoesNotCarryTheOldTargetForward()
    {
        // The whole point: 80 USD is not 80 EUR. Re-stamping the currency while keeping the number
        // would convert the alert into a target the user never chose — the silent re-denomination
        // that the dormancy rule exists to prevent.
        var alert = new Alert { TargetPrice = 80m, Currency = "USD", Condition = AlertCondition.Below };

        alert.Redenominate(69m, "EUR");

        alert.TargetPrice.Should().NotBe(80m);
        alert.TargetPrice.Should().Be(69m);
    }

    [Fact]
    public void Redenominate_LeavesTriggerHistoryIntact()
    {
        // The trigger log is a record of what happened, not state describing the current target.
        // Re-denominating changes what the alert watches for; it does not un-fire past alerts.
        var firedAt = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var alert = new Alert { TargetPrice = 80m, Currency = "USD", Condition = AlertCondition.Below };
        alert.Trigger(firedAt);

        alert.Redenominate(69m, "EUR");

        alert.LastTriggeredAt.Should().Be(firedAt);
        alert.TriggerCount.Should().Be(1);
    }

    [Fact]
    public void Redenominate_ToTheCurrencyItAlreadyUses_Throws()
    {
        // Re-denominating a live alert is just editing its target, which is a different feature.
        // Refusing here keeps this action narrow rather than a back-door UpdateAlert.
        var alert = new Alert { TargetPrice = 80m, Currency = "USD", Condition = AlertCondition.Below };

        var act = () => alert.Redenominate(75m, "usd");

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Redenominate_APercentDropAlert_Throws()
    {
        // A percent-drop target is a percentage and never goes dormant, so there is nothing here to
        // recover — and re-stamping its currency would imply its target had a denomination.
        var alert = new Alert { TargetPrice = 20m, Currency = "USD", Condition = AlertCondition.PercentDrop };

        var act = () => alert.Redenominate(15m, "EUR");

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Pause_OnActiveAlert_MakesItInactive()
    {
        var alert = new Alert { TargetPrice = 50m, IsActive = true };

        alert.Pause();

        alert.IsActive.Should().BeFalse();
    }

    [Fact]
    public void Resume_OnPausedAlert_MakesItActive()
    {
        var alert = new Alert { TargetPrice = 50m, IsActive = false };

        alert.Resume();

        alert.IsActive.Should().BeTrue();
    }

    [Fact]
    public void PauseAndResume_LeaveTriggerHistoryUntouched()
    {
        // Pausing is not a reset: the history is what tells the user the alert has worked before.
        var firedAt = new DateTime(2026, 5, 17, 10, 0, 0, DateTimeKind.Utc);
        var alert = new Alert { TargetPrice = 50m, LastTriggeredAt = firedAt, TriggerCount = 3 };

        alert.Pause();
        alert.Resume();

        alert.LastTriggeredAt.Should().Be(firedAt);
        alert.TriggerCount.Should().Be(3);
    }
}
