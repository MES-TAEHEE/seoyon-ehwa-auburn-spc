using SEau.Spc.Contracts;
using SEau.Spc.Demo.Data;
using SEau.Spc.Engine;

namespace SEau.Spc.Demo.Services;

/// <summary>대시보드·화면 공용 조회 (W-01 5-Panel, 스트림 목록). Infrastructure/DashboardService.cs 의 메모리판</summary>
public sealed class DashboardService(DemoDb db, PlantCalendar calendar, DemoClock clock)
{
    /// <summary>Cpk 패널 기간: 생산일자 기준 최근 30일</summary>
    public const int CpkWindowDays = 30;

    public Task<IReadOnlyList<LineDto>> GetLinesAsync(string plantCode, CancellationToken ct)
    {
        IReadOnlyList<LineDto> list = db.Lines.Where(l => l.IsActive)
            .OrderBy(l => l.DisplayOrder).ThenBy(l => l.LineCode, StringComparer.OrdinalIgnoreCase)
            .Select(l => new LineDto(l.LineId, l.LineCode, l.LineName)).ToList();
        return Task.FromResult(list);
    }

    /// <summary>최근 N일 안에 양산 측정이 있는 스트림 (CTQ × 설비). 최근 검사 순</summary>
    public Task<IReadOnlyList<StreamDto>> GetStreamsAsync(string plantCode, int? lineId, int? machineId, int days, CancellationToken ct)
        => Task.FromResult(LoadStreams(db, lineId, machineId, clock.UtcNow.AddDays(-Math.Clamp(days, 1, 400))));

    public Task<DailyDashboardDto> GetDailyAsync(string plantCode, DateOnly? date, int? lineId, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var day = date ?? calendar.Resolve(now).ProductionDate;

        // KPI: 그날 유효 검사 (생산일자 기준)
        int defectQty = 0, inspectionCount = 0;
        var machines = new HashSet<int>();
        var byCodeQty = new Dictionary<string, int>();
        var byMachineQty = new Dictionary<int, int>();
        foreach (var i in ByProductionDate(db, day, day))
        {
            if (i.IsVoided || (lineId is not null && i.LineId != lineId))
                continue;
            inspectionCount++;
            machines.Add(i.MachineId);
            foreach (var d in i.Defects)
            {
                defectQty += d.Qty;
                // vDefectDaily: Qty > 0 만
                if (d.Qty > 0)
                {
                    byCodeQty[d.DefectCode] = byCodeQty.GetValueOrDefault(d.DefectCode) + d.Qty;
                    byMachineQty[i.MachineId] = byMachineQty.GetValueOrDefault(i.MachineId) + d.Qty;
                }
            }
        }
        var alarmsInLine = db.Alarms.Where(a => lineId is null || a.LineId == lineId).ToList();
        var kpi = new KpiDto(defectQty, inspectionCount, machines.Count,
            alarmsInLine.Count(a => a.RuleCode == "OUT_OF_CONTROL" && a.ProductionDate == day),
            alarmsInLine.Count(a => a.Status != "CLOSED"),
            alarmsInLine.Count(a => a.Status != "CLOSED" && a.Severity == "CRITICAL"));

        var byCode = byCodeQty.Select(kv => (kv.Key, db.DefectCodes.FirstOrDefault(c => c.DefectCode == kv.Key)?.NameEn ?? kv.Key, kv.Value));
        // 설비 마스터와 내부 조인
        var byMachine = byMachineQty
            .Select(kv => (Machine: db.Machine(kv.Key), Qty: kv.Value))
            .Where(x => x.Machine is not null)
            .Select(x => (x.Machine!.MachineId.ToString(), x.Machine.MachineCode, x.Qty));

        var alarmList = alarmsInLine
            .OrderBy(a => a.Status == "CLOSED" ? 1 : 0).ThenByDescending(a => a.OccurredAt).ThenByDescending(a => a.AlarmId)
            .Take(15)
            .Select(a => AlarmSummary(db, a))
            .OfType<AlarmSummaryDto>()
            .ToList();

        // Cpk 패널: 최근 30일 스트림. 계산 기준은 공정능력 화면(W-04)과 같다
        // 지난 날짜를 보면 그날 끝(UTC 기준 다음날 0시, 교대 오차 수 시간 허용)까지의 30일
        var cpkTo = date is null || day >= DateOnly.FromDateTime(now.UtcDateTime) ? now : new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var cpkFrom = cpkTo.AddDays(-CpkWindowDays);
        var streams = LoadStreams(db, lineId, null, cpkFrom);
        var subgroups = CollectSubgroups(db, streams.Select(s => (s.CtqId, s.MachineId)), cpkFrom, cpkTo);
        var cpk = new List<CpkRowDto>();
        foreach (var s in streams)
        {
            var ctq = SpcData.LoadCtq(db, plantCode, s.CtqId);
            var (count, value, status) = Capability(db, ctq, s.MachineId, subgroups[(s.CtqId, s.MachineId)].Select(x => x.Subgroup).ToList());
            cpk.Add(new CpkRowDto(s.CtqId, s.CtqCode, s.PartNo, s.MachineId, s.MachineCode, count, value, status));
        }

        var rotate = SpcData.Threshold(db, "TV_ROTATE_SEC", lineId, null, null);
        var cpkTarget = SpcData.Threshold(db, "CPK_TARGET", lineId, null, null) ?? 1.00m;
        var result = new DailyDashboardDto(day, lineId, now, kpi,
            Pareto(byCode, int.MaxValue), Pareto(byMachine, 5),
            cpk.OrderBy(c => c.Status switch { "CRITICAL" => 0, "WARNING" => 1, "GOOD" => 2, _ => 3 }).ThenBy(c => c.Cpk ?? decimal.MaxValue).ToList(),
            alarmList, streams, (int)(rotate ?? 30), cpkTarget);
        return Task.FromResult(result);
    }

    /// <summary>수량 내림차순 + 누적 비율. top 이 있으면 상위 N 개만 (비율은 전체 기준)</summary>
    internal static List<ParetoItemDto> Pareto(IEnumerable<(string Key, string Label, int Qty)> rows, int top)
    {
        var list = rows.Where(r => r.Qty > 0).OrderByDescending(r => r.Qty).ThenBy(r => r.Key).ToList();
        var total = list.Sum(r => (decimal)r.Qty);
        var cumulative = 0m;
        var result = new List<ParetoItemDto>();
        foreach (var r in list.Take(top))
        {
            cumulative += r.Qty;
            result.Add(new ParetoItemDto(r.Key, r.Label, r.Qty, Math.Round(r.Qty * 100m / total, 1), Math.Round(cumulative * 100m / total, 1)));
        }
        return result;
    }

    // ---------------------------------------------------------------- 공용 (AnalyticsService 도 쓴다)

    /// <summary>InspectedAt >= t 인 첫 검사 위치 (검사 목록은 InspectedAt 오름차순)</summary>
    internal static int LowerBound(DemoDb db, DateTimeOffset t)
    {
        int lo = 0, hi = db.Inspections.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (db.Inspections[mid].InspectedAt < t)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    /// <summary>
    /// 생산일자 [from, to] 검사 (무효 포함). 생산일자는 검사 시각과 거의 맞으므로
    /// UTC 로 앞 2일·뒤 3일 여유를 둔 구간만 훑고 ProductionDate 로 거른다
    /// </summary>
    internal static IEnumerable<InspectionRow> ByProductionDate(DemoDb db, DateOnly from, DateOnly to)
    {
        var start = new DateTimeOffset(from.AddDays(-2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = new DateTimeOffset(to.AddDays(3).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        for (var k = LowerBound(db, start); k < db.Inspections.Count; k++)
        {
            var i = db.Inspections[k];
            if (i.InspectedAt >= end)
                yield break;
            if (i.ProductionDate >= from && i.ProductionDate <= to)
                yield return i;
        }
    }

    /// <summary>
    /// 여러 스트림 (CTQ × 설비) 의 부분군을 한 번에. SpcData.LoadSubgroups(ctq, machine, null, from, to, null) 와 같은 결과
    /// (양산·유효, [from, to], 캐비티별 부분군, 시각·검사·캐비티 순)
    /// </summary>
    internal static Dictionary<(int CtqId, int MachineId), List<SpcData.StreamSubgroup>> CollectSubgroups(DemoDb db,
        IEnumerable<(int CtqId, int MachineId)> keys, DateTimeOffset from, DateTimeOffset to)
    {
        var result = new Dictionary<(int CtqId, int MachineId), List<SpcData.StreamSubgroup>>();
        var ctqsByMachine = new Dictionary<int, HashSet<int>>();
        foreach (var key in keys)
        {
            result.TryAdd(key, []);
            if (!ctqsByMachine.TryGetValue(key.MachineId, out var set))
                ctqsByMachine[key.MachineId] = set = [];
            set.Add(key.CtqId);
        }
        if (result.Count == 0)
            return result;

        var mass = new Dictionary<string, bool>();
        for (var k = LowerBound(db, from); k < db.Inspections.Count; k++)
        {
            var i = db.Inspections[k];
            if (i.InspectedAt > to)
                break;
            if (i.IsVoided || !ctqsByMachine.TryGetValue(i.MachineId, out var ctqs))
                continue;
            if (!mass.TryGetValue(i.ProductionType, out var isMass))
                mass[i.ProductionType] = isMass = db.IsMass(i.ProductionType);
            if (!isMass)
                continue;
            foreach (var g in i.Measurements.Where(m => ctqs.Contains(m.CtqId)).GroupBy(m => (m.CtqId, m.CavityNo)))
                result[(g.Key.CtqId, i.MachineId)].Add(new SpcData.StreamSubgroup(i.InspectionId, i.InspectedAt, i.ProductionDate, i.ShiftCode, i.MachineId,
                    g.Key.CavityNo, new Subgroup(g.Select(x => (double)x.Value).ToList()), g.Any(x => x.IsOutOfSpec)));
        }
        foreach (var list in result.Values)
        {
            list.Sort((a, b) =>
            {
                var c = a.InspectedAt.CompareTo(b.InspectedAt);
                if (c != 0) return c;
                c = a.InspectionId.CompareTo(b.InspectionId);
                return c != 0 ? c : Nullable.Compare(a.CavityNo, b.CavityNo);
            });
        }
        return result;
    }

    /// <summary>SpcService.CapabilityAsync 의 부분군 수·Cpk·판정 부분 (σw 는 승인 한계 > 기간 추정)</summary>
    private static (int SubgroupCount, decimal? Cpk, string Status) Capability(DemoDb db, SpcData.CtqInfo ctq, int machineId, IReadOnlyList<Subgroup> subgroups)
    {
        var limit = SpcData.LoadCurrentLimit(db, ctq.Ctq.CtqId, machineId, null);
        double? sigmaWithin = limit?.SigmaWithin is > 0 ? (double)limit.SigmaWithin.Value : null;
        sigmaWithin ??= CapabilityCalculator.EstimateSigmaWithin(ctq.ChartType, ctq.Ctq.SubgroupSize, subgroups);

        var lineId = db.Machine(machineId)?.LineId;
        var target = SpcData.Threshold(db, "CPK_TARGET", lineId, machineId, ctq.PartId) ?? 1.00m;
        var warn = SpcData.Threshold(db, "CPK_WARN", lineId, machineId, ctq.PartId) ?? target;

        var c = CapabilityCalculator.Calculate(subgroups, (double?)ctq.Ctq.Lsl, (double?)ctq.Ctq.Usl, sigmaWithin);
        var status = CapabilityCalculator.Classify(c.Cpk, (double)target, (double)warn);
        return (c.SubgroupCount, SpcData.Dec(c.Cpk), status.ToString().ToUpperInvariant());
    }

    /// <summary>AlarmService.LoadSummaryAsync (알람 규칙과 내부 조인: 규칙이 없으면 null)</summary>
    private static AlarmSummaryDto? AlarmSummary(DemoDb db, AlarmRow a)
    {
        var rule = db.AlarmRules.FirstOrDefault(r => r.RuleCode == a.RuleCode);
        if (rule is null)
            return null;
        return new AlarmSummaryDto(a.AlarmId, a.AlarmGuid, a.RuleCode, rule.NameEn, a.Severity, a.Status, a.OccurredAt,
            db.Line(a.LineId)?.LineCode, db.Machine(a.MachineId)?.MachineCode, db.Part(a.PartId)?.PartNo, db.Ctq(a.CtqId)?.CtqCode,
            a.DefectCode, a.InspectionId, a.ObservedValue, a.LimitValue, a.Message, db.UserName(a.AssigneeUserId));
    }

    /// <summary>vSubgroup 을 (CTQ, 설비) 로 묶은 스트림 목록. since 이후 검사만</summary>
    private static IReadOnlyList<StreamDto> LoadStreams(DemoDb db, int? lineId, int? machineId, DateTimeOffset since)
    {
        // (CtqId, MachineId) → (부분군 수, 최근 검사 시각)
        var agg = new Dictionary<(int CtqId, int MachineId), (int Count, DateTimeOffset LastAt)>();
        var mass = new Dictionary<string, bool>();
        var seen = new HashSet<(int, byte?)>();
        for (var k = LowerBound(db, since); k < db.Inspections.Count; k++)
        {
            var i = db.Inspections[k];
            if (i.IsVoided || (lineId is not null && i.LineId != lineId) || (machineId is not null && i.MachineId != machineId))
                continue;
            if (!mass.TryGetValue(i.ProductionType, out var isMass))
                mass[i.ProductionType] = isMass = db.IsMass(i.ProductionType);
            if (!isMass)
                continue;
            // 부분군 = 검사 × CTQ × 캐비티
            seen.Clear();
            foreach (var m in i.Measurements)
            {
                if (!seen.Add((m.CtqId, m.CavityNo)))
                    continue;
                var key = (m.CtqId, i.MachineId);
                agg[key] = agg.TryGetValue(key, out var a)
                    ? (a.Count + 1, i.InspectedAt > a.LastAt ? i.InspectedAt : a.LastAt)
                    : (1, i.InspectedAt);
            }
        }

        var rows = new List<(StreamDto Dto, int LineOrder, int MachineOrder, string MachineCode, string PartNo, int CtqOrder)>();
        foreach (var ((ctqId, mid), a) in agg)
        {
            var c = db.Ctq(ctqId);
            var p = c is null ? null : db.Part(c.PartId);
            var mc = db.Machine(mid);
            var l = mc is null ? null : db.Line(mc.LineId);
            if (c is null || p is null || mc is null || l is null)
                continue;
            var hasLimit = db.CurrentLimit(c.CtqId, mc.MachineId, null) is not null;
            rows.Add((new StreamDto(c.CtqId, c.CtqCode, c.CtqName, c.Unit, c.ChartType, p.PartId, p.PartNo, mc.MachineId, mc.MachineCode,
                l.LineId, l.LineCode, a.Count, a.LastAt, hasLimit), l.DisplayOrder, mc.DisplayOrder, mc.MachineCode, p.PartNo, c.DisplayOrder));
        }
        return rows.OrderBy(r => r.LineOrder).ThenBy(r => r.MachineOrder)
            .ThenBy(r => r.MachineCode, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.PartNo, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.CtqOrder)
            .Select(r => r.Dto).ToList();
    }
}
