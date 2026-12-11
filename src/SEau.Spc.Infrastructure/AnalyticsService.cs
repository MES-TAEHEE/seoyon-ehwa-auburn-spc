using Dapper;
using Microsoft.Data.SqlClient;
using SEau.Spc.Contracts;
using SEau.Spc.Engine;

namespace SEau.Spc.Infrastructure;

/// <summary>
/// 기간 분석: 다차원 파레토(W-05), 불량률 실적(W-06), 월 단위 대시보드(W-02).
/// 불량 집계는 spc.vDefectDaily(무효 제외)를 읽어 화면 차원으로 묶는다.
/// </summary>
public sealed class AnalyticsService(SqlConnectionFactory db, PlantCalendar calendar, TimeProvider clock)
{
    /// <summary>한 번에 조회할 수 있는 최대 기간 (일)</summary>
    public const int MaxRangeDays = 400;

    // ---------------------------------------------------------------- 파레토 (W-05)

    public async Task<ParetoResponse> GetParetoAsync(string plantCode, string dimension, DefectFilter filter, CancellationToken ct)
    {
        if (!ParetoDimensions.IsValid(dimension))
            throw ApiException.Validation(nameof(dimension), $"Dimension must be one of {string.Join(", ", ParetoDimensions.All)}.");
        Validate(filter);

        await using var conn = await db.OpenAsync(ct);
        var rows = await LoadDefectRowsAsync(conn, plantCode, filter, ct);
        var names = await LoadNamesAsync(conn, plantCode, ct);

        var grouped = rows.GroupBy(r => Key(dimension, r))
            .Select(g => (g.Key, Label: Label(dimension, g.Key, names), Qty: g.Sum(r => r.DefectQty)));
        var items = dimension == ParetoDimensions.Date
            ? Chronological(grouped)
            : DashboardService.Pareto(grouped, int.MaxValue);

        var inspections = await conn.ExecuteScalarAsync<int>(new CommandDefinition($"""
            SELECT COUNT(*) FROM spc.Inspection AS i
            JOIN spc.ProductionTypeCode AS p ON p.ProductionType = i.ProductionType
            WHERE {InspectionWhere}
            """, Params(plantCode, filter), cancellationToken: ct));

        var reasons = (await conn.QueryAsync<ReasonRow>(new CommandDefinition($"""
            SELECT d.DefectCode, MIN(d.Reason) AS Reason, COUNT(*) AS EntryCount, SUM(d.Qty) AS Qty,
                   MIN(i.ProductionDate) AS FirstDate, MAX(i.ProductionDate) AS LastDate
            FROM spc.Inspection AS i
            JOIN spc.ProductionTypeCode AS p ON p.ProductionType = i.ProductionType
            JOIN spc.DefectEntry AS d ON d.InspectionId = i.InspectionId
            JOIN mst.DefectCode AS c ON c.PlantCode = d.PlantCode AND c.DefectCode = d.DefectCode AND c.RequiresReason = 1
            WHERE {InspectionWhere} AND d.Qty > 0 AND d.Reason IS NOT NULL
              AND (@DefectCode IS NULL OR d.DefectCode = @DefectCode)
            GROUP BY d.DefectCode, LOWER(LTRIM(RTRIM(d.Reason)))
            ORDER BY SUM(d.Qty) DESC, COUNT(*) DESC
            """, Params(plantCode, filter), cancellationToken: ct)))
            .Select(r => new OtherReasonDto(r.DefectCode, r.Reason.Trim(), r.EntryCount, r.Qty, DateOnly.FromDateTime(r.FirstDate), DateOnly.FromDateTime(r.LastDate)))
            .ToList();

        return new ParetoResponse(dimension, filter, items.Sum(i => i.Qty), inspections, items, reasons);
    }

    // ---------------------------------------------------------------- 불량률 (W-06)

    public async Task<DefectRateResponse> GetDefectRateAsync(string plantCode, DefectFilter filter, string granularity, string breakdown, CancellationToken ct)
    {
        Validate(filter);
        granularity = granularity?.ToUpperInvariant() == "MONTH" ? "MONTH" : "DAY";
        if (!DefectRateBreakdowns.IsValid(breakdown))
            throw ApiException.Validation(nameof(breakdown), $"Breakdown must be one of {string.Join(", ", DefectRateBreakdowns.All)}.");
        // 불량률은 양산 기준 (생산실적이 양산 수량). 코드 필터는 분자만 거른다
        filter = filter with { MassOnly = true };

        await using var conn = await db.OpenAsync(ct);
        var defects = await LoadDefectRowsAsync(conn, plantCode, filter, ct);
        var output = (await conn.QueryAsync<OutputRow>(new CommandDefinition("""
            SELECT o.ProductionDate, o.ShiftCode, o.LineId, o.MachineId, o.PartId, o.ProducedQty
            FROM spc.ProductionOutput AS o
            WHERE o.PlantCode = @PlantCode AND o.ProductionDate BETWEEN @From AND @To
              AND (@LineId IS NULL OR o.LineId = @LineId) AND (@MachineId IS NULL OR o.MachineId = @MachineId)
              AND (@PartId IS NULL OR o.PartId = @PartId) AND (@ShiftCode IS NULL OR o.ShiftCode = @ShiftCode)
            """, Params(plantCode, filter), cancellationToken: ct))).ToList();
        var names = await LoadNamesAsync(conn, plantCode, ct);

        DateOnly Period(DateOnly d) => granularity == "MONTH" ? new DateOnly(d.Year, d.Month, 1) : d;

        // 추이: 기간의 모든 날(월)을 빈 값까지 채운다
        var periods = new List<DateOnly>();
        for (var d = filter.From; d <= filter.To; d = d.AddDays(1))
        {
            var p = Period(d);
            if (periods.Count == 0 || periods[^1] != p)
                periods.Add(p);
        }
        var trend = periods.Select(p => Point(p,
                output.Where(o => Period(o.Day) == p).Sum(o => o.ProducedQty),
                defects.Where(r => Period(r.Day) == p).Sum(r => r.DefectQty),
                output.Any(o => Period(o.Day) == p)))
            .ToList();

        var rowKeys = defects.Select(r => RateKey(breakdown, r.Day, r.ShiftCode, r.LineId, r.MachineId, r.PartId))
            .Concat(output.Select(o => RateKey(breakdown, o.Day, o.ShiftCode, o.LineId, o.MachineId, o.PartId)))
            .Distinct();
        var rows = rowKeys.Select(k =>
            {
                var o = output.Where(x => RateKey(breakdown, x.Day, x.ShiftCode, x.LineId, x.MachineId, x.PartId) == k).ToList();
                var d = defects.Where(x => RateKey(breakdown, x.Day, x.ShiftCode, x.LineId, x.MachineId, x.PartId) == k).ToList();
                var produced = o.Sum(x => x.ProducedQty);
                var defectQty = d.Sum(x => x.DefectQty);
                return new DefectRateRowDto(k, RateLabel(breakdown, k, names), produced, defectQty, Rate(produced, defectQty, o.Count > 0), o.Count == 0,
                    d.GroupBy(x => x.DefectCode).ToDictionary(g => g.Key, g => g.Sum(x => x.DefectQty)));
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
        var target = await SpcData.ThresholdAsync(conn, plantCode, "DEFECT_RATE_TARGET", filter.LineId, filter.MachineId, filter.PartId, ct);
        var notes = await LoadNotesAsync(conn, plantCode, filter.From, filter.To, filter.LineId, ct);
        return new DefectRateResponse(filter, granularity, breakdown, target, total, trend, rows, codes, notes);
    }

    /// <summary>특이사항 메모 저장 (생산일자 × 라인 1건, 빈 문자열이면 삭제)</summary>
    public async Task<ReportNoteDto?> SaveNoteAsync(Actor actor, ReportNoteRequest request, CancellationToken ct)
    {
        var text = request.Note?.Trim() ?? "";
        if (text.Length > 1000)
            throw ApiException.Validation(nameof(request.Note), "Note must be 1000 characters or fewer.");
        await using var conn = await db.OpenAsync(ct);
        var day = request.ProductionDate.ToDateTime(TimeOnly.MinValue);
        if (text.Length == 0)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                DELETE spc.ReportNote WHERE PlantCode = @PlantCode AND ProductionDate = @day AND ((@LineId IS NULL AND LineId IS NULL) OR LineId = @LineId)
                """, new { actor.PlantCode, day, request.LineId }, cancellationToken: ct));
            return null;
        }
        await conn.ExecuteAsync(new CommandDefinition("""
            MERGE spc.ReportNote AS t
            USING (SELECT @PlantCode AS PlantCode, @day AS ProductionDate, @LineId AS LineId) AS s
               ON t.PlantCode = s.PlantCode AND t.ProductionDate = s.ProductionDate AND ((s.LineId IS NULL AND t.LineId IS NULL) OR t.LineId = s.LineId)
            WHEN MATCHED THEN UPDATE SET Note = @text, UpdatedBy = @UserId, UpdatedAt = SYSUTCDATETIME()
            WHEN NOT MATCHED THEN INSERT (PlantCode, ProductionDate, LineId, Note, UpdatedBy) VALUES (@PlantCode, @day, @LineId, @text, @UserId);
            """, new { actor.PlantCode, day, request.LineId, text, actor.UserId }, cancellationToken: ct));
        return (await LoadNotesAsync(conn, actor.PlantCode, request.ProductionDate, request.ProductionDate, request.LineId, ct))
            .First(n => n.LineId == request.LineId);
    }

    // ---------------------------------------------------------------- 월 단위 (W-02)

    public async Task<MonthlyDashboardDto> GetMonthlyAsync(string plantCode, int? year, int? month, int? lineId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var today = (await calendar.ResolveAsync(plantCode, now, ct)).ProductionDate;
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

        await using var conn = await db.OpenAsync(ct);
        var names = await LoadNamesAsync(conn, plantCode, ct);
        var filter = new DefectFilter(first, last, lineId, MassOnly: true);
        var defects = await LoadDefectRowsAsync(conn, plantCode, filter, ct);
        var output = (await conn.QueryAsync<OutputRow>(new CommandDefinition("""
            SELECT ProductionDate, ShiftCode, LineId, MachineId, PartId, ProducedQty FROM spc.ProductionOutput
            WHERE PlantCode = @PlantCode AND ProductionDate BETWEEN @From AND @To AND (@LineId IS NULL OR LineId = @LineId)
            """, Params(plantCode, filter), cancellationToken: ct))).ToList();

        // 일자별 불량률 + 월 누적
        var rate = new List<DailyRateDto>();
        int cumProduced = 0, cumDefect = 0;
        var anyOutput = false;
        foreach (var d in days)
        {
            var dayProduced = output.Where(o => o.Day == d).Sum(o => o.ProducedQty);
            var dayDefects = defects.Where(r => r.Day == d).Sum(r => r.DefectQty);
            var hasOutput = output.Any(o => o.Day == d);
            anyOutput |= hasOutput;
            cumProduced += dayProduced;
            cumDefect += dayDefects;
            rate.Add(new DailyRateDto(d, dayProduced, dayDefects, Rate(dayProduced, dayDefects, hasOutput), Rate(cumProduced, cumDefect, anyOutput), !hasOutput));
        }

        // 일자별 Cpk (스트림 × 날짜). 하루 부분군이 적으면 UNKNOWN
        var cpkTarget = await SpcData.ThresholdAsync(conn, plantCode, "CPK_TARGET", lineId, null, null, ct) ?? 1.00m;
        var cpkWarn = await SpcData.ThresholdAsync(conn, plantCode, "CPK_WARN", lineId, null, null, ct) ?? cpkTarget;
        var streams = await conn.QueryAsync<StreamKey>(new CommandDefinition("""
            SELECT DISTINCT v.CtqId, v.MachineId, c.CtqCode, p.PartNo, mc.MachineCode, l.LineCode, l.DisplayOrder AS LineOrder, mc.DisplayOrder AS MachineOrder, c.DisplayOrder AS CtqOrder
            FROM spc.vSubgroup AS v
            JOIN mst.Ctq AS c ON c.CtqId = v.CtqId
            JOIN mst.Part AS p ON p.PartId = c.PartId
            JOIN mst.Machine AS mc ON mc.MachineId = v.MachineId
            JOIN mst.Line AS l ON l.LineId = mc.LineId
            WHERE v.PlantCode = @PlantCode AND v.ProductionDate BETWEEN @From AND @To AND (@LineId IS NULL OR v.LineId = @LineId)
            ORDER BY l.DisplayOrder, mc.DisplayOrder, mc.MachineCode, p.PartNo, c.DisplayOrder
            """, Params(plantCode, filter), cancellationToken: ct));

        var trend = new List<CpkTrendRowDto>();
        foreach (var s in streams)
        {
            var ctq = await SpcData.LoadCtqAsync(conn, plantCode, s.CtqId, ct);
            // 생산일자 경계(교대)를 넉넉히 덮도록 UTC 로 앞뒤 하루씩 더 읽고 ProductionDate 로 거른다
            var from = new DateTimeOffset(first.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var to = new DateTimeOffset(last.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var subgroups = (await SpcData.LoadSubgroupsAsync(conn, s.CtqId, s.MachineId, null, from, to, null, ct))
                .Where(x => x.ProductionDate >= first && x.ProductionDate <= last).ToList();
            var limit = await SpcData.LoadCurrentLimitAsync(conn, s.CtqId, s.MachineId, null, ct);
            var sTarget = await SpcData.ThresholdAsync(conn, plantCode, "CPK_TARGET", lineId, s.MachineId, ctq.PartId, ct) ?? cpkTarget;
            var sWarn = await SpcData.ThresholdAsync(conn, plantCode, "CPK_WARN", lineId, s.MachineId, ctq.PartId, ct) ?? sTarget;

            (decimal? Cpk, string Status) Cap(IReadOnlyList<Subgroup> list)
            {
                if (list.Count < MinSubgroupsPerDay)
                    return (null, "UNKNOWN");
                double? sigma = limit?.SigmaWithin is > 0 ? (double)limit.SigmaWithin.Value : CapabilityCalculator.EstimateSigmaWithin(ctq.ChartType, ctq.Ctq.SubgroupSize, list);
                var c = CapabilityCalculator.Calculate(list, (double?)ctq.Ctq.Lsl, (double?)ctq.Ctq.Usl, sigma);
                return (SpcData.Dec(c.Cpk), CapabilityCalculator.Classify(c.Cpk, (double)sTarget, (double)sWarn).ToString().ToUpperInvariant());
            }

            var perDay = days.Select(d =>
            {
                var list = subgroups.Where(x => x.ProductionDate == d).Select(x => x.Subgroup).ToList();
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
        var trendFrom = first.AddMonths(-11).ToDateTime(TimeOnly.MinValue);
        var alarmRows = await conn.QueryAsync<(int Y, int M, string RuleCode, int N)>(new CommandDefinition("""
            SELECT YEAR(a.ProductionDate), MONTH(a.ProductionDate), a.RuleCode, COUNT(*)
            FROM alm.Alarm AS a
            WHERE a.PlantCode = @PlantCode AND a.ProductionDate >= @trendFrom AND a.ProductionDate <= @To AND (@LineId IS NULL OR a.LineId = @LineId)
            GROUP BY YEAR(a.ProductionDate), MONTH(a.ProductionDate), a.RuleCode
            """, new { PlantCode = plantCode, trendFrom, To = last.ToDateTime(TimeOnly.MinValue), LineId = lineId }, cancellationToken: ct));
        var alarmTrend = Enumerable.Range(0, 12).Select(i => first.AddMonths(i - 11)).Select(p =>
        {
            var byRule = alarmRows.Where(r => r.Y == p.Year && r.M == p.Month).ToDictionary(r => r.RuleCode, r => r.N);
            return new AlarmMonthDto(p.Year, p.Month, byRule.Values.Sum(), byRule);
        }).ToList();
        var ruleNames = (await conn.QueryAsync<(string Code, string Name)>(new CommandDefinition(
            "SELECT RuleCode, NameEn FROM alm.AlarmRule", cancellationToken: ct))).ToDictionary(r => r.Code, r => r.Name);

        var inspections = await conn.ExecuteScalarAsync<int>(new CommandDefinition($"""
            SELECT COUNT(*) FROM spc.Inspection AS i JOIN spc.ProductionTypeCode AS p ON p.ProductionType = i.ProductionType WHERE {InspectionWhere}
            """, Params(plantCode, filter with { MassOnly = false }), cancellationToken: ct));
        var produced = output.Sum(o => o.ProducedQty);
        var defectTotal = defects.Sum(r => r.DefectQty);
        var kpi = new MonthKpiDto(produced, defectTotal, Rate(produced, defectTotal, output.Count > 0), inspections,
            alarmTrend[^1].Total, trend.Count(t => t.MonthStatus == "CRITICAL"), trend.Count);
        var rateTarget = await SpcData.ThresholdAsync(conn, plantCode, "DEFECT_RATE_TARGET", lineId, null, null, ct);

        return new MonthlyDashboardDto(y, m, lineId, now, cpkTarget, cpkWarn, rateTarget, kpi, days, trend, rate,
            defectPareto, machinePareto, alarmTrend, ruleNames);
    }

    /// <summary>하루 Cpk 를 계산하는 최소 부분군 수 (이보다 적으면 UNKNOWN)</summary>
    public const int MinSubgroupsPerDay = 5;

    // ---------------------------------------------------------------- 공용

    private const string InspectionWhere = """
        i.PlantCode = @PlantCode AND i.IsVoided = 0 AND i.ProductionDate BETWEEN @From AND @To
          AND (@MassOnly = 0 OR p.IsMass = 1)
          AND (@LineId IS NULL OR i.LineId = @LineId) AND (@MachineId IS NULL OR i.MachineId = @MachineId)
          AND (@PartId IS NULL OR i.PartId = @PartId) AND (@ShiftCode IS NULL OR i.ShiftCode = @ShiftCode)
          AND (@InspectorUserId IS NULL OR i.InspectorUserId = @InspectorUserId)
        """;

    private static object Params(string plantCode, DefectFilter f) => new
    {
        PlantCode = plantCode,
        From = f.From.ToDateTime(TimeOnly.MinValue),
        To = f.To.ToDateTime(TimeOnly.MinValue),
        f.LineId,
        f.MachineId,
        f.PartId,
        f.ShiftCode,
        f.DefectCode,
        f.InspectorUserId,
        f.MassOnly,
    };

    private static void Validate(DefectFilter f)
    {
        if (f.To < f.From)
            throw ApiException.Validation(nameof(f.To), "End date must be on or after the start date.");
        if (f.To.DayNumber - f.From.DayNumber > MaxRangeDays)
            throw ApiException.Validation(nameof(f.To), $"Choose a period of {MaxRangeDays} days or less.");
    }

    private static async Task<List<DefectRow>> LoadDefectRowsAsync(SqlConnection conn, string plantCode, DefectFilter filter, CancellationToken ct)
        => (await conn.QueryAsync<DefectRow>(new CommandDefinition("""
            SELECT v.ProductionDate, v.ShiftCode, v.LineId, v.MachineId, v.PartId, v.InspectorUserId, v.DefectCode, v.DefectQty
            FROM spc.vDefectDaily AS v
            JOIN spc.ProductionTypeCode AS p ON p.ProductionType = v.ProductionType
            WHERE v.PlantCode = @PlantCode AND v.ProductionDate BETWEEN @From AND @To
              AND (@MassOnly = 0 OR p.IsMass = 1)
              AND (@LineId IS NULL OR v.LineId = @LineId) AND (@MachineId IS NULL OR v.MachineId = @MachineId)
              AND (@PartId IS NULL OR v.PartId = @PartId) AND (@ShiftCode IS NULL OR v.ShiftCode = @ShiftCode)
              AND (@DefectCode IS NULL OR v.DefectCode = @DefectCode)
              AND (@InspectorUserId IS NULL OR v.InspectorUserId = @InspectorUserId)
            """, Params(plantCode, filter), cancellationToken: ct))).ToList();

    private static async Task<IReadOnlyList<ReportNoteDto>> LoadNotesAsync(SqlConnection conn, string plantCode, DateOnly from, DateOnly to, int? lineId, CancellationToken ct)
        => (await conn.QueryAsync<NoteRow>(new CommandDefinition("""
            SELECT n.ProductionDate, n.LineId, l.LineCode, n.Note, u.DisplayName AS UpdatedByName, n.UpdatedAt
            FROM spc.ReportNote AS n
            LEFT JOIN mst.Line AS l ON l.LineId = n.LineId
            LEFT JOIN sec.AppUser AS u ON u.UserId = n.UpdatedBy
            WHERE n.PlantCode = @plantCode AND n.ProductionDate BETWEEN @from AND @to
              AND (@lineId IS NULL OR n.LineId IS NULL OR n.LineId = @lineId)
            ORDER BY n.ProductionDate DESC, l.DisplayOrder
            """, new { plantCode, from = from.ToDateTime(TimeOnly.MinValue), to = to.ToDateTime(TimeOnly.MinValue), lineId }, cancellationToken: ct)))
            .Select(n => new ReportNoteDto(DateOnly.FromDateTime(n.ProductionDate), n.LineId, n.LineCode, n.Note, n.UpdatedByName, Db.FromUtc(n.UpdatedAt)))
            .ToList();

    private sealed record Names(
        Dictionary<string, string> Codes,
        Dictionary<int, string> Machines,
        Dictionary<int, string> Parts,
        Dictionary<int, string> Lines,
        Dictionary<string, string> Shifts,
        Dictionary<int, string> Users);

    private static async Task<Names> LoadNamesAsync(SqlConnection conn, string plantCode, CancellationToken ct)
    {
        using var multi = await conn.QueryMultipleAsync(new CommandDefinition("""
            SELECT DefectCode, NameEn FROM mst.DefectCode WHERE PlantCode = @plantCode;
            SELECT MachineId, MachineCode FROM mst.Machine WHERE PlantCode = @plantCode;
            SELECT PartId, PartNo FROM mst.Part WHERE PlantCode = @plantCode;
            SELECT LineId, LineCode FROM mst.Line WHERE PlantCode = @plantCode;
            SELECT ShiftCode, ShiftName FROM mst.Shift WHERE PlantCode = @plantCode;
            SELECT UserId, DisplayName FROM sec.AppUser WHERE PlantCode = @plantCode;
            """, new { plantCode }, cancellationToken: ct));
        return new Names(
            (await multi.ReadAsync<(string, string)>()).ToDictionary(x => x.Item1, x => x.Item2),
            (await multi.ReadAsync<(int, string)>()).ToDictionary(x => x.Item1, x => x.Item2),
            (await multi.ReadAsync<(int, string)>()).ToDictionary(x => x.Item1, x => x.Item2),
            (await multi.ReadAsync<(int, string)>()).ToDictionary(x => x.Item1, x => x.Item2),
            (await multi.ReadAsync<(string, string)>()).ToDictionary(x => x.Item1, x => x.Item2),
            (await multi.ReadAsync<(int, string)>()).ToDictionary(x => x.Item1, x => x.Item2));
    }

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
        public DateTime ProductionDate { get; set; }
        public DateOnly Day => DateOnly.FromDateTime(ProductionDate);
        public string ShiftCode { get; set; } = "";
        public int LineId { get; set; }
        public int MachineId { get; set; }
        public int PartId { get; set; }
        public int? InspectorUserId { get; set; }
        public string DefectCode { get; set; } = "";
        public int DefectQty { get; set; }
    }

    private sealed class OutputRow
    {
        public DateTime ProductionDate { get; set; }
        public DateOnly Day => DateOnly.FromDateTime(ProductionDate);
        public string ShiftCode { get; set; } = "";
        public int LineId { get; set; }
        public int MachineId { get; set; }
        public int PartId { get; set; }
        public int ProducedQty { get; set; }
    }

    private sealed class ReasonRow
    {
        public string DefectCode { get; set; } = "";
        public string Reason { get; set; } = "";
        public int EntryCount { get; set; }
        public int Qty { get; set; }
        public DateTime FirstDate { get; set; }
        public DateTime LastDate { get; set; }
    }

    private sealed class NoteRow
    {
        public DateTime ProductionDate { get; set; }
        public int? LineId { get; set; }
        public string? LineCode { get; set; }
        public string Note { get; set; } = "";
        public string? UpdatedByName { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    private sealed class StreamKey
    {
        public int CtqId { get; set; }
        public int MachineId { get; set; }
        public string CtqCode { get; set; } = "";
        public string PartNo { get; set; } = "";
        public string MachineCode { get; set; } = "";
        public string LineCode { get; set; } = "";
        public int LineOrder { get; set; }
        public int MachineOrder { get; set; }
        public int CtqOrder { get; set; }
    }
}
