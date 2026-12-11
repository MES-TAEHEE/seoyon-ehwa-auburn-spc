using SEau.Spc.Contracts;
using SEau.Spc.Demo.Data;
using SEau.Spc.Engine;

namespace SEau.Spc.Demo.Services;

/// <summary>
/// 관리한계 산출·승인, 관리도·공정능력 조회 (FR-MD-03, FR-SPC-01~03, W-03·W-04). Infrastructure/SpcService.cs 의 메모리판
/// 관리한계 흐름: AUTO 산출 또는 MANUAL 입력 → DRAFT → 품질팀 승인(APPROVED, 이전 한계는 RETIRED)
/// </summary>
public sealed class SpcService(DemoDb db, DemoClock clock)
{
    private const int MaxChartPoints = 500;

    public Task<ControlLimitDto> CalculateDraftAsync(Actor actor, CalculateLimitRequest request, CancellationToken ct)
    {
        var ctq = SpcData.LoadCtq(db, actor.PlantCode, request.CtqId);
        var minimum = (int)(SpcData.Threshold(db, "MIN_SUBGROUPS_LIMIT", null, request.MachineId, ctq.PartId) ?? 25);
        var want = Math.Clamp(request.Subgroups ?? minimum, 2, 200);

        var stream = SpcData.LoadSubgroups(db, ctq.Ctq.CtqId, request.MachineId, request.CavityNo, null, request.UpTo, want);
        var usable = ctq.ChartType == ChartType.IMR ? stream : stream.Where(s => s.Subgroup.Count == ctq.Ctq.SubgroupSize).ToList();
        if (usable.Count < Math.Min(want, minimum))
            throw ApiException.Conflict($"Need {Math.Min(want, minimum)} complete mass-production subgroups; only {usable.Count} available.");

        var limits = ControlLimitCalculator.Calculate(ctq.ChartType, ctq.Ctq.SubgroupSize, usable.Select(s => s.Subgroup).ToList());
        var now = clock.UtcNow;
        var row = new ControlLimitRow
        {
            ControlLimitId = db.NextControlLimitId(),
            PartId = ctq.PartId,
            CtqId = ctq.Ctq.CtqId,
            MachineId = request.MachineId,
            CavityNo = (byte?)request.CavityNo,
            ChartType = ctq.Ctq.ChartType,
            SubgroupSize = (byte)ctq.Ctq.SubgroupSize,
            CenterX = SpcData.Dec(limits.CenterX),
            UclX = SpcData.Dec(limits.UclX),
            LclX = SpcData.Dec(limits.LclX),
            CenterDispersion = SpcData.Dec(limits.CenterDispersion),
            UclDispersion = SpcData.Dec(limits.UclDispersion),
            LclDispersion = SpcData.Dec(limits.LclDispersion),
            SigmaWithin = SpcData.Dec(limits.SigmaWithin),
            Method = "AUTO",
            BasisFrom = usable[0].InspectedAt,
            BasisTo = usable[^1].InspectedAt,
            BasisSubgroups = limits.SubgroupsUsed,
            EffectiveFrom = now,
            Status = "DRAFT",
            CreatedBy = actor.UserId,
            CreatedAt = now,
            Note = $"Auto: {limits.SubgroupsUsed} subgroups",
        };
        db.ControlLimits.Add(row);
        return Task.FromResult(row.ToDto(db));
    }

    public Task<ControlLimitDto> CreateManualDraftAsync(Actor actor, ManualLimitRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Note))
            throw new ApiException(400, ApiErrorCodes.ReasonRequired, "Enter the basis for manual limits (e.g. customer PPAP).");
        if (!(request.LclX <= request.CenterX && request.CenterX <= request.UclX)
            || !(0 <= request.LclDispersion && request.LclDispersion <= request.CenterDispersion && request.CenterDispersion <= request.UclDispersion))
            throw ApiException.Validation("Limits", "Limits must satisfy LCL ≤ CL ≤ UCL (dispersion LCL ≥ 0).");

        var ctq = SpcData.LoadCtq(db, actor.PlantCode, request.CtqId);
        var now = clock.UtcNow;
        var row = new ControlLimitRow
        {
            ControlLimitId = db.NextControlLimitId(),
            PartId = ctq.PartId,
            CtqId = request.CtqId,
            MachineId = request.MachineId,
            CavityNo = (byte?)request.CavityNo,
            ChartType = ctq.Ctq.ChartType,
            SubgroupSize = (byte)ctq.Ctq.SubgroupSize,
            CenterX = request.CenterX,
            UclX = request.UclX,
            LclX = request.LclX,
            CenterDispersion = request.CenterDispersion,
            UclDispersion = request.UclDispersion,
            LclDispersion = request.LclDispersion,
            SigmaWithin = request.SigmaWithin,
            Method = "MANUAL",
            EffectiveFrom = now,
            Status = "DRAFT",
            CreatedBy = actor.UserId,
            CreatedAt = now,
            Note = request.Note.Trim(),
        };
        db.ControlLimits.Add(row);
        return Task.FromResult(row.ToDto(db));
    }

    /// <summary>승인: 같은 스트림의 현재 한계를 종료(RETIRED)하고 이 한계를 적용</summary>
    public Task<ControlLimitDto> ApproveAsync(Actor actor, int controlLimitId, CancellationToken ct)
    {
        var draft = db.ControlLimits.FirstOrDefault(l => l.ControlLimitId == controlLimitId) ?? throw ApiException.NotFound("Control limit");
        if (draft.Status != "DRAFT")
            throw ApiException.Conflict("Only draft limits can be approved.");
        if (!SpcServiceQueries.IsOwnPlant(db, actor.PlantCode))
            throw ApiException.NotFound("Control limit");

        var now = clock.UtcNow;
        // 같은 스트림(CTQ·설비·캐비티 일치, NULL 은 NULL 끼리)의 현재 한계 종료
        foreach (var l in db.ControlLimits.Where(l => l.CtqId == draft.CtqId && l.Status == "APPROVED" && l.EffectiveTo is null
                                                       && l.MachineId == draft.MachineId && l.CavityNo == draft.CavityNo).ToList())
        {
            l.Status = "RETIRED";
            l.EffectiveTo = now;
        }
        draft.Status = "APPROVED";
        draft.ApprovedBy = actor.UserId;
        draft.ApprovedAt = now;
        draft.EffectiveFrom = now;
        return Task.FromResult(draft.ToDto(db));
    }

    public Task<IReadOnlyList<ControlLimitDto>> ListLimitsAsync(Actor actor, int ctqId, CancellationToken ct)
    {
        SpcData.LoadCtq(db, actor.PlantCode, ctqId);
        return Task.FromResult(SpcData.LoadLimits(db, ctqId));
    }

    /// <summary>관리도 데이터. 기간 미지정 시 최근 7일. 4M 이벤트 마커 포함 (FR-SPC-06)</summary>
    public Task<ChartResponse> GetChartAsync(Actor actor, int ctqId, int? machineId, int? cavityNo, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        var end = to ?? clock.UtcNow;
        var start = from ?? end.AddDays(-7);
        var ctq = SpcData.LoadCtq(db, actor.PlantCode, ctqId);
        var stream = SpcServiceQueries.LoadRange(db, ctqId, machineId, cavityNo, start, end);
        if (stream.Count > MaxChartPoints)
            stream = stream.Skip(stream.Count - MaxChartPoints).ToList();

        var limit = SpcData.LoadCurrentLimit(db, ctqId, machineId, cavityNo);
        var runRules = db.AlarmRules.FirstOrDefault(r => SpcServiceQueries.Eq(r.RuleCode, AlarmRules.RunRule))?.IsEnabled ?? false;
        var (points, violations) = SpcData.Evaluate(ctq.ChartType, stream, limit?.ToEngine(), runRules);

        var events = db.Events4M
            .Where(e => (machineId is null || e.MachineId == machineId) && (e.PartId is null || e.PartId == ctq.PartId)
                        && e.OccurredAt >= start && e.OccurredAt <= end)
            .OrderBy(e => e.OccurredAt)
            .Select(e => new Event4MDto(e.EventId, e.OccurredAt, e.Category, e.EventType, e.Description)).ToList();

        var dtoPoints = stream.Select((s, i) => new ChartPointDto(
            s.InspectionId, s.InspectedAt, s.ProductionDate, s.ShiftCode, s.Subgroup.Count,
            SpcData.Dec(points[i].X), SpcData.Dec(points[i].Dispersion), s.AnyOutOfSpec,
            violations[i].Split().Select(v => v.ToString()).ToList())).ToList();

        return Task.FromResult(new ChartResponse(ctq.Ctq, ctq.PartNo, machineId, cavityNo, limit, dtoPoints, events));
    }

    /// <summary>공정능력. σw 는 승인된 관리한계가 있으면 그 값, 없으면 기간 데이터로 추정</summary>
    public Task<CapabilityResponse> GetCapabilityAsync(Actor actor, int ctqId, int? machineId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        var end = to ?? clock.UtcNow;
        var start = from ?? end.AddDays(-30);
        var ctq = SpcData.LoadCtq(db, actor.PlantCode, ctqId);
        return Task.FromResult(Capability(db, ctq, machineId, start, end));
    }

    internal static CapabilityResponse Capability(DemoDb db, SpcData.CtqInfo ctq, int? machineId, DateTimeOffset start, DateTimeOffset end)
    {
        var stream = SpcServiceQueries.LoadRange(db, ctq.Ctq.CtqId, machineId, null, start, end);
        var subgroups = stream.Select(s => s.Subgroup).ToList();
        var limit = SpcData.LoadCurrentLimit(db, ctq.Ctq.CtqId, machineId, null);

        double? sigmaWithin = limit?.SigmaWithin is > 0 ? (double)limit.SigmaWithin.Value : null;
        var source = "CONTROL_LIMIT";
        if (sigmaWithin is null)
        {
            sigmaWithin = CapabilityCalculator.EstimateSigmaWithin(ctq.ChartType, ctq.Ctq.SubgroupSize, subgroups);
            source = sigmaWithin is null ? "NONE" : "ESTIMATED";
        }

        var lineId = machineId is null ? null : db.Machine(machineId)?.LineId;
        var target = SpcData.Threshold(db, "CPK_TARGET", lineId, machineId, ctq.PartId) ?? 1.00m;
        var warn = SpcData.Threshold(db, "CPK_WARN", lineId, machineId, ctq.PartId) ?? target;

        var c = CapabilityCalculator.Calculate(subgroups, (double?)ctq.Ctq.Lsl, (double?)ctq.Ctq.Usl, sigmaWithin);
        var status = CapabilityCalculator.Classify(c.Cpk, (double)target, (double)warn);
        var histogram = CapabilityCalculator.Histogram(subgroups.SelectMany(s => s.Values).ToList())
            .Select(b => new HistogramBinDto(SpcData.Dec(b.From), SpcData.Dec(b.To), b.Count)).ToList();

        return new CapabilityResponse(ctq.Ctq.CtqId, machineId, start, end, c.SampleCount, c.SubgroupCount,
            c.SampleCount == 0 ? null : SpcData.Dec(c.Mean), SpcData.Dec(c.SigmaWithin), SpcData.Dec(c.SigmaOverall),
            SpcData.Dec(c.Cp), SpcData.Dec(c.Cpk), SpcData.Dec(c.Pp), SpcData.Dec(c.Ppk), ctq.Ctq.Lsl, ctq.Ctq.Usl,
            target, warn, status.ToString().ToUpperInvariant(), source, histogram, ctq.Ctq);
    }
}

/// <summary>SPC·알람 서비스 공용 조회 도우미 (메모리 DB 전용)</summary>
internal static class SpcServiceQueries
{
    /// <summary>SQL 기본 collation 처럼 대소문자·뒤 공백 무시 비교</summary>
    public static bool Eq(string? a, string? b)
        => a is not null && b is not null && string.Equals(a.TrimEnd(), b.TrimEnd(), StringComparison.OrdinalIgnoreCase);

    /// <summary>데모 DB 는 공장 1개. 다른 공장 코드는 "없음"과 같다</summary>
    public static bool IsOwnPlant(DemoDb db, string plantCode) => Eq(db.Plant.PlantCode, plantCode);

    /// <summary>InspectedAt &gt; t 인 첫 검사 위치 (검사 목록은 InspectedAt 오름차순)</summary>
    public static int UpperBound(List<InspectionRow> list, DateTimeOffset t)
    {
        int lo = 0, hi = list.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (list[mid].InspectedAt <= t)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    /// <summary>
    /// SpcData.LoadSubgroups(from, to, takeLast: null) 와 같은 결과. to 위치를 이분 탐색으로 찾아 과거 구간 조회도 끝에서부터 훑지 않는다
    /// </summary>
    public static List<SpcData.StreamSubgroup> LoadRange(DemoDb db, int ctqId, int? machineId, int? cavityNo, DateTimeOffset from, DateTimeOffset to)
    {
        const int take = 100_000;
        var picked = new List<InspectionRow>();
        for (var k = UpperBound(db.Inspections, to) - 1; k >= 0 && picked.Count < take; k--)
        {
            var i = db.Inspections[k];
            if (i.InspectedAt < from)
                break;
            if (i.IsVoided || (machineId is { } mid && i.MachineId != mid) || !db.IsMass(i.ProductionType))
                continue;
            if (!i.Measurements.Any(m => m.CtqId == ctqId && (cavityNo is null || m.CavityNo == cavityNo)))
                continue;
            picked.Add(i);
        }

        var result = new List<SpcData.StreamSubgroup>(picked.Count);
        foreach (var i in picked)
        {
            foreach (var g in i.Measurements.Where(m => m.CtqId == ctqId && (cavityNo is null || m.CavityNo == cavityNo)).GroupBy(m => m.CavityNo))
                result.Add(new SpcData.StreamSubgroup(i.InspectionId, i.InspectedAt, i.ProductionDate, i.ShiftCode, i.MachineId, g.Key,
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
}
