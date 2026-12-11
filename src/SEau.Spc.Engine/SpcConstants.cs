namespace SEau.Spc.Engine;

/// <summary>
/// 관리도 상수 (ASTM/AIAG SPC 매뉴얼 표). d2·d3 는 표값, 나머지는 정의식으로 계산한다.
///   A2 = 3 / (d2·√n),  D3 = max(0, 1 − 3·d3/d2),  D4 = 1 + 3·d3/d2
///   c4 = √(2/(n−1)) · Γ(n/2) / Γ((n−1)/2),  A3 = 3 / (c4·√n),  B3/B4 = 1 ∓ 3·√(1−c4²)/c4
/// </summary>
public sealed record SpcConstants(int N, double D2, double D3Factor, double A2, double D3, double D4, double C4, double A3, double B3, double B4)
{
    public const int MinN = 2;
    public const int MaxN = 25;

    // n = 2..25
    private static readonly double[] D2Table =
    [
        1.1284, 1.6926, 2.0588, 2.3259, 2.5344, 2.7044, 2.8472, 2.9700, 3.0775, 3.1729, 3.2585, 3.3360,
        3.4068, 3.4718, 3.5320, 3.5879, 3.6401, 3.6890, 3.7350, 3.7783, 3.8194, 3.8583, 3.8953, 3.9306,
    ];

    private static readonly double[] D3Table =
    [
        0.8525, 0.8884, 0.8798, 0.8641, 0.8480, 0.8332, 0.8198, 0.8078, 0.7971, 0.7873, 0.7785, 0.7704,
        0.7630, 0.7562, 0.7499, 0.7441, 0.7386, 0.7335, 0.7287, 0.7242, 0.7199, 0.7159, 0.7121, 0.7084,
    ];

    private static readonly SpcConstants[] Cache = Enumerable.Range(MinN, MaxN - MinN + 1).Select(Build).ToArray();

    /// <summary>I-MR: 이동범위(n=2) 기준 E2 = 3/d2 = 2.66, D4 = 3.267</summary>
    public static SpcConstants MovingRange => For(2);

    public static SpcConstants For(int n)
    {
        if (n is < MinN or > MaxN)
            throw new ArgumentOutOfRangeException(nameof(n), n, $"Subgroup size must be {MinN}-{MaxN}.");
        return Cache[n - MinN];
    }

    private static SpcConstants Build(int n)
    {
        var d2 = D2Table[n - MinN];
        var d3 = D3Table[n - MinN];
        var c4 = Math.Sqrt(2.0 / (n - 1)) * Math.Exp(LogGamma(n / 2.0) - LogGamma((n - 1) / 2.0));
        var s = 3 * Math.Sqrt(1 - c4 * c4) / c4;
        return new SpcConstants(
            n, d2, d3,
            A2: 3 / (d2 * Math.Sqrt(n)),
            D3: Math.Max(0, 1 - 3 * d3 / d2),
            D4: 1 + 3 * d3 / d2,
            C4: c4,
            A3: 3 / (c4 * Math.Sqrt(n)),
            B3: Math.Max(0, 1 - s),
            B4: 1 + s);
    }

    /// <summary>Lanczos 근사 (g=7). 양수 인자에서 상대오차 1e-15 수준</summary>
    internal static double LogGamma(double x)
    {
        ReadOnlySpan<double> c =
        [
            0.99999999999980993, 676.5203681218851, -1259.1392167224028, 771.32342877765313,
            -176.61502916214059, 12.507343278686905, -0.13857109526572012, 9.9843695780195716e-6, 1.5056327351493116e-7,
        ];
        if (x < 0.5)
            return Math.Log(Math.PI / Math.Abs(Math.Sin(Math.PI * x))) - LogGamma(1 - x);
        x -= 1;
        var a = c[0];
        var t = x + 7.5;
        for (var i = 1; i < 9; i++)
            a += c[i] / (x + i);
        return 0.5 * Math.Log(2 * Math.PI) + (x + 0.5) * Math.Log(t) - t + Math.Log(a);
    }
}
