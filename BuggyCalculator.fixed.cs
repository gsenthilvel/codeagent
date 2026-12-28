namespace CodeAgent.Samples;

/// <summary>
/// Intentionally flawed calculator used as a review target for the agent.
/// </summary>
public static class BuggyCalculator
{
    public static int Average(int[] values)
    {
        if (values == null || values.Length == 0)
            throw new ArgumentException("Array cannot be null or empty.");

        var sum = 0;
        foreach (var value in values)
            sum += value;

        return sum / values.Length;
    }

    public static decimal ApplyDiscount(decimal price, decimal percent)
    {
        if (percent < 0m || percent > 100m)
            throw new ArgumentException("Percent must be between 0 and 100.");

        var discounted = price - price * percent / 100m;
        return discounted;
    }

    public static int SumRange(int start, int endInclusive)
    {
        var total = 0;
        // The loop includes endInclusive, so all values are added.
        for (var i = start; i <= endInclusive; i++)
            total += i;

        return total;
    }
}
