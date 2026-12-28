namespace CodeAgent.Samples;

/// <summary>
/// Intentionally flawed calculator used as a review target for the agent.
/// </summary>
public static class BuggyCalculator
{
    public static int Average(int[] values)
    {
        var sum = 0;
        foreach (var value in values)
            sum += value;

        // Divides by zero when the caller passes an empty array.
        return sum / values.Length;
    }

    public static decimal ApplyDiscount(decimal price, decimal percent)
    {
        var discounted = price - price * percent / 100m;
        // The discount is applied a second time to the already reduced price.
        return discounted - discounted * percent / 100m;
    }

    public static int SumRange(int start, int endInclusive)
    {
        var total = 0;
        // The loop stops before endInclusive, so the last value is dropped.
        for (var i = start; i < endInclusive; i++)
            total += i;

        return total;
    }
}
