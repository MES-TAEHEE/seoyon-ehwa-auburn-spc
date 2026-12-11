namespace SEau.Spc.Engine;

public enum ChartType
{
    XbarR,
    XbarS,
    IMR,
}

public static class ChartTypes
{
    public static ChartType Parse(string code) => code switch
    {
        "XBAR_R" => ChartType.XbarR,
        "XBAR_S" => ChartType.XbarS,
        "I_MR" => ChartType.IMR,
        _ => throw new ArgumentException($"Unknown chart type '{code}'.", nameof(code)),
    };

    public static string ToCode(this ChartType type) => type switch
    {
        ChartType.XbarR => "XBAR_R",
        ChartType.XbarS => "XBAR_S",
        _ => "I_MR",
    };
}

/// <summary>부분군 1개 = 검사 1회에서 같은 CTQ(·캐비티)로 측정한 값들</summary>
public sealed class Subgroup
{
    public Subgroup(IReadOnlyList<double> values)
    {
        if (values.Count == 0)
            throw new ArgumentException("Subgroup needs at least one value.", nameof(values));
        Values = values;
        Mean = values.Average();
        Range = values.Max() - values.Min();
        StdDev = values.Count > 1 ? Math.Sqrt(values.Sum(v => (v - Mean) * (v - Mean)) / (values.Count - 1)) : 0;
    }

    public IReadOnlyList<double> Values { get; }
    public int Count => Values.Count;
    public double Mean { get; }
    public double Range { get; }
    public double StdDev { get; }
}

/// <summary>관리한계 한 벌. Dispersion 은 차트 종류에 따라 R, S 또는 MR</summary>
public sealed record ControlLimits(
    ChartType ChartType,
    int SubgroupSize,
    double CenterX,
    double UclX,
    double LclX,
    double CenterDispersion,
    double UclDispersion,
    double LclDispersion,
    double SigmaWithin,
    int SubgroupsUsed)
{
    /// <summary>위치 관리도의 1σ 폭 (런 룰 구역 계산용)</summary>
    public double SigmaX => (UclX - CenterX) / 3;
}

public static class ControlLimitCalculator
{
    /// <summary>
    /// 관리한계 산출.
    /// Xbar-R: X̿ ± A2·R̄, R: D3·R̄ ~ D4·R̄, σ = R̄/d2
    /// Xbar-S: X̿ ± A3·S̄, S: B3·S̄ ~ B4·S̄, σ = S̄/c4
    /// I-MR  : X̄ ± 2.66·MR̄, MR: 0 ~ 3.267·MR̄, σ = MR̄/1.128
    /// 부분군 크기가 n 과 다른(덜 측정된) 부분군은 제외한다.
    /// </summary>
    public static ControlLimits Calculate(ChartType type, int n, IReadOnlyList<Subgroup> subgroups)
    {
        if (type == ChartType.IMR)
        {
            var x = subgroups.Select(s => s.Mean).ToList();
            if (x.Count < 2)
                throw new InvalidOperationException("I-MR limits need at least 2 individual values.");
            var mrBar = MovingRanges(x).Skip(1).Average(v => v!.Value);
            var mean = x.Average();
            var mr = SpcConstants.MovingRange;
            var e2 = 3 / mr.D2;
            return new ControlLimits(type, 1, mean, mean + e2 * mrBar, mean - e2 * mrBar, mrBar, mr.D4 * mrBar, 0, mrBar / mr.D2, x.Count);
        }

        var complete = subgroups.Where(s => s.Count == n).ToList();
        if (complete.Count < 2)
            throw new InvalidOperationException($"Need at least 2 complete subgroups of size {n}.");
        var k = SpcConstants.For(n);
        var xbb = complete.Average(s => s.Mean);

        if (type == ChartType.XbarR)
        {
            var rBar = complete.Average(s => s.Range);
            return new ControlLimits(type, n, xbb, xbb + k.A2 * rBar, xbb - k.A2 * rBar, rBar, k.D4 * rBar, k.D3 * rBar, rBar / k.D2, complete.Count);
        }

        var sBar = complete.Average(s => s.StdDev);
        return new ControlLimits(type, n, xbb, xbb + k.A3 * sBar, xbb - k.A3 * sBar, sBar, k.B4 * sBar, k.B3 * sBar, sBar / k.C4, complete.Count);
    }

    /// <summary>I-MR 이동범위. 첫 점은 null</summary>
    public static IReadOnlyList<double?> MovingRanges(IReadOnlyList<double> individuals)
    {
        var result = new double?[individuals.Count];
        for (var i = 1; i < individuals.Count; i++)
            result[i] = Math.Abs(individuals[i] - individuals[i - 1]);
        return result;
    }

    /// <summary>차트 종류에 맞는 산포 통계 (R, S). I-MR 은 MovingRanges 로 따로 구한다</summary>
    public static double Dispersion(ChartType type, Subgroup s) => type == ChartType.XbarS ? s.StdDev : s.Range;
}
