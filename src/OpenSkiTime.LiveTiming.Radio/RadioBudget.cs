namespace OpenSkiTime.LiveTiming.Radio;

public enum RadioMode { Full, Lean, TemplatesOnly, Exhausted }

/// <summary>
/// Spending limit with a hard stop. Every billable call is checked against its estimated cost before it is made and charged
/// with the provider-reported usage (or counted characters and estimated tokens) afterwards. Spend can exceed the limit
/// only by the estimation error of the last call.
/// </summary>
public sealed class RadioBudget(decimal limit, decimal spent)
{
    private readonly Lock _gate = new();
    private decimal _spent = spent;
    public decimal Limit { get; } = limit;
    public decimal Spent { get { lock (_gate) { return _spent; } } }
    public decimal Remaining => Math.Max(0m, Limit - Spent);
    public bool CanAfford(decimal estimate) => Spent + estimate <= Limit;
    public void Charge(decimal amount) { if (amount > 0m) { lock (_gate) { _spent += amount; } } }
    /// <summary>Replaces a reservation made with <see cref="Charge"/> by the provider-reported (or counted) cost.</summary>
    public void Settle(decimal reserved, decimal actual) { lock (_gate) { _spent += Math.Max(0m, actual) - reserved; } }

    /// <summary>
    /// Full: dialogue, curation and producer. Lean (under 20 % left): no curation or producer model calls. TemplatesOnly
    /// (under 5 % left or the reserve for one more dialogue is gone): deterministic phrases and speech only.
    /// </summary>
    public RadioMode Mode(decimal dialogueEstimate, decimal speechEstimate)
    {
        var remaining = Remaining;
        if (Limit <= 0m || remaining < speechEstimate) { return RadioMode.Exhausted; }
        if (remaining < Limit * 0.05m || remaining < dialogueEstimate + speechEstimate) { return RadioMode.TemplatesOnly; }
        return remaining < Limit * 0.20m ? RadioMode.Lean : RadioMode.Full;
    }
    /// <summary>Idle commentary slows down as the budget is used: 60 s at the start, up to 240 s near the limit.</summary>
    public TimeSpan ProducerInterval
    {
        get
        {
            var used = Limit <= 0m ? 1m : Math.Min(1m, Spent / Limit);
            return TimeSpan.FromSeconds(60 * (1 + (double)used * 3));
        }
    }
}
