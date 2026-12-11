namespace SEau.Spc.Engine;

/// <summary>판정 룰 (FR-SPC-02). 1·2 는 관리한계 이탈, 나머지는 런·트렌드 (선택 적용)</summary>
[Flags]
public enum RuleViolation
{
    None = 0,

    /// <summary>위치(X̄·I)가 UCL/LCL 밖</summary>
    BeyondLimits = 1,

    /// <summary>산포(R·S·MR)가 UCL 밖 (또는 LCL 이 0보다 클 때 그 아래)</summary>
    DispersionBeyondLimits = 2,

    /// <summary>연속 8점이 중심선 한쪽 (WECO 4)</summary>
    RunSameSide = 4,

    /// <summary>연속 6점 증가 또는 감소 (Nelson 3)</summary>
    Trend = 8,

    /// <summary>연속 3점 중 2점이 같은 쪽 2σ 밖 (WECO 2)</summary>
    TwoOfThreeBeyond2Sigma = 16,

    /// <summary>연속 5점 중 4점이 같은 쪽 1σ 밖 (WECO 3)</summary>
    FourOfFiveBeyond1Sigma = 32,
}

public static class RuleViolations
{
    public const RuleViolation OutOfControl = RuleViolation.BeyondLimits | RuleViolation.DispersionBeyondLimits;
    public const RuleViolation RunRules = RuleViolation.RunSameSide | RuleViolation.Trend | RuleViolation.TwoOfThreeBeyond2Sigma | RuleViolation.FourOfFiveBeyond1Sigma;

    public static IEnumerable<RuleViolation> Split(this RuleViolation flags)
        => Enum.GetValues<RuleViolation>().Where(f => f != RuleViolation.None && flags.HasFlag(f));
}

/// <summary>관리도 한 점: 위치값(X̄ 또는 I)과 산포값(R·S·MR, I-MR 첫 점은 null)</summary>
public sealed record ChartPoint(double X, double? Dispersion);

public sealed class RuleOptions
{
    public int RunLength { get; init; } = 8;
    public int TrendLength { get; init; } = 6;
    public bool EnableRunRules { get; init; } = true;
}

public static class RuleEvaluator
{
    /// <summary>시간 순서대로 정렬된 점들을 판정한다. 결과는 점마다의 위반 플래그</summary>
    public static RuleViolation[] Evaluate(IReadOnlyList<ChartPoint> points, ControlLimits limits, RuleOptions? options = null)
    {
        options ??= new RuleOptions();
        var result = new RuleViolation[points.Count];
        var cl = limits.CenterX;
        var sigma = limits.SigmaX;

        for (var i = 0; i < points.Count; i++)
        {
            var p = points[i];
            if (p.X > limits.UclX || p.X < limits.LclX)
                result[i] |= RuleViolation.BeyondLimits;
            if (p.Dispersion is { } d && (d > limits.UclDispersion || (limits.LclDispersion > 0 && d < limits.LclDispersion)))
                result[i] |= RuleViolation.DispersionBeyondLimits;

            if (!options.EnableRunRules || sigma <= 0)
                continue;

            if (i + 1 >= options.RunLength)
            {
                var window = Window(points, i, options.RunLength);
                if (window.All(x => x > cl) || window.All(x => x < cl))
                    result[i] |= RuleViolation.RunSameSide;
            }

            if (i + 1 >= options.TrendLength)
            {
                var w = Window(points, i, options.TrendLength);
                var up = true;
                var down = true;
                for (var j = 1; j < w.Length; j++)
                {
                    up &= w[j] > w[j - 1];
                    down &= w[j] < w[j - 1];
                }
                if (up || down)
                    result[i] |= RuleViolation.Trend;
            }

            if (i + 1 >= 3 && CountSameSide(Window(points, i, 3), cl, 2 * sigma) >= 2 && BeyondSameSide(points[i].X, cl, 2 * sigma))
                result[i] |= RuleViolation.TwoOfThreeBeyond2Sigma;

            if (i + 1 >= 5 && CountSameSide(Window(points, i, 5), cl, sigma) >= 4 && BeyondSameSide(points[i].X, cl, sigma))
                result[i] |= RuleViolation.FourOfFiveBeyond1Sigma;
        }
        return result;
    }

    private static double[] Window(IReadOnlyList<ChartPoint> points, int end, int length)
    {
        var w = new double[length];
        for (var k = 0; k < length; k++)
            w[k] = points[end - length + 1 + k].X;
        return w;
    }

    /// <summary>같은 쪽(현재 점이 있는 쪽 기준이 아니라 위·아래 중 많은 쪽)으로 거리 이상 벗어난 점 수</summary>
    private static int CountSameSide(double[] window, double cl, double distance)
        => Math.Max(window.Count(x => x > cl + distance), window.Count(x => x < cl - distance));

    private static bool BeyondSameSide(double x, double cl, double distance) => x > cl + distance || x < cl - distance;
}
