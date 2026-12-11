namespace SEau.Spc.Engine;

/// <summary>
/// 공정능력 (FR-SPC-03).
///   Cp  = (USL − LSL) / 6σw,   Cpk = min(USL − μ, μ − LSL) / 3σw    (σw = 군내 표준편차, 관리한계와 같은 추정)
///   Pp  = (USL − LSL) / 6σo,   Ppk = min(USL − μ, μ − LSL) / 3σo    (σo = 전체 표본 표준편차)
/// 편측 규격이면 Cp·Pp 는 없고 Cpk·Ppk 는 있는 쪽만으로 계산한다.
/// </summary>
public sealed record CapabilityResult(
    int SampleCount,
    int SubgroupCount,
    double Mean,
    double? SigmaWithin,
    double? SigmaOverall,
    double? Cp,
    double? Cpk,
    double? Pp,
    double? Ppk);

public enum CapabilityStatus
{
    Unknown,
    Good,
    Warning,
    Critical,
}

public static class CapabilityCalculator
{
    public static CapabilityResult Calculate(IReadOnlyList<Subgroup> subgroups, double? lsl, double? usl, double? sigmaWithin)
    {
        var all = subgroups.SelectMany(s => s.Values).ToList();
        if (all.Count == 0)
            return new CapabilityResult(0, 0, 0, sigmaWithin, null, null, null, null, null);

        var mean = all.Average();
        double? sigmaOverall = all.Count > 1 ? Math.Sqrt(all.Sum(v => (v - mean) * (v - mean)) / (all.Count - 1)) : null;

        var (cp, cpk) = Indices(mean, sigmaWithin, lsl, usl);
        var (pp, ppk) = Indices(mean, sigmaOverall, lsl, usl);
        return new CapabilityResult(all.Count, subgroups.Count, mean, sigmaWithin, sigmaOverall, cp, cpk, pp, ppk);
    }

    /// <summary>군내 σ 추정: 관리도 종류와 같은 방법 (승인된 관리한계가 없을 때)</summary>
    public static double? EstimateSigmaWithin(ChartType type, int n, IReadOnlyList<Subgroup> subgroups)
    {
        try
        {
            var sigma = ControlLimitCalculator.Calculate(type, n, subgroups).SigmaWithin;
            return sigma > 0 ? sigma : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>신호등 (FR-DB-05): 목표 미만 적색, 경계 미만 황색, 그 이상 녹색</summary>
    public static CapabilityStatus Classify(double? cpk, double target, double warn)
        => cpk is null ? CapabilityStatus.Unknown
         : cpk < target ? CapabilityStatus.Critical
         : cpk < warn ? CapabilityStatus.Warning
         : CapabilityStatus.Good;

    /// <summary>히스토그램 (규격선과 함께 표시). 구간 수는 √N 을 5~20 으로 제한</summary>
    public static IReadOnlyList<HistogramBin> Histogram(IReadOnlyList<double> values, int? bins = null)
    {
        if (values.Count == 0)
            return [];
        var min = values.Min();
        var max = values.Max();
        var k = bins ?? Math.Clamp((int)Math.Ceiling(Math.Sqrt(values.Count)), 5, 20);
        if (max <= min)
            return [new HistogramBin(min, max, values.Count)];
        var width = (max - min) / k;
        var counts = new int[k];
        foreach (var v in values)
            counts[Math.Min(k - 1, (int)((v - min) / width))]++;
        return Enumerable.Range(0, k).Select(i => new HistogramBin(min + i * width, min + (i + 1) * width, counts[i])).ToList();
    }

    private static (double? Cp, double? Cpk) Indices(double mean, double? sigma, double? lsl, double? usl)
    {
        if (sigma is not > 0)
            return (null, null);
        var s = sigma.Value;
        double? cp = lsl is { } l1 && usl is { } u1 ? (u1 - l1) / (6 * s) : null;
        double? upper = usl is { } u ? (u - mean) / (3 * s) : null;
        double? lower = lsl is { } l ? (mean - l) / (3 * s) : null;
        double? cpk = upper is null ? lower : lower is null ? upper : Math.Min(upper.Value, lower.Value);
        return (cp, cpk);
    }
}

public sealed record HistogramBin(double From, double To, int Count);
