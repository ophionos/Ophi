using Ophi.Domain.Enums;

namespace Ophi.Domain.Entities;

public class Alert : BaseEntity
{
    // State changes only through the methods below; the init accessors serve construction (and test
    // arrange) only. EF Core maps each property through its _camelCase backing field by convention.
    private decimal _targetPrice;
    private decimal _referencePrice;
    private string _currency = "USD";
    private bool _currencyIsAssumed;
    private bool _isActive = true;
    private DateTime? _lastTriggeredAt;
    private int _triggerCount;

    /// <summary>
    /// Fixed for the life of the alert except through <see cref="Redenominate"/>.
    /// </summary>
    public decimal TargetPrice { get => _targetPrice; init => _targetPrice = value; }

    /// <summary>
    /// What an <see cref="AlertCondition.PercentDrop"/> measures its drop from: the highest price seen, in
    /// <see cref="Currency"/>, since the alert was set, resumed or last fired. 0 means not known yet.
    /// Kept by <see cref="TrackReference"/>. The other conditions do not read it.
    /// </summary>
    public decimal ReferencePrice { get => _referencePrice; init => _referencePrice = value; }

    /// <summary>
    /// Denomination of <see cref="TargetPrice"/>, stamped from the product's currency when the
    /// alert is created. A price is a number *and* a denomination: without this, a USD 80 target
    /// silently starts being compared against EUR prices the moment a product re-anchors to
    /// another currency (see <see cref="Services.ProductPriceAggregator"/>), and fires on a
    /// number that never meant what the user asked for.
    /// For <see cref="AlertCondition.PercentDrop"/>, whose target is a percentage, it is the denomination of
    /// <see cref="ReferencePrice"/> and follows the product. Otherwise it changes only through <see cref="Redenominate"/>, together with <see cref="TargetPrice"/>, or
    /// through <see cref="AdoptCurrency"/> while <see cref="CurrencyIsAssumed"/>.
    /// </summary>
    public string Currency { get => _currency; init => _currency = value; }

    /// <summary>
    /// The product had no price when the target was set, so nobody chose <see cref="Currency"/>; it is
    /// only the product's default until the first price arrives.
    /// </summary>
    public bool CurrencyIsAssumed { get => _currencyIsAssumed; init => _currencyIsAssumed = value; }

    public AlertCondition Condition { get; init; }

    /// <summary>
    /// The alert follows the lowest price of the URLs that are in stock, not the headline price, which
    /// keeps the last price of a sold-out URL. With none in stock it waits.
    /// </summary>
    public bool InStockOnly { get; init; }
    public bool IsActive { get => _isActive; init => _isActive = value; }
    public DateTime? LastTriggeredAt { get => _lastTriggeredAt; init => _lastTriggeredAt = value; }
    public int TriggerCount { get => _triggerCount; init => _triggerCount = value; }

    // Foreign keys
    public Guid ProductId { get; init; }
    public Guid UserId { get; init; }

    // Navigation properties
    public Product Product { get; init; } = null!;
    public User User { get; init; } = null!;

    /// <summary>
    /// Records that the alert has fired at <paramref name="now"/>: stamps <see cref="LastTriggeredAt"/>
    /// and increments <see cref="TriggerCount"/>. Caller persists via the DbContext.
    /// </summary>
    public void Trigger(DateTime now)
    {
        _lastTriggeredAt = now;
        _triggerCount++;
    }

    /// <summary>
    /// The alert checker's claim on a firing: stamps <see cref="LastTriggeredAt"/> only. Saving it is
    /// the xmin race that decides which worker emits the event (see <c>CheckAlertsHandler</c>);
    /// <see cref="TriggerCount"/> moves later, through <see cref="Trigger"/>, once the notification
    /// commits. The next percentage drop is measured from <paramref name="currentPrice"/>, the price it
    /// fires at. Caller persists.
    /// </summary>
    public void ClaimFiring(DateTime now, decimal currentPrice)
    {
        _lastTriggeredAt = now;
        if (Condition == AlertCondition.PercentDrop) _referencePrice = currentPrice;
    }

    /// <summary>
    /// Raises <see cref="ReferencePrice"/> to <paramref name="currentPrice"/>, or starts it again when the
    /// product is now priced in another currency. Does nothing unless the alert is a
    /// <see cref="AlertCondition.PercentDrop"/>. Returns whether anything changed; caller persists.
    /// </summary>
    /// <param name="oldPrice">
    /// The price before the current one, so that a drop on the first check after the alert was set or resumed
    /// counts. Null when unknown, or when the alert may have fired since that price.
    /// </param>
    /// <param name="oldCurrency">
    /// Denomination of <paramref name="oldPrice"/>. Null means unknown, and is treated as unchanged.
    /// </param>
    public bool TrackReference(decimal currentPrice, string currentCurrency, decimal? oldPrice, string? oldCurrency)
    {
        if (Condition != AlertCondition.PercentDrop) return false;

        bool IsCurrent(string currency) => string.Equals(currency, currentCurrency, StringComparison.OrdinalIgnoreCase);

        var reference = currentPrice;
        if (oldPrice is { } old && (oldCurrency is null || IsCurrent(oldCurrency)))
            reference = Math.Max(reference, old);
        if (IsCurrent(_currency))
            reference = Math.Max(reference, _referencePrice);
        else
            _currency = currentCurrency;

        if (reference == _referencePrice) return false;
        _referencePrice = reference;
        return true;
    }

    /// <summary>
    /// <see cref="ReferencePrice"/> for display, or null when there is none to show in the product's currency.
    /// Static for the same reason as <see cref="IsCurrencyMismatch"/>.
    /// </summary>
    public static decimal? ShownReference(
        AlertCondition condition, decimal referencePrice, string alertCurrency, string productCurrency) =>
        condition == AlertCondition.PercentDrop && referencePrice > 0 &&
        string.Equals(alertCurrency, productCurrency, StringComparison.OrdinalIgnoreCase)
            ? referencePrice : null;

    /// <summary>
    /// Stops the alert firing without deleting it. Trigger history is kept. Caller persists.
    /// </summary>
    public void Pause() => _isActive = false;

    /// <summary>
    /// Lets a paused alert fire again. The per-user active-alert cap is the caller's to enforce —
    /// it needs a count this entity cannot see. A percentage drop is measured anew, because prices were not
    /// followed while it was paused. Caller persists.
    /// </summary>
    public void Resume()
    {
        if (!_isActive && Condition == AlertCondition.PercentDrop) _referencePrice = 0;
        _isActive = true;
    }

    /// <summary>
    /// Returns true when the alert last fired within the cooldown window and should not re-fire.
    /// Alerts that have never fired are never in cooldown.
    /// </summary>
    public bool IsInCooldown(TimeSpan cooldown, DateTime now) =>
        LastTriggeredAt.HasValue && now - LastTriggeredAt.Value < cooldown;

    /// <summary>
    /// True when this alert's <see cref="TargetPrice"/> can no longer be meaningfully compared
    /// against the product, because the product is now denominated in a different currency.
    /// Such an alert is dormant: it will not fire until the currencies agree again.
    /// Always false for <see cref="AlertCondition.PercentDrop"/>, whose target is a percentage and
    /// therefore survives a re-denomination unchanged.
    /// </summary>
    public bool HasCurrencyMismatch(string productCurrency) =>
        IsCurrencyMismatch(Currency, Condition, productCurrency);

    /// <summary>
    /// Moves a dormant alert onto <paramref name="productCurrency"/> with a new target, ending its
    /// dormancy. This is the only way a chosen denomination changes.
    /// <para>
    /// <paramref name="newTargetPrice"/> is required rather than optional because the existing
    /// target cannot be carried over: it is an amount in the old currency, and reusing the number
    /// under a new denomination is exactly the silent re-denomination
    /// <see cref="HasCurrencyMismatch"/> exists to catch. Converting it automatically is not an
    /// option either — that would need an FX rate, and a target is a decision the user made, not a
    /// quantity to be translated.
    /// </para>
    /// Trigger history is left intact: it records what already happened and is not state about the
    /// current target.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the alert is not dormant against <paramref name="productCurrency"/> — either
    /// because it already uses that currency, or because it is a
    /// <see cref="AlertCondition.PercentDrop"/>, which never goes dormant. Changing a live alert's
    /// target is a different operation than recovering a dormant one.
    /// </exception>
    public void Redenominate(decimal newTargetPrice, string productCurrency)
    {
        if (!HasCurrencyMismatch(productCurrency))
        {
            throw new InvalidOperationException(
                $"Alert is not dormant against {productCurrency}; there is nothing to re-denominate.");
        }

        _targetPrice = newTargetPrice;
        _currency = productCurrency;
        _currencyIsAssumed = false;
    }

    /// <summary>
    /// Takes the currency the store turned out to use, if nobody chose the alert's own. It stays open to
    /// change until the product is <paramref name="priced"/>. Returns whether anything changed.
    /// </summary>
    public bool AdoptCurrency(string productCurrency, bool priced)
    {
        if (!_currencyIsAssumed) return false;

        var changed = priced || _currency != productCurrency;
        _currency = productCurrency;
        _currencyIsAssumed = !priced;
        return changed;
    }

    /// <summary>
    /// The dormancy rule itself, callable without an <see cref="Alert"/> instance so read paths that
    /// project columns straight out of EF can apply it without materializing entities — one
    /// definition of "dormant" rather than a re-implementation per query.
    /// </summary>
    public static bool IsCurrencyMismatch(
        string alertCurrency, AlertCondition condition, string productCurrency) =>
        condition != AlertCondition.PercentDrop &&
        !string.Equals(alertCurrency, productCurrency, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Evaluates whether the alert should fire.
    /// <para>
    /// <paramref name="currentCurrency"/> is required rather than optional on purpose: every
    /// comparison here is between raw decimals, which is only valid within one denomination. An
    /// optional currency would let a call site silently opt out of the check and reintroduce the
    /// bug this guards, so the compiler forces each caller to say what the number is denominated in.
    /// </para>
    /// Returns false when the alert is inactive, when the currencies are incomparable, or when a percentage
    /// drop has no reference price yet. Call <see cref="TrackReference"/> first.
    /// </summary>
    /// <param name="currentPrice">The product's current headline price.</param>
    /// <param name="currentCurrency">Denomination of <paramref name="currentPrice"/>.</param>
    public bool ShouldTrigger(decimal currentPrice, string currentCurrency)
    {
        if (!IsActive) return false;

        // Below/Above compare an amount against an amount, so they need the denominations to agree.
        // PercentDrop is exempt here: its target is a percentage, and its reference is checked below.
        if (HasCurrencyMismatch(currentCurrency)) return false;

        return Condition switch
        {
            AlertCondition.Below => currentPrice <= TargetPrice,
            AlertCondition.Above => currentPrice >= TargetPrice,
            AlertCondition.PercentDrop =>
                ShownReference(Condition, ReferencePrice, Currency, currentCurrency) is { } reference &&
                (reference - currentPrice) / reference * 100 >= TargetPrice,
            _ => false
        };
    }
}
