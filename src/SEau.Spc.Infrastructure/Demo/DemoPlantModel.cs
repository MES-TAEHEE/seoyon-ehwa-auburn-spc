namespace SEau.Spc.Infrastructure.Demo;

/// <summary>
/// 데모 공장 정의와 공정 모델. 값은 "시각의 함수"로 정해진다 (같은 설비·같은 시각 → 같은 값).
/// 그래서 서버를 껐다 켜도 빈 구간을 채우면 이어서 진행된 것처럼 보이고, 상태를 저장할 필요가 없다.
///
/// 공정 모델 (σ = 규격폭 / (6 × 설비 실력 Cp))
///   평균 = 목표 + σ × (설비 치우침 + 느린 드리프트 + 수지 로트 단차 + 이상 원인 구간 + 야간 보정)
///   측정값 = 평균 + σ × 정규 난수, 가끔 단발 튐(0.3%)
/// 하루 계획 (설비 × 생산일자): 수지 로트 교체, 비가동(금형 교체·로봇 이상 등), 이상 원인 구간(냉각수·히터·수분·벤트)
/// </summary>
public static class DemoPlantModel
{
    public const string PlantZoneId = "America/Chicago";

    public sealed record CtqDef(string Code, string Name, string NameKo, string Type, string Unit, int Dec,
        double Target, double Tol, int N, string Chart, int IntervalMin, string Source, string Gauge);

    public sealed record PartDef(string PartNo, string Name, string Customer, string Car, CtqDef[] Ctqs);

    public sealed record MachineDef(string Code, string Line, int Order, int Tonnage, string Maker, string? PartNo,
        double Cp, double Bias, double DefectPct, int CycleSec, int Cavities, string[] Signature);

    // ---------------------------------------------------------------- 품번·CTQ

    private static CtqDef Weight(double target, double tol) => new("WEIGHT", "Part weight", "제품 중량", "WEIGHT", "g", 1, target, tol, 1, "I_MR", 15, "MES", "Scale (MES)");

    private static CtqDef Dim(string code, string name, string nameKo, double target, double tol, int n, string gauge, int dec = 2)
        => new(code, name, nameKo, "DIMENSION", "mm", dec, target, tol, n, "XBAR_R", 120, "TABLET", gauge);

    public static readonly PartDef[] Parts =
    [
        new("84710-N9100", "Crash Pad Lower Panel", "HMMA", "Tucson (NX4)",
            [Weight(2150.0, 25), Dim("L-OVERALL", "Overall length", "전장", 1385.0, 1.5, 3, "Checking fixture", 1), Dim("P-CLIP", "Clip hole pitch", "클립홀 피치", 210.00, 0.30, 5, "Caliper")]),
        new("84710-S1100", "Crash Pad Lower Panel", "HMMA", "Santa Fe (MX5)",
            [Weight(2380.0, 28), Dim("L-OVERALL", "Overall length", "전장", 1420.0, 1.5, 3, "Checking fixture", 1)]),
        new("82307-N9020", "Door Trim Upper LH", "HMMA", "Tucson (NX4)",
            [Weight(865.0, 10), Dim("P-CLIP", "Clip pitch", "클립 피치", 120.00, 0.30, 5, "Caliper")]),
        new("82308-N9020", "Door Trim Upper RH", "HMMA", "Tucson (NX4)",
            [Weight(868.0, 10), Dim("P-CLIP", "Clip pitch", "클립 피치", 120.00, 0.30, 5, "Caliper")]),
        new("84611-S1000", "Console Upper Cover", "HMMA", "Santa Fe (MX5)",
            [Weight(640.0, 8), Dim("W-WIDTH", "Width", "폭", 312.00, 0.50, 5, "Caliper"), Dim("H-BOSS", "Boss height", "보스 높이", 14.20, 0.15, 5, "Height gauge")]),
        new("85820-S1000", "B-Pillar Trim Upper LH", "HMMA", "Santa Fe (MX5)",
            [Weight(285.0, 4), Dim("H-BOSS", "Boss height", "보스 높이", 18.50, 0.15, 5, "Height gauge")]),
        new("84695-S1000", "Console Side Cover LH", "HMMA", "Santa Fe (MX5)",
            [Weight(335.0, 4.5), Dim("H-RIB", "Rib height", "리브 높이", 6.20, 0.08, 5, "Height gauge")]),
        new("84790-DO000", "Crash Pad Center Garnish", "KMMG", "EV9 (MV)",
            [Weight(162.5, 2.0), Dim("H-CLIP", "Clip height", "클립 높이", 12.40, 0.10, 5, "Height gauge")]),
        new("84510-P2000", "Glove Box Housing", "KMMG", "Sorento (MQ4)",
            [Weight(1180.0, 14), Dim("P-HINGE", "Hinge pitch", "힌지 피치", 245.00, 0.40, 5, "Caliper")]),
        new("82735-N9000", "Door Map Pocket LH", "HMMA", "Tucson (NX4)",
            [Weight(410.0, 6), Dim("L-LENGTH", "Length", "길이", 520.0, 0.8, 3, "Checking fixture", 1)]),
        new("85310-P2000", "A-Pillar Trim LH", "KMMG", "Sorento (MQ4)",
            [Weight(198.0, 3), Dim("P-CLIP", "Clip pitch", "클립 피치", 85.00, 0.20, 5, "Caliper")]),
    ];

    // ---------------------------------------------------------------- 설비 (사출 호기)

    public static readonly MachineDef[] Machines =
    [
        new("S1-IM-01", "S1", 1, 1800, "Engel",    "84710-N9100", 1.55,  0.20, 1.5, 68, 1, ["H", "F", "D"]),
        new("S1-IM-02", "S1", 2, 1300, "LS Mtron", "82307-N9020", 1.45, -0.30, 1.1, 52, 1, ["Z", "D", "S"]),
        new("S1-IM-03", "S1", 3, 1300, "LS Mtron", "82308-N9020", 1.40,  0.10, 1.2, 52, 1, ["Z", "S", "D"]),
        new("S1-IM-04", "S1", 4,  850, "Woojin",   "84611-S1000", 1.25,  0.40, 1.6, 48, 1, ["C", "G", "D"]),
        new("S1-IM-05", "S1", 5,  650, "Woojin",   "85820-S1000", 1.60,  0.00, 0.8, 40, 2, ["P", "X"]),
        new("S1-IM-06", "S1", 6,  650, "Toshiba",  "84695-S1000", 1.05,  0.30, 2.2, 38, 1, ["A", "C"]),
        new("S1-IM-07", "S1", 7,  450, "Engel",    "84790-DO000", 1.70,  0.10, 0.7, 34, 2, ["S", "J"]),
        new("S1-IM-08", "S1", 8,  350, "Toshiba",  null,          1.50,  0.00, 1.0, 30, 1, []),   // 금형 보수 중 (가동 없음)
        new("S2-IM-01", "S2", 1, 2500, "Engel",    "84710-S1100", 1.50, -0.20, 1.7, 75, 1, ["H", "F", "M"]),
        new("S2-IM-02", "S2", 2, 1000, "LS Mtron", "84510-P2000", 1.35,  0.30, 1.3, 55, 1, ["M", "B"]),
        new("S2-IM-03", "S2", 3,  850, "Woojin",   "82735-N9000", 1.20, -0.50, 1.9, 45, 1, ["B", "G"]),
        new("S2-IM-04", "S2", 4, 1300, "LS Mtron", "82307-N9020", 1.50,  0.05, 1.0, 52, 1, ["Z", "D"]),
        new("S2-IM-05", "S2", 5,  650, "Toshiba",  "85310-P2000", 1.45, -0.10, 0.9, 36, 2, ["P", "Q"]),
        new("S2-IM-06", "S2", 6,  450, "Woojin",   "84790-DO000", 1.60,  0.15, 0.8, 34, 2, ["S", "J"]),
    ];

    public static PartDef PartOf(MachineDef m) => Parts.First(p => p.PartNo == m.PartNo);

    // ---------------------------------------------------------------- 부적합 코드 27종 (A~Z, AA)

    public static readonly (string Code, string En, string Ko, double Weight)[] DefectCodes =
    [
        ("A", "Short shot", "미성형", 6), ("B", "Flash / burr", "버(Burr)", 5.5), ("C", "Sink mark", "수축", 4.5),
        ("D", "Scratch", "스크래치", 9), ("E", "Burn mark", "탄화", 0.4), ("F", "Weld line", "웰드라인", 1.6),
        ("G", "Silver streak", "은줄", 2), ("H", "Flow mark", "플로우마크", 0.8), ("I", "Contamination", "이물", 3.5),
        ("J", "Black spot", "흑점", 1.5), ("K", "Gas mark", "가스자국", 0.5), ("L", "Jetting", "제팅", 0.25),
        ("M", "Warpage", "변형(휨)", 0.7), ("N", "Crack", "크랙", 0.15), ("O", "Bubble / void", "기포", 0.3),
        ("P", "Gate mark", "게이트 자국", 1), ("Q", "Ejector pin mark", "이젝터 자국", 0.5), ("R", "Color mismatch", "색상 불량", 0.3),
        ("S", "Gloss difference", "광택 불량", 0.9), ("T", "Dent / damage", "찍힘", 3), ("U", "Oil stain", "오염(유분)", 0.4),
        ("V", "Dimension NG", "치수 불량", 0.3), ("W", "Missing clip", "클립 누락", 0.4), ("X", "Whitening", "백화", 0.5),
        ("Y", "Delamination", "박리", 0.1), ("Z", "Grain damage", "엠보 손상", 0.7), ("AA", "Other", "기타", 1.2),
    ];

    /// <summary>AA(기타) 상세 사유. 앞쪽이 자주 나온다 → 승격 후보가 보이도록</summary>
    public static readonly string[] OtherReasons =
    [
        "Clip tower whitening", "Clip tower whitening", "Clip tower whitening", "Label position off",
        "Hot stamping mark", "Packing damage (tray)", "Clip tower whitening", "Grain gloss uneven",
        "Label position off", "Degating stress mark",
    ];

    // ---------------------------------------------------------------- 사람

    public static readonly (string EmployeeNo, string Name, string? NameKo, string Role)[] People =
    [
        ("1001", "Kim Minsu", "김민수", "INSPECTOR"),
        ("1002", "Jordan Smith", null, "INSPECTOR"),
        ("1004", "Maria Lopez", null, "INSPECTOR"),
        ("1005", "Tyler Brooks", null, "INSPECTOR"),
        ("2001", "Daniel Park", "박대니얼", "QA_MANAGER"),
        ("2002", "Ashley Johnson", null, "QA_MANAGER"),
        ("9001", "Hyunwoo Lee", "이현우", "QA_MANAGER"),
    ];

    /// <summary>교대·라인별 검사원 (주간 S1 김민수 / S2 Maria, 야간 S1 Jordan / S2 Tyler)</summary>
    public static string InspectorFor(string shift, string line) => (shift, line) switch
    {
        ("DAY", "S1") => "1001",
        ("DAY", _) => "1004",
        (_, "S1") => "1002",
        _ => "1005",
    };

    /// <summary>알람 담당 품질 엔지니어 (S1 Daniel Park, S2 Ashley Johnson)</summary>
    public static string EngineerFor(string line) => line == "S1" ? "2001" : "2002";

    // ---------------------------------------------------------------- 하루 계획

    public enum EpisodeKind { CoolingWater, HeaterBand, WetResin, VentClog }

    public sealed record Episode(EpisodeKind Kind, DateTimeOffset Start, DateTimeOffset End, double DimShift, double WeightShift, string[] DefectBoost);

    public sealed record Downtime(DateTimeOffset Start, DateTimeOffset End, string Reason);

    public sealed record DayPlan(DateOnly Date, DateTimeOffset? LotChangeAt, string? LotNo, Downtime? Down, Episode? Episode);

    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById(PlantZoneId);

    public static DateTimeOffset Local(DateOnly date, double hours)
    {
        var local = date.ToDateTime(TimeOnly.MinValue).AddHours(hours);
        return new DateTimeOffset(local, Zone.GetUtcOffset(local));
    }

    public static DateTime ToLocal(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, Zone).DateTime;

    /// <summary>하루 계획은 (설비, 날짜)로 정해지는 고정값이라 한 번만 만든다. 측정값마다 여러 번 쓰인다 (브라우저 데모에서 특히 비싸다)</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Machine, DateOnly Date), DayPlan> Plans = new();

    public static DayPlan Plan(MachineDef m, DateOnly date)
    {
        if (Plans.Count > 20_000)
            Plans.Clear();
        return Plans.GetOrAdd((m.Code, date), static (key, m) => BuildPlan(m, key.Date), m);
    }

    private static DayPlan BuildPlan(MachineDef m, DateOnly date)
    {
        var r = Rng($"plan|{m.Code}|{date:yyyyMMdd}");
        DateTimeOffset? lot = null;
        string? lotNo = null;
        if (r.NextDouble() < 0.45)
        {
            lot = Local(date, 5.5 + r.NextDouble() * 2);
            lotNo = $"{date:yy}-{1000 + Stable($"lot|{m.Code}|{date:yyyyMMdd}") % 9000:0000}";
        }

        Downtime? down = null;
        if (r.NextDouble() < 0.12)
        {
            var start = Local(date, 1 + r.NextDouble() * 21);
            var reasons = new[] { "Robot gripper fault", "Hopper empty (dryer alarm)", "Mold cleaning", "Hot runner zone fault", "Planned PM" };
            down = new Downtime(start, start.AddMinutes(40 + r.Next(0, 140)), reasons[r.Next(reasons.Length)]);
        }

        Episode? ep = null;
        if (r.NextDouble() < 0.07)
        {
            var start = Local(date, r.NextDouble() * 24);
            var end = start.AddMinutes(90 + r.Next(0, 210));
            var kind = (EpisodeKind)r.Next(4);
            ep = kind switch
            {
                EpisodeKind.CoolingWater => new Episode(kind, start, end, 1.7, 0.6, ["M", "C"]),
                EpisodeKind.HeaterBand => new Episode(kind, start, end, 1.2, -1.6, ["A", "F"]),
                EpisodeKind.WetResin => new Episode(kind, start, end, 0.3, -0.9, ["G", "O"]),
                _ => new Episode(kind, start, end, 0.4, 1.5, ["B", "E", "K"]),
            };
        }
        return new DayPlan(date, lot, lotNo, down, ep);
    }

    /// <summary>시각 t 에 걸친 계획들 (전날 시작한 구간 포함)</summary>
    public static (Episode? Episode, Downtime? Down) At(MachineDef m, DateTimeOffset t)
    {
        var d = DateOnly.FromDateTime(ToLocal(t));
        Episode? ep = null;
        Downtime? down = null;
        foreach (var day in new[] { d.AddDays(-1), d })
        {
            var p = Plan(m, day);
            if (p.Episode is { } e && t >= e.Start && t < e.End)
                ep = e;
            if (p.Down is { } dn && t >= dn.Start && t < dn.End)
                down = dn;
        }
        return (ep, down);
    }

    /// <summary>수지 로트 단차 (σ 단위). 마지막 로트 교체 시각부터 다음 교체까지 일정</summary>
    private static double LotStep(MachineDef m, DateTimeOffset t)
    {
        var d = DateOnly.FromDateTime(ToLocal(t));
        for (var i = 0; i < 12; i++)
        {
            var p = Plan(m, d.AddDays(-i));
            if (p.LotChangeAt is { } at && at <= t)
                return Gaussian(Rng($"lotstep|{m.Code}|{at.UtcTicks}")) * 0.22;
        }
        return 0;
    }

    // ---------------------------------------------------------------- 측정값

    public static double Sigma(MachineDef m, CtqDef c) => 2 * c.Tol / (6 * (c.Type == "WEIGHT" ? m.Cp + 0.25 : m.Cp));

    /// <summary>
    /// 부분군 측정값 n 개. 같은 (설비, CTQ, 시각) 이면 항상 같은 값.
    /// </summary>
    public static double[] Sample(MachineDef m, CtqDef c, DateTimeOffset t, string shift)
    {
        var sigma = Sigma(m, c);
        var hours = t.ToUnixTimeSeconds() / 3600.0;
        var ph = Stable($"phase|{m.Code}|{c.Code}") % 1000 / 1000.0 * Math.PI * 2;
        var isWeight = c.Type == "WEIGHT";
        var driftScale = isWeight ? 0.45 : 0.40;
        var drift = driftScale * (0.30 * Math.Sin(2 * Math.PI * hours / 31 + ph) + 0.20 * Math.Sin(2 * Math.PI * hours / 175 + ph * 1.7));
        var (ep, _) = At(m, t);
        var episode = ep is null ? 0 : (isWeight ? ep.WeightShift : ep.DimShift);
        var night = shift == "NIGHT" ? 0.10 : 0;
        var mean = c.Target + sigma * (m.Bias + drift + LotStep(m, t) * driftScale + episode + night);

        var r = Rng($"v|{m.Code}|{c.Code}|{t.UtcTicks}");
        var spike = r.NextDouble() < 0.003 ? (r.NextDouble() < 0.5 ? -1 : 1) * (isWeight ? 4.2 : 3.2) : 0;
        var values = new double[c.N];
        for (var i = 0; i < c.N; i++)
            values[i] = Math.Round(mean + sigma * (Gaussian(r) + spike), c.Dec, MidpointRounding.AwayFromZero);
        return values;
    }

    /// <summary>검사 사이(직전 2시간) 생산 수량에서 나온 불량. 이상 원인 구간이면 관련 유형이 늘어난다</summary>
    public static List<(string Code, int Qty, string? Reason)> Defects(MachineDef m, DateTimeOffset t, int producedSinceLast)
    {
        var r = Rng($"d|{m.Code}|{t.UtcTicks}");
        var (ep, _) = At(m, t);
        // 날마다 다른 불량률: 설비별 그날 컨디션(±30%) × 공장 전체 그날 요인(±15%, 월요일 기동 손실 +20%)
        var day = ToLocal(t).Date;
        var machineDay = Math.Exp(0.30 * Gaussian(Rng($"dd|{m.Code}|{day:yyyyMMdd}")));
        var plantDay = Math.Exp(0.15 * Gaussian(Rng($"pd|{day:yyyyMMdd}"))) * (day.DayOfWeek == DayOfWeek.Monday ? 1.2 : 1.0);
        var rate = m.DefectPct / 100.0 * machineDay * plantDay * (ep is null ? 1 : 2.6);
        var total = Poisson(r, producedSinceLast * rate);
        var weights = DefectCodes.Select(d =>
        {
            var w = d.Weight;
            if (m.Signature.Contains(d.Code)) w *= 4;
            if (ep is not null && ep.DefectBoost.Contains(d.Code)) w *= 10;
            return (d.Code, W: w);
        }).ToList();
        var sum = weights.Sum(w => w.W);
        var counts = new Dictionary<string, int>();
        for (var i = 0; i < total; i++)
        {
            var x = r.NextDouble() * sum;
            foreach (var (code, w) in weights)
            {
                if ((x -= w) <= 0) { counts[code] = counts.GetValueOrDefault(code) + 1; break; }
            }
        }
        return counts.Select(kv => (kv.Key, kv.Value, kv.Key == "AA" ? OtherReasons[r.Next(OtherReasons.Length)] : null)).ToList();
    }

    /// <summary>[from, to) 동안의 생산 수량 (비가동 제외, 가동률 92% 내외)</summary>
    public static int Produced(MachineDef m, DateTimeOffset from, DateTimeOffset to)
    {
        if (m.PartNo is null || to <= from)
            return 0;
        var minutes = (to - from).TotalMinutes;
        foreach (var day in Enumerable.Range(-1, (int)Math.Ceiling((to - from).TotalDays) + 2).Select(i => DateOnly.FromDateTime(ToLocal(from)).AddDays(i)))
        {
            if (Plan(m, day).Down is { } d)
            {
                var overlap = (Min(to, d.End) - Max(from, d.Start)).TotalMinutes;
                if (overlap > 0) minutes -= overlap;
            }
        }
        var eff = 0.90 + Stable($"eff|{m.Code}|{from.UtcTicks / TimeSpan.TicksPerHour}") % 50 / 1000.0;
        return (int)Math.Round(Math.Max(0, minutes) * 60 / m.CycleSec * m.Cavities * eff);
    }

    // ---------------------------------------------------------------- 알람 처리 메모

    public static (string Ack, string Close) AlarmNotes(string rule, Episode? ep, string machine, long alarmId)
    {
        var r = Rng($"note|{alarmId}");
        (string, string)? cause = ep?.Kind switch
        {
            EpisodeKind.CoolingWater => ((string, string)?)("Mold temp B-side 6°C above setting. Checking chiller.",
                                         "Chiller return valve was sticking. Valve cleaned, mold temp back to 40°C. Next 3 subgroups in control."),
            EpisodeKind.HeaterBand => ("Barrel zone 3 reading low. Maintenance called.",
                                       "Heater band zone 3 replaced. Weight recovered to center. Suspect parts (2 h) sorted, 0 NG."),
            EpisodeKind.WetResin => ("Silver streaks on parts. Dryer dew point checked: -18°C (spec -40°C).",
                                     "Dryer desiccant regenerated, resin re-dried 3 h. Silver streak gone. 46 pcs scrapped."),
            EpisodeKind.VentClog => ("Flash at parting line near vent 4. Weight high.",
                                     "Mold vents cleaned (PM pulled forward). Clamp force verified. Weight back to target."),
            _ => null,
        };
        if (cause is { } c)
            return c;
        return rule switch
        {
            "OUT_OF_SPEC" => ("Parts on hold. Re-measuring 5 pcs from the same shot.",
                              r.Next(2) == 0 ? "Re-measured 5 pcs: all in spec. Original reading was a gauge zero error. Gauge re-zeroed."
                                              : "Sorted 32 pcs from the lot, 2 NG scrapped. Process re-adjusted, next subgroup in spec."),
            "DEFECT_SURGE" => ("Defects increasing. Operator checking mold surface and gate.",
                               "Gate area polished and mold surface cleaned. Defects back to normal level."),
            "CPK_BELOW" => ("Reviewing yesterday's distribution with process engineering.",
                            $"Mold correction request MR-{2600 + alarmId % 400} issued to tooling. Containment: 100% check on {machine} until correction."),
            "DEFECT_RATE" => ("Defect rate review at morning meeting.",
                              "Top defect types reviewed. Countermeasure assigned to process engineering, follow-up in weekly quality meeting."),
            _ => (r.Next(3) == 0 ? "Single-shot outlier after short stop. Checking next shots." : "Checked last 5 shots. Watching next subgroup.",
                  r.Next(3) == 0 ? "Isolated point after machine restart. Next 5 subgroups in control. No action." :
                  r.Next(2) == 0 ? "Hold pressure adjusted 62 → 60 bar. Process back to center." : "Parts from the affected hour quarantined and checked, 0 NG. Process stable."),
        };
    }

    // ---------------------------------------------------------------- 난수 (결정적)

    public static int Stable(string s)
    {
        unchecked
        {
            var h = (int)2166136261;
            foreach (var ch in s)
                h = (h ^ ch) * 16777619;
            return h & 0x7FFFFFFF;
        }
    }

    public static Random Rng(string key) => new(Stable(key));

    public static double Gaussian(Random r)
    {
        var u1 = 1.0 - r.NextDouble();
        var u2 = r.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }

    private static int Poisson(Random r, double lambda)
    {
        if (lambda <= 0) return 0;
        if (lambda > 30) return Math.Max(0, (int)Math.Round(lambda + Math.Sqrt(lambda) * Gaussian(r)));
        var l = Math.Exp(-lambda);
        var k = 0;
        var p = 1.0;
        do { k++; p *= r.NextDouble(); } while (p > l);
        return k - 1;
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
}
