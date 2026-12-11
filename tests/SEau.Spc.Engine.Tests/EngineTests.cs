using SEau.Spc.Engine;

namespace SEau.Spc.Engine.Tests;

public sealed class ConstantsTests
{
    // AIAG SPC 매뉴얼 / Montgomery 부록 표값 (소수 3~4자리)
    [Theory]
    [InlineData(2, 1.880, 0.000, 3.267, 0.7979, 2.659, 0.000, 3.267)]
    [InlineData(3, 1.023, 0.000, 2.574, 0.8862, 1.954, 0.000, 2.568)]
    [InlineData(4, 0.729, 0.000, 2.282, 0.9213, 1.628, 0.000, 2.266)]
    [InlineData(5, 0.577, 0.000, 2.114, 0.9400, 1.427, 0.000, 2.089)]
    [InlineData(6, 0.483, 0.000, 2.004, 0.9515, 1.287, 0.030, 1.970)]
    [InlineData(7, 0.419, 0.076, 1.924, 0.9594, 1.182, 0.118, 1.882)]
    [InlineData(8, 0.373, 0.136, 1.864, 0.9650, 1.099, 0.185, 1.815)]
    [InlineData(10, 0.308, 0.223, 1.777, 0.9727, 0.975, 0.284, 1.716)]
    [InlineData(25, 0.153, 0.459, 1.541, 0.9896, 0.606, 0.565, 1.435)]
    public void Matches_published_tables(int n, double a2, double d3, double d4, double c4, double a3, double b3, double b4)
    {
        var k = SpcConstants.For(n);
        Assert.Equal(a2, k.A2, 0.002);
        Assert.Equal(d3, k.D3, 0.002);
        Assert.Equal(d4, k.D4, 0.002);
        Assert.Equal(c4, k.C4, 0.0002);
        Assert.Equal(a3, k.A3, 0.002);
        Assert.Equal(b3, k.B3, 0.002);
        Assert.Equal(b4, k.B4, 0.002);
    }

    [Fact]
    public void Rejects_unsupported_subgroup_size()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SpcConstants.For(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => SpcConstants.For(26));
    }
}

public sealed class ControlLimitTests
{
    private static Subgroup S(params double[] v) => new(v);

    [Fact]
    public void Xbar_R_limits()
    {
        var limits = ControlLimitCalculator.Calculate(ChartType.XbarR, 3, [S(1, 2, 3), S(2, 3, 4), S(3, 4, 5)]);
        Assert.Equal(3.0, limits.CenterX, 1e-9);
        Assert.Equal(3 + 1.023 * 2, limits.UclX, 0.002);
        Assert.Equal(3 - 1.023 * 2, limits.LclX, 0.002);
        Assert.Equal(2.0, limits.CenterDispersion, 1e-9);
        Assert.Equal(2.574 * 2, limits.UclDispersion, 0.003);
        Assert.Equal(0.0, limits.LclDispersion);
        Assert.Equal(2 / 1.6926, limits.SigmaWithin, 1e-6);
        Assert.Equal(3, limits.SubgroupsUsed);
    }

    [Fact]
    public void Incomplete_subgroups_are_ignored()
    {
        var limits = ControlLimitCalculator.Calculate(ChartType.XbarR, 3, [S(1, 2, 3), S(2, 3, 4), S(100, 100)]);
        Assert.Equal(2.5, limits.CenterX, 1e-9);
        Assert.Equal(2, limits.SubgroupsUsed);
    }

    [Fact]
    public void Xbar_S_limits()
    {
        var limits = ControlLimitCalculator.Calculate(ChartType.XbarS, 3, [S(1, 2, 3), S(2, 3, 4), S(3, 4, 5)]);
        Assert.Equal(1.0, limits.CenterDispersion, 1e-9);                // S = 1 for each
        Assert.Equal(3 + 1.954 * 1, limits.UclX, 0.002);
        Assert.Equal(2.568, limits.UclDispersion, 0.002);
        Assert.Equal(1 / 0.8862, limits.SigmaWithin, 1e-3);
    }

    [Fact]
    public void I_MR_limits()
    {
        var limits = ControlLimitCalculator.Calculate(ChartType.IMR, 1, [S(10), S(12), S(11), S(13)]);
        var mrBar = 5.0 / 3;
        Assert.Equal(11.5, limits.CenterX, 1e-9);
        Assert.Equal(11.5 + 3 / 1.1284 * mrBar, limits.UclX, 1e-6);
        Assert.Equal(11.5 - 3 / 1.1284 * mrBar, limits.LclX, 1e-6);
        Assert.Equal(mrBar, limits.CenterDispersion, 1e-9);
        Assert.Equal(3.267 * mrBar, limits.UclDispersion, 0.002);
        Assert.Equal(mrBar / 1.1284, limits.SigmaWithin, 1e-6);
    }

    [Fact]
    public void Moving_ranges_start_with_null()
    {
        Assert.Equal([null, 2.0, 1.0, 2.0], ControlLimitCalculator.MovingRanges([10, 12, 11, 13]));
    }
}

public sealed class RuleTests
{
    private static readonly ControlLimits Limits = new(ChartType.IMR, 1, 10, 13, 7, 1, 3.267, 0, 1, 25);   // σx = 1

    private static ChartPoint[] P(params double[] x) => x.Select(v => new ChartPoint(v, null)).ToArray();

    [Fact]
    public void Beyond_limits_and_dispersion()
    {
        var r = RuleEvaluator.Evaluate([new(13.5, null), new(10, 4.0), new(10, 1.0)], Limits);
        Assert.Equal(RuleViolation.BeyondLimits, r[0]);
        Assert.Equal(RuleViolation.DispersionBeyondLimits, r[1]);
        Assert.Equal(RuleViolation.None, r[2]);
    }

    [Fact]
    public void Run_of_eight_on_one_side()
    {
        var r = RuleEvaluator.Evaluate(P(10.2, 10.1, 10.3, 10.2, 10.4, 10.1, 10.2, 10.3), Limits);
        Assert.True(r[7].HasFlag(RuleViolation.RunSameSide));
        Assert.False(r[6].HasFlag(RuleViolation.RunSameSide));
    }

    [Fact]
    public void Trend_of_six()
    {
        var r = RuleEvaluator.Evaluate(P(9.0, 9.2, 9.4, 9.6, 9.8, 10.0), Limits);
        Assert.True(r[5].HasFlag(RuleViolation.Trend));
        Assert.False(r[4].HasFlag(RuleViolation.Trend));
    }

    [Fact]
    public void Two_of_three_beyond_two_sigma()
    {
        var r = RuleEvaluator.Evaluate(P(12.5, 10.0, 12.2), Limits);
        Assert.True(r[2].HasFlag(RuleViolation.TwoOfThreeBeyond2Sigma));
    }

    [Fact]
    public void Four_of_five_beyond_one_sigma()
    {
        var r = RuleEvaluator.Evaluate(P(8.5, 8.8, 10.0, 8.7, 8.6), Limits);
        Assert.True(r[4].HasFlag(RuleViolation.FourOfFiveBeyond1Sigma));
    }

    [Fact]
    public void Run_rules_can_be_disabled()
    {
        var r = RuleEvaluator.Evaluate(P(9.0, 9.2, 9.4, 9.6, 9.8, 10.0), Limits, new RuleOptions { EnableRunRules = false });
        Assert.All(r, v => Assert.Equal(RuleViolation.None, v));
    }

    [Fact]
    public void Stable_process_has_no_violations()
    {
        var r = RuleEvaluator.Evaluate(P(10.2, 9.7, 10.4, 9.9, 9.6, 10.3, 10.1, 9.8, 10.0, 9.9), Limits);
        Assert.All(r, v => Assert.Equal(RuleViolation.None, v));
    }
}

public sealed class CapabilityTests
{
    [Fact]
    public void Two_sided_indices()
    {
        var c = CapabilityCalculator.Calculate([new Subgroup([10, 12]), new Subgroup([11, 11])], lsl: 7, usl: 13, sigmaWithin: 1);
        Assert.Equal(11, c.Mean, 1e-9);
        Assert.Equal(1.0, c.Cp!.Value, 1e-9);
        Assert.Equal(2.0 / 3, c.Cpk!.Value, 1e-9);
        Assert.Equal(Math.Sqrt(2.0 / 3), c.SigmaOverall!.Value, 1e-9);
        Assert.Equal(6 / (6 * Math.Sqrt(2.0 / 3)), c.Pp!.Value, 1e-9);
        Assert.Equal(4, c.SampleCount);
    }

    [Fact]
    public void One_sided_upper_spec()
    {
        var c = CapabilityCalculator.Calculate([new Subgroup([10]), new Subgroup([12])], lsl: null, usl: 14, sigmaWithin: 1);
        Assert.Null(c.Cp);
        Assert.Equal((14 - 11) / 3.0, c.Cpk!.Value, 1e-9);
    }

    [Theory]
    [InlineData(0.95, CapabilityStatus.Critical)]
    [InlineData(1.05, CapabilityStatus.Warning)]
    [InlineData(1.20, CapabilityStatus.Good)]
    public void Traffic_light(double cpk, CapabilityStatus expected)
        => Assert.Equal(expected, CapabilityCalculator.Classify(cpk, target: 1.00, warn: 1.10));

    [Fact]
    public void Histogram_counts_all_values()
    {
        var values = Enumerable.Range(0, 100).Select(i => i / 10.0).ToList();
        var bins = CapabilityCalculator.Histogram(values);
        Assert.Equal(10, bins.Count);
        Assert.Equal(100, bins.Sum(b => b.Count));
    }
}
