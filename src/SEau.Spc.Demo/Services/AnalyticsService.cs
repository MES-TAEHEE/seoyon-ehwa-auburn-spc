using SEau.Spc.Contracts;
using SEau.Spc.Demo.Data;
using SEau.Spc.Engine;

namespace SEau.Spc.Demo.Services;

/// <summary>
/// 기간 분석: 다차원 파레토(W-05), 불량률 실적(W-06), 월 단위 대시보드(W-02). Infrastructure/AnalyticsService.cs 의 메모리판.
/// 불량 집계는 spc.vDefectDaily(무효 제외, 수량 &gt; 0)와 같은 묶음을 메모리에서 만들어 화면 차원으로 묶는다.
/// </summary>
public sealed class AnalyticsService(DemoDb db, PlantCalendar calendar, DemoClock clock)
{
    /// <summary>한 번에 조회할 수 있는 최대 기간 (일)</summary>
    public const int MaxRangeDays = 400;

    // ---------------------------------------------------------------- 파레토 (W-05)

    public Task<ParetoResponse> GetParetoAsync(string plantCode, string dimension, DefectFilter filter, CancellationToken ct)
    {
        if (!ParetoDimensions.IsValid(dimension))
            throw ApiException.Validation(nameof(dimension), $"Dimension must be one of {string.Join(", ", ParetoDimensions.All)}.");
        Validate(filter);

        var rows = LoadDefectRows(filter);
        var names = LoadNames();

        var grouped = rows.GroupBy(r => Key(dimension, r))
            .Select(g => (g.Key, Label: Label(dimension, g.Key, names), Qty: g.Sum(r => r.DefectQty)));
        var items = dimension == ParetoDimensions.Date
            ? Chronological(grouped)
            : DashboardService.Pareto(grouped, int.MaxValue);

        var types = TypeIsMass();
        var inspections = 0;
        // 사유 묶음: (코드, LOWER(TRIM(사유)))
        var reasonGroups = new Dictionary<(string Code, string Key), ReasonAcc>();
        var requiresReason = db.DefectCodes.Where(c => c.RequiresReason).Select(c => c.DefectCode).ToHashSet();
        foreach (var i in DashboardService.ByProductionDate(db, filter.From, filter.To))
        {
            if (!InspectionMatches(i, filter, types))
                continue;
            inspections++;
            foreach (var d in i.Defects)
            {
                if (d.Qty <= 0 || d.Reason is null || !requiresReason.Contains(d.DefectCode)
                    || (filter.DefectCode is not null && d.DefectCode != filter.DefectCode))
                    continue;
                var key = (d.DefectCode, d.Reason.Trim(' ').ToLowerInvariant());
                if (!reasonGroups.TryGetValue(key, out var acc))
                    reasonGroups[key] = acc = new ReasonAcc { Reason = d.Reason, FirstDate = i.ProductionDate, LastDate = i.ProductionDate };
                if (string.CompareOrdinal(d.Reason, acc.Reason) < 0)
                    acc.Reason = d.Reason;
                acc.EntryCount++;
                acc.Qty += d.Qty;
                if (i.ProductionDate < acc.FirstDate) acc.FirstDate = i.ProductionDate;
                if (i.ProductionDate > acc.LastDate) acc.LastDate = i.ProductionDate;
            }
        }
        var reasons = reasonGroups
            .OrderByDescending(kv => kv.Value.Qty).ThenByDescending(kv => kv.Value.EntryCount)
            .Select(kv => new OtherReasonDto(kv.Key.Code, kv.Value.Reason.Trim(), kv.Value.EntryCount, kv.Value.Qty, kv.Value.FirstDate, kv.Value.LastDate))
            .ToList();

        return Task.FromResult(new ParetoResponse(dimension, filter, items.Sum(i => i.Qty), inspections, items, reasons));
    }

    // ---------------------------------------------------------------- 불량률 (W-06)

    public Task<DefectRateResponse> GetDefectRateAsync(string plantCode, DefectFilter filter, string granularity, string breakdown, CancellationToken ct)
    {
        Validate(filter);
        granularity = granularity?.ToUpperInvariant() == "MONTH" ? "MONTH" : "DAY";
        if (!DefectRateBreakdowns.IsValid(breakdown))
            throw ApiException.Validation(nameof(breakdown), $"Breakdown must be one of {string.Join(", ", DefectRateBreakdowns.All)}.");
        // 불량률은 양산 기준 (생산실적이 양산 수량). 코드 필터는 분자만 거른다
        filter = filter with { MassOnly = true };

        var defects = LoadDefectRows(filter);
        var output = db.Outputs.Where(o => o.ProductionDate >= filter.From && o.ProductionDate <= filter.To
                && (filter.LineId is null || o.LineId == filter.LineId) && (filter.MachineId is null || o.MachineId == filter.MachineId)
                && (filter.PartId is null || o.PartId == filter.PartId) && (filter.ShiftCode is null || o.ShiftCode == filter.ShiftCode))
            .ToList();
        var names = LoadNames();

        DateOnly Period(DateOnly d) => granularity == "MONTH" ? new DateOnly(d.Year, d.Month, 1) : d;

        // 추이: 기간의 모든 날(월)을 빈 값까지 채운다
        var periods = new List<DateOnly>();
        for (var d = filter.From; d <= filter.To; d = d.AddDays(1))
        {
            var p = Period(d);
            if (periods.Count == 0 || periods[^1] != p)
                periods.Add(p);
        }
        var producedBy = new Dictionary<DateOnly, (int Qty, int Rows)>();
        foreach (var o in output)
        {
            var p = Period(o.ProductionDate);
            var cur = producedBy.GetValueOrDefault(p);
            producedBy[p] = (cur.Qty + o.ProducedQty, cur.Rows + 1);
        }
        var defectBy = new Dictionary<DateOnly, int>();
        foreach (var r in defects)
            defectBy[Period(r.Day)] = defectBy.GetValueOrDefault(Period(r.Day)) + r.DefectQty;
        var trend = periods.Select(p =>
            {
                var o = producedBy.GetValueOrDefault(p);
                return Point(p, o.Qty, defectBy.GetValueOrDefault(p), o.Rows > 0);
            })
            .ToList();

        // 구분별 표 (불량 키 먼저, 그다음 실적 키 순서로 등장 순서 유지)
        var accs = new Dictionary<string, RateAcc>();
        var order = new List<string>();
        RateAcc Acc(string k)
        {
            if (!accs.TryGetValue(k, out var a))
            {
                accs[k] = a = new RateAcc();
                order.Add(k);
            }
            return a;
        }
        foreach (var r in defects)
        {
            var a = Acc(RateKey(breakdown, r.Day, r.ShiftCode, r.LineId, r.MachineId, r.PartId));
            a.DefectQty += r.DefectQty;
            a.ByCode[r.DefectCode] = a.ByCode.GetValueOrDefault(r.DefectCode) + r.DefectQty;
        }
        foreach (var o in output)
        {
            var a = Acc(RateKey(breakdown, o.ProductionDate, o.ShiftCode, o.LineId, o.MachineId, o.PartId));
            a.Produced += o.ProducedQty;
            a.OutputRows++;
        }
        var rows = order.Select(k =>
            {
                var a = accs[k];
                return new DefectRateRowDto(k, RateLabel(breakdown, k, names), a.Produced, a.DefectQty, Rate(a.Produced, a.DefectQty, a.OutputRows > 0),
                    a.OutputRows == 0, a.ByCode);
            })
            .OrderBy(r => breakdown == DefectRateBreakdowns.Date ? r.Key : null)
            .ThenByDescending(r => breakdown == DefectRateBreakdowns.Date ? 0 : r.RatePct ?? -1)
            .ThenByDescending(r => r.DefectQty)
            .ThenBy(r => r.Label)
            .ToList();

        var codes = defects.GroupBy(r => r.DefectCode)
            .OrderByDescending(g => g.Sum(r => r.DefectQty)).ThenBy(g => g.Key)
            .Select(g => new DefectCodeRefDto(g.Key, names.Codes.GetValueOrDefault(g.Key, g.Key)))
            .ToList();

        var total = Point(filter.From, output.Sum(o => o.ProducedQty), defects.Sum(r => r.DefectQty), output.Count > 0);
        var target = SpcData.Threshold(db, "DEFECT_RATE_TARGET", filter.LineId, filter.MachineId, filter.PartId);
        var notes = LoadNotes(filter.From, filter.To, filter.LineId);
        return Task.FromResult(new DefectRateResponse(filter, granularity, breakdown, target, total, trend, rows, codes, notes));
    }

    /// <summary>특이사항 메모 저장 (생산일자 × 라인 1건, 빈 문자열이면 삭제)</summary>
    public Task<ReportNoteDto?> SaveNoteAsync(Actor actor, ReportNoteRequest request, CancellationToken ct)
    {
        var text = request.Note?.Trim() ?? "";
        if (text.Length > 1000)
            throw ApiException.Validation(nameof(request.Note), "Note must be 1000 characters or fewer.");
        if (text.Length == 0)
        {
            db.ReportNotes.RemoveAll(n => n.ProductionDate == request.ProductionDate && n.LineId == request.LineId);
            return Task.FromResult<ReportNoteDto?>(null);
        }
        var now = clock.UtcNow;
        var note = db.ReportNotes.FirstOrDefault(n => n.ProductionDate == request.ProductionDate && n.LineId == request.LineId);
        if (note is null)
        {
            db.ReportNotes.Add(new ReportNoteRow
            {
                ReportNoteId = db.NextReportNoteId(),
                ProductionDate = request.ProductionDate,
                LineId = request.LineId,
                Note = text,
                UpdatedBy = actor.UserId,
                UpdatedAt = now,
            });
        }
        else
        {
            note.Note = text;
            note.UpdatedBy = actor.UserId;
            note.UpdatedAt = now;
        }
        return Task.FromResult<ReportNoteDto?>(LoadNotes(request.ProductionDate, request.ProductionDate, request.LineId)
            .First(n => n.LineId == request.LineId));
    }

    // ---------------------------------------------------------------- 월 단위 (W-02)

    public Task<MonthlyDashboardDto> GetMonthlyAsync(string plantCode, int? year, int? month, int? lineId, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var today = calendar.Resolve(now).ProductionDate;
        var y = year ?? today.Year;
        var m = month ?? today.Month;
        if (m is < 1 or > 12 || y is < 2000 or > 2100)
            throw ApiException.Validation(nameof(month), "Month is out of range.");
        var first = new DateOnly(y, m, 1);
        var last = first.AddMonths(1).AddDays(-1);
        var lastShown = last > today ? today : last;     // 이번 달은 오늘까지
        var days = new List<DateOnly>();
        for (var d = first; d <= lastShown; d = d.AddDays(1))
            days.Add(d);

        var names = LoadNames();
        var filter = new DefectFilter(first, last, lineId, MassOnly: true);
        var defects = LoadDefectRows(filter);
        var output = db.Outputs.Where(o => o.ProductionDate >= first && o.ProductionDate <= last && (lineId is null || o.LineId == lineId)).ToList();

        // 일자별 불량률 + 월 누적
        var producedByDay = new Dictionary<DateOnly, (int Qty, int Rows)>();
        foreach (var o in output)
        {
            var cur = producedByDay.GetValueOrDefault(o.ProductionDate);
            producedByDay[o.ProductionDate] = (cur.Qty + o.ProducedQty, cur.Rows + 1);
        }
        var defectByDay = new Dictionary<DateOnly, int>();
        foreach (var r in defects)
            defectByDay[r.Day] = defectByDay.GetValueOrDefault(r.Day) + r.DefectQty;
        var rate = new List<DailyRateDto>();
        int cumProduced = 0, cumDefect = 0;
        var anyOutput = false;
        foreach (var d in days)
        {
            var o = producedByDay.GetValueOrDefault(d);
            var dayProduced = o.Qty;
            var dayDefects = defectByDay.GetValueOrDefault(d);
            var hasOutput = o.Rows > 0;
            anyOutput |= hasOutput;
            cumProduced += dayProduced;
            cumDefect += dayDefects;
            rate.Add(new DailyRateDto(d, dayProduced, dayDefects, Rate(dayProduced, dayDefects, hasOutput), Rate(cumProduced, cumDefect, anyOutput), !hasOutput));
        }

        // 일자별 Cpk (스트림 × 날짜). 하루 부분군이 적으면 UNKNOWN
        var cpkTarget = SpcData.Threshold(db, "CPK_TARGET", lineId, null, null) ?? 1.00m;
        var cpkWarn = SpcData.Threshold(db, "CPK_WARN", lineId, null, null) ?? cpkTarget;

        // vSubgroup: 생산일자가 이번 달인 양산·유효 검사의 (CTQ, 설비)
        var types = TypeIsMass();
        var streamKeys = new HashSet<(int CtqId, int MachineId)>();
        foreach (var i in DashboardService.ByProductionDate(db, first, last))
        {
            if (i.IsVoided || !types.TryGetValue(i.ProductionType, out var isMass) || !isMass || (lineId is not null && i.LineId != lineId))
                continue;
            foreach (var x in i.Measurements)
                streamKeys.Add((x.CtqId, i.MachineId));
        }
        var streams = streamKeys
            .Select(k =>
            {
                var c = db.Ctq(k.CtqId);
                var p = c is null ? null : db.Part(c.PartId);
                var mc = db.Machine(k.MachineId);
                var l = mc is null ? null : db.Line(mc.LineId);
                return (k.CtqId, k.MachineId, c, p, mc, l);
            })
            .Where(s => s.c is not null && s.p is not null && s.mc is not null && s.l is not null)
            .OrderBy(s => s.l!.DisplayOrder).ThenBy(s => s.mc!.DisplayOrder).ThenBy(s => s.mc!.MachineCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.p!.PartNo, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.c!.DisplayOrder)
            .Select(s => (s.CtqId, s.MachineId, s.c!.CtqCode, s.p!.PartNo, s.mc!.MachineCode, s.l!.LineCode))
            .ToList();

        // 생산일자 경계(교대)를 넉넉히 덮도록 UTC 로 앞뒤 하루씩 더 읽고 ProductionDate 로 거른다 (스트림 전체를 한 번에 읽는다)
        var from = new DateTimeOffset(first.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var to = new DateTimeOffset(last.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var allSubgroups = DashboardService.CollectSubgroups(db, streams.Select(s => (s.CtqId, s.MachineId)), from, to);

        var trend = new List<CpkTrendRowDto>();
        foreach (var s in streams)
        {
            var ctq = SpcData.LoadCtq(db, plantCode, s.CtqId);
            var subgroups = allSubgroups[(s.CtqId, s.MachineId)].Where(x => x.ProductionDate >= first && x.ProductionDate <= last).ToList();
            var limit = SpcData.LoadCurrentLimit(db, s.CtqId, s.MachineId, null);
            var sTarget = SpcData.Threshold(db, "CPK_TARGET", lineId, s.MachineId, ctq.PartId) ?? cpkTarget;
            var sWarn = SpcData.Threshold(db, "CPK_WARN", lineId, s.MachineId, ctq.PartId) ?? sTarget;

            (decimal? Cpk, string Status) Cap(IReadOnlyList<Subgroup> list)
            {
                if (list.Count < MinSubgroupsPerDay)
                    return (null, "UNKNOWN");
                double? sigma = limit?.SigmaWithin is > 0 ? (double)limit.SigmaWithin.Value : CapabilityCalculator.EstimateSigmaWithin(ctq.ChartType, ctq.Ctq.SubgroupSize, list);
                var c = CapabilityCalculator.Calculate(list, (double?)ctq.Ctq.Lsl, (double?)ctq.Ctq.Usl, sigma);
                return (SpcData.Dec(c.Cpk), CapabilityCalculator.Classify(c.Cpk, (double)sTarget, (double)sWarn).ToString().ToUpperInvariant());
            }

            var byDay = subgroups.ToLookup(x => x.ProductionDate, x => x.Subgroup);
            var perDay = days.Select(d =>
            {
                var list = byDay[d].ToList();
                var (cpk, status) = Cap(list);
                return new CpkDayDto(d, list.Count, cpk, status);
            }).ToList();
            var whole = Cap(subgroups.Select(x => x.Subgroup).ToList());
            trend.Add(new CpkTrendRowDto(s.CtqId, s.CtqCode, s.PartNo, s.MachineId, s.MachineCode, s.LineCode, subgroups.Count, whole.Cpk, whole.Status, perDay));
        }

        // 파레토 (월)
        var defectPareto = DashboardService.Pareto(defects.GroupBy(r => r.DefectCode)
            .Select(g => (g.Key, names.Codes.GetValueOrDefault(g.Key, g.Key), g.Sum(r => r.DefectQty))), 10);
        var machinePareto = DashboardService.Pareto(defects.GroupBy(r => r.MachineId)
            .Select(g => (g.Key.ToString(), names.Machines.GetValueOrDefault(g.Key, g.Key.ToString()), g.Sum(r => r.DefectQty))), 10);

        // 12개월 알람 추이 (보는 달 포함 이전 11개월)
        var trendFrom = first.AddMonths(-11);
        var alarmRows = db.Alarms
            .Where(a => a.ProductionDate is { } pd && pd >= trendFrom && pd <= last && (lineId is null || a.LineId == lineId))
            .GroupBy(a => (Y: a.ProductionDate!.Value.Year, M: a.ProductionDate!.Value.Month, a.RuleCode))
            .Select(g => (g.Key.Y, g.Key.M, g.Key.RuleCode, N: g.Count()))
            .ToList();
        var alarmTrend = Enumerable.Range(0, 12).Select(i => first.AddMonths(i - 11)).Select(p =>
        {
            var byRule = alarmRows.Where(r => r.Y == p.Year && r.M == p.Month).ToDictionary(r => r.RuleCode, r => r.N);
            return new AlarmMonthDto(p.Year, p.Month, byRule.Values.Sum(), byRule);
        }).ToList();
        var ruleNames = db.AlarmRules.ToDictionary(r => r.RuleCode, r => r.NameEn);

        var allFilter = filter with { MassOnly = false };
        var inspections = DashboardService.ByProductionDate(db, first, last).Count(i => InspectionMatches(i, allFilter, types));
        var produced = output.Sum(o => o.ProducedQty);
        var defectTotal = defects.Sum(r => r.DefectQty);
        var kpi = new MonthKpiDto(produced, defectTotal, Rate(produced, defectTotal, output.Count > 0), inspections,
            alarmTrend[^1].Total, trend.Count(t => t.MonthStatus == "CRITICAL"), trend.Count);
        var rateTarget = SpcData.Threshold(db, "DEFECT_RATE_TARGET", lineId, null, null);

        return Task.FromResult(new MonthlyDashboardDto(y, m, lineId, now, cpkTarget, cpkWarn, rateTarget, kpi, days, trend, rate,
            defectPareto, machinePareto, alarmTrend, ruleNames));
    }

    /// <summary>하루 Cpk 를 계산하는 최소 부분군 수 (이보다 적으면 UNKNOWN)</summary>
    public const int MinSubgroupsPerDay = 5;

    // ---------------------------------------------------------------- 공용

    /// <summary>생산 구분 → 양산 여부 (spc.ProductionTypeCode 와 내부 조인: 없는 구분은 제외)</summary>
    private Dictionary<string, bool> TypeIsMass() => db.ProductionTypes.ToDictionary(p => p.ProductionType, p => p.IsMass);

    /// <summary>InspectionWhere (생산일자 구간은 호출 쪽에서 거른다)</summary>
    private static bool InspectionMatches(InspectionRow i, DefectFilter f, Dictionary<string, bool> types)
        => !i.IsVoided
           && types.TryGetValue(i.ProductionType, out var isMass) && (!f.MassOnly || isMass)
           && (f.LineId is null || i.LineId == f.LineId) && (f.MachineId is null || i.MachineId == f.MachineId)
           && (f.PartId is null || i.PartId == f.PartId) && (f.ShiftCode is null || i.ShiftCode == f.ShiftCode)
           && (f.InspectorUserId is null || i.InspectorUserId == f.InspectorUserId);

    private static void Validate(DefectFilter f)
    {
        if (f.To < f.From)
            throw ApiException.Validation(nameof(f.To), "End date must be on or after the start date.");
        if (f.To.DayNumber - f.From.DayNumber > MaxRangeDays)
            throw ApiException.Validation(nameof(f.To), $"Choose a period of {MaxRangeDays} days or less.");
    }

    /// <summary>vDefectDaily + 조건. 일자·교대·라인·설비·품번·생산구분·검사원·코드 단위 합계</summary>
    private List<DefectRow> LoadDefectRows(DefectFilter filter)
    {
        var types = TypeIsMass();
        var map = new Dictionary<(DateOnly, string, int, int, int, string, int?, string), DefectRow>();
        var result = new List<DefectRow>();
        foreach (var i in DashboardService.ByProductionDate(db, filter.From, filter.To))
        {
            if (!InspectionMatches(i, filter, types))
                continue;
            foreach (var d in i.Defects)
            {
                if (d.Qty <= 0 || (filter.DefectCode is not null && d.DefectCode != filter.DefectCode))
                    continue;
                var key = (i.ProductionDate, i.ShiftCode, i.LineId, i.MachineId, i.PartId, i.ProductionType, i.InspectorUserId, d.DefectCode);
                if (!map.TryGetValue(key, out var row))
                {
                    map[key] = row = new DefectRow
                    {
                        Day = i.ProductionDate, ShiftCode = i.ShiftCode, LineId = i.LineId, MachineId = i.MachineId, PartId = i.PartId,
                        InspectorUserId = i.InspectorUserId, DefectCode = d.DefectCode,
                    };
                    result.Add(row);
                }
                row.DefectQty += d.Qty;
            }
        }
        return result;
    }

    private IReadOnlyList<ReportNoteDto> LoadNotes(DateOnly from, DateOnly to, int? lineId)
        => db.ReportNotes
            .Where(n => n.ProductionDate >= from && n.ProductionDate <= to && (lineId is null || n.LineId is null || n.LineId == lineId))
            .Select(n => (Note: n, Line: db.Line(n.LineId)))
            // LEFT JOIN 의 NULL DisplayOrder 는 오름차순에서 맨 앞
            .OrderByDescending(x => x.Note.ProductionDate).ThenBy(x => x.Line?.DisplayOrder)
            .Select(x => new ReportNoteDto(x.Note.ProductionDate, x.Note.LineId, x.Line?.LineCode, x.Note.Note, db.UserName(x.Note.UpdatedBy), x.Note.UpdatedAt))
            .ToList();

    private sealed record Names(
        Dictionary<string, string> Codes,
        Dictionary<int, string> Machines,
        Dictionary<int, string> Parts,
        Dictionary<int, string> Lines,
        Dictionary<string, string> Shifts,
        Dictionary<int, string> Users);

    private Names LoadNames() => new(
        db.DefectCodes.ToDictionary(x => x.DefectCode, x => x.NameEn),
        db.Machines.ToDictionary(x => x.MachineId, x => x.MachineCode),
        db.Parts.ToDictionary(x => x.PartId, x => x.PartNo),
        db.Lines.ToDictionary(x => x.LineId, x => x.LineCode),
        db.Shifts.ToDictionary(x => x.ShiftCode, x => x.ShiftName),
        db.Users.ToDictionary(x => x.UserId, x => x.DisplayName));

    private static string Key(string dimension, DefectRow r) => dimension switch
    {
        ParetoDimensions.Defect => r.DefectCode,
        ParetoDimensions.Machine => r.MachineId.ToString(),
        ParetoDimensions.Part => r.PartId.ToString(),
        ParetoDimensions.Line => r.LineId.ToString(),
        ParetoDimensions.Shift => r.ShiftCode,
        ParetoDimensions.Inspector => r.InspectorUserId?.ToString() ?? "-",
        _ => r.Day.ToString("yyyy-MM-dd"),
    };

    private static string Label(string dimension, string key, Names n) => dimension switch
    {
        ParetoDimensions.Defect => n.Codes.GetValueOrDefault(key, key),
        ParetoDimensions.Machine => n.Machines.GetValueOrDefault(int.Parse(key), key),
        ParetoDimensions.Part => n.Parts.GetValueOrDefault(int.Parse(key), key),
        ParetoDimensions.Line => n.Lines.GetValueOrDefault(int.Parse(key), key),
        ParetoDimensions.Shift => n.Shifts.GetValueOrDefault(key, key),
        ParetoDimensions.Inspector => key == "-" ? "Interface (no inspector)" : n.Users.GetValueOrDefault(int.Parse(key), key),
        _ => key,
    };

    private static string RateKey(string breakdown, DateOnly day, string shift, int lineId, int machineId, int partId) => breakdown switch
    {
        DefectRateBreakdowns.Line => lineId.ToString(),
        DefectRateBreakdowns.Shift => shift,
        DefectRateBreakdowns.Machine => machineId.ToString(),
        DefectRateBreakdowns.Part => partId.ToString(),
        _ => day.ToString("yyyy-MM-dd"),
    };

    private static string RateLabel(string breakdown, string key, Names n) => breakdown switch
    {
        DefectRateBreakdowns.Line => n.Lines.GetValueOrDefault(int.Parse(key), key),
        DefectRateBreakdowns.Shift => n.Shifts.GetValueOrDefault(key, key),
        DefectRateBreakdowns.Machine => n.Machines.GetValueOrDefault(int.Parse(key), key),
        DefectRateBreakdowns.Part => n.Parts.GetValueOrDefault(int.Parse(key), key),
        _ => key,
    };

    private static List<ParetoItemDto> Chronological(IEnumerable<(string Key, string Label, int Qty)> rows)
    {
        var list = rows.Where(r => r.Qty > 0).OrderBy(r => r.Key).ToList();
        var total = list.Sum(r => (decimal)r.Qty);
        var cumulative = 0m;
        return list.Select(r =>
        {
            cumulative += r.Qty;
            return new ParetoItemDto(r.Key, r.Label, r.Qty, Math.Round(r.Qty * 100m / total, 1), Math.Round(cumulative * 100m / total, 1));
        }).ToList();
    }

    private static decimal? Rate(int produced, int defect, bool hasOutput)
        => hasOutput && produced > 0 ? Math.Round(100m * defect / produced, 3) : null;

    private static DefectRatePointDto Point(DateOnly period, int produced, int defect, bool hasOutput)
        => new(period, produced, defect, Rate(produced, defect, hasOutput), !hasOutput);

    private sealed class DefectRow
    {
        public DateOnly Day { get; init; }
        public string ShiftCode { get; init; } = "";
        public int LineId { get; init; }
        public int MachineId { get; init; }
        public int PartId { get; init; }
        public int? InspectorUserId { get; init; }
        public string DefectCode { get; init; } = "";
        public int DefectQty { get; set; }
    }

    private sealed class RateAcc
    {
        public int Produced { get; set; }
        public int OutputRows { get; set; }
        public int DefectQty { get; set; }
        public Dictionary<string, int> ByCode { get; } = [];
    }

    private sealed class ReasonAcc
    {
        public string Reason { get; set; } = "";
        public int EntryCount { get; set; }
        public int Qty { get; set; }
        public DateOnly FirstDate { get; set; }
        public DateOnly LastDate { get; set; }
    }
}
