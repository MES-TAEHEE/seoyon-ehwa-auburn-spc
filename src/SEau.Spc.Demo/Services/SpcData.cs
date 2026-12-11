using SEau.Spc.Contracts;
using SEau.Spc.Demo.Data;
using SEau.Spc.Engine;

namespace SEau.Spc.Demo.Services;

/// <summary>관리도 스트림 데이터 읽기 (SPC 서비스·알람 평가 공용). Infrastructure/SpcData.cs 의 메모리판</summary>
internal static class SpcData
{
    internal sealed record CtqInfo(CtqDto Ctq, int PartId, string PartNo, string PlantCode)
    {
        public ChartType ChartType => ChartTypes.Parse(Ctq.ChartType);
    }

    internal sealed record StreamSubgroup(long InspectionId, DateTimeOffset InspectedAt, DateOnly ProductionDate, string ShiftCode,
        int MachineId, int? CavityNo, Subgroup Subgroup, bool AnyOutOfSpec);

    public static CtqDto ToDto(this CtqRow c) => new(c.CtqId, c.CtqCode, c.CtqName, c.CtqNameLocal, c.CtqType, c.Unit, c.DecimalPlaces, c.TargetValue,
        c.Lsl, c.Usl, c.SubgroupSize, c.ChartType, c.DataSource, c.PerCavity, c.DisplayOrder);

    public static CtqInfo LoadCtq(DemoDb db, string plantCode, int ctqId)
    {
        var c = db.Ctq(ctqId) ?? throw ApiException.NotFound("CTQ");
        var p = db.Part(c.PartId) ?? throw ApiException.NotFound("CTQ");
        return new CtqInfo(c.ToDto(), c.PartId, p.PartNo, plantCode);
    }

    /// <summary>
    /// 양산·유효 검사의 부분군. 시간 오름차순.
    /// takeLast 가 있으면 to 이전 최근 N 개 검사, 없으면 [from, to] 구간 전체.
    /// </summary>
    public static List<StreamSubgroup> LoadSubgroups(DemoDb db, int ctqId, int? machineId, int? cavityNo,
        DateTimeOffset? from, DateTimeOffset? to, int? takeLast)
    {
        var take = takeLast ?? 100_000;
        var picked = new List<InspectionRow>();
        // 최근 → 과거 순으로 훑는다 (검사 목록은 InspectedAt 오름차순)
        for (var k = db.Inspections.Count - 1; k >= 0 && picked.Count < take; k--)
        {
            var i = db.Inspections[k];
            if (to is { } t && i.InspectedAt > t)
                continue;
            if (from is { } f && i.InspectedAt < f)
                break;
            if (i.IsVoided || (machineId is { } mid && i.MachineId != mid) || !db.IsMass(i.ProductionType))
                continue;
            if (!i.Measurements.Any(m => m.CtqId == ctqId && (cavityNo is null || m.CavityNo == cavityNo)))
                continue;
            picked.Add(i);
        }

        var result = new List<StreamSubgroup>(picked.Count);
        foreach (var i in picked)
        {
            foreach (var g in i.Measurements.Where(m => m.CtqId == ctqId && (cavityNo is null || m.CavityNo == cavityNo)).GroupBy(m => m.CavityNo))
                result.Add(new StreamSubgroup(i.InspectionId, i.InspectedAt, i.ProductionDate, i.ShiftCode, i.MachineId, g.Key,
                    new Subgroup(g.Select(x => (double)x.Value).ToList()), g.Any(x => x.IsOutOfSpec)));
        }
        result.Sort((a, b) =>
        {
            var c = a.InspectedAt.CompareTo(b.InspectedAt);
            if (c != 0) return c;
            c = a.InspectionId.CompareTo(b.InspectionId);
            return c != 0 ? c : Nullable.Compare(a.CavityNo, b.CavityNo);
        });
        return result;
    }

    public static ControlLimitDto ToDto(this ControlLimitRow cl, DemoDb db) => new(cl.ControlLimitId, cl.CtqId, cl.MachineId, cl.CavityNo, cl.ChartType,
        cl.SubgroupSize, cl.CenterX, cl.UclX, cl.LclX, cl.CenterDispersion, cl.UclDispersion, cl.LclDispersion, cl.SigmaWithin, cl.Method, cl.Status,
        cl.BasisSubgroups, cl.BasisFrom, cl.BasisTo, cl.EffectiveFrom, cl.EffectiveTo, db.UserName(cl.ApprovedBy), cl.ApprovedAt, cl.Note);

    /// <summary>현재 적용 관리한계 (설비·캐비티 전용 > 공통)</summary>
    public static ControlLimitDto? LoadCurrentLimit(DemoDb db, int ctqId, int? machineId, int? cavityNo)
        => db.CurrentLimit(ctqId, machineId, cavityNo)?.ToDto(db);

    public static ControlLimitDto? LoadLimit(DemoDb db, int controlLimitId)
        => db.ControlLimits.FirstOrDefault(l => l.ControlLimitId == controlLimitId)?.ToDto(db);

    public static IReadOnlyList<ControlLimitDto> LoadLimits(DemoDb db, int ctqId)
        => db.ControlLimits.Where(l => l.CtqId == ctqId).OrderByDescending(l => l.CreatedAt).ThenByDescending(l => l.ControlLimitId)
            .Select(l => l.ToDto(db)).ToList();

    public static ControlLimits ToEngine(this ControlLimitDto l) => new(
        ChartTypes.Parse(l.ChartType), l.SubgroupSize,
        (double)l.CenterX, (double)l.UclX, (double)l.LclX,
        (double)l.CenterDispersion, (double)l.UclDispersion, (double)l.LclDispersion,
        (double)(l.SigmaWithin ?? 0), l.BasisSubgroups ?? 0);

    /// <summary>관리도 점 + 판정. I-MR 은 이동범위를 산포로 쓴다</summary>
    public static (List<ChartPoint> Points, RuleViolation[] Violations) Evaluate(ChartType type, IReadOnlyList<StreamSubgroup> stream, ControlLimits? limits, bool runRules)
    {
        List<ChartPoint> points;
        if (type == ChartType.IMR)
        {
            var x = stream.Select(s => s.Subgroup.Mean).ToList();
            var mr = ControlLimitCalculator.MovingRanges(x);
            points = x.Select((v, i) => new ChartPoint(v, mr[i])).ToList();
        }
        else
        {
            points = stream.Select(s => new ChartPoint(s.Subgroup.Mean, ControlLimitCalculator.Dispersion(type, s.Subgroup))).ToList();
        }
        var violations = limits is null
            ? new RuleViolation[points.Count]
            : RuleEvaluator.Evaluate(points, limits, new RuleOptions { EnableRunRules = runRules });
        return (points, violations);
    }

    public static decimal? Threshold(DemoDb db, string code, int? lineId, int? machineId, int? partId) => db.Threshold(code, lineId, machineId, partId);

    public static decimal? Dec(double? v) => Services.Dec.Of(v);

    public static decimal Dec(double v) => Services.Dec.Of(v);
}
