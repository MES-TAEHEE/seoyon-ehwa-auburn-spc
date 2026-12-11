namespace SEau.Spc.Contracts;

/// <summary>다차원 파레토의 차원 (FR-SPC-05). DATE 는 시간순, 나머지는 수량순</summary>
public static class ParetoDimensions
{
    public const string Defect = "DEFECT";
    public const string Machine = "MACHINE";
    public const string Part = "PART";
    public const string Line = "LINE";
    public const string Shift = "SHIFT";
    public const string Inspector = "INSPECTOR";
    public const string Date = "DATE";

    public static readonly IReadOnlyList<string> All = [Defect, Machine, Part, Line, Shift, Inspector, Date];

    public static bool IsValid(string? d) => d is not null && All.Contains(d);
}

/// <summary>
/// 불량 조회 조건 (파레토·불량률 공용). 기간은 생산일자 기준 [From, To].
/// 나머지 값이 있으면 그 값으로 거른다 (드릴다운).
/// </summary>
public sealed record DefectFilter(
    DateOnly From,
    DateOnly To,
    int? LineId = null,
    int? MachineId = null,
    int? PartId = null,
    string? ShiftCode = null,
    string? DefectCode = null,
    int? InspectorUserId = null,
    bool MassOnly = false);

/// <summary>AA 등 상세 사유 필수 코드의 사유 집계 (FR-MD-05 승격 근거). 사유는 대소문자·앞뒤 공백 무시하고 묶는다</summary>
public sealed record OtherReasonDto(string DefectCode, string Reason, int EntryCount, int Qty, DateOnly FirstDate, DateOnly LastDate);

/// <summary>다차원 파레토 (W-05)</summary>
public sealed record ParetoResponse(
    string Dimension,
    DefectFilter Filter,
    int TotalQty,
    int InspectionCount,
    IReadOnlyList<ParetoItemDto> Items,
    IReadOnlyList<OtherReasonDto> OtherReasons);

/// <summary>불량률 = 불량수량 ÷ 생산실적 × 100 (FR-SPC-04). 실적이 없으면 RatePct = null, OutputMissing = true</summary>
public sealed record DefectRatePointDto(DateOnly Period, int ProducedQty, int DefectQty, decimal? RatePct, bool OutputMissing);

/// <summary>불량률 표 한 줄 (구분별). ByCode = 불량 코드별 수량</summary>
public sealed record DefectRateRowDto(
    string Key,
    string Label,
    int ProducedQty,
    int DefectQty,
    decimal? RatePct,
    bool OutputMissing,
    IReadOnlyDictionary<string, int> ByCode);

public sealed record DefectCodeRefDto(string DefectCode, string Name);

/// <summary>일일 불량률 보고 특이사항 메모 (라인별 또는 공장 전체)</summary>
public sealed record ReportNoteDto(DateOnly ProductionDate, int? LineId, string? LineCode, string Note, string? UpdatedByName, DateTimeOffset UpdatedAt);

public sealed record ReportNoteRequest(DateOnly ProductionDate, int? LineId, string Note);

public static class DefectRateBreakdowns
{
    public const string Line = "LINE";
    public const string Shift = "SHIFT";
    public const string Machine = "MACHINE";
    public const string Part = "PART";
    public const string Date = "DATE";

    public static readonly IReadOnlyList<string> All = [Line, Shift, Machine, Part, Date];

    public static bool IsValid(string? b) => b is not null && All.Contains(b);
}

/// <summary>
/// 불량률 실적 (W-06). 추이(Granularity = DAY 또는 MONTH) + 구분별 표(Breakdown) + 코드별 수량 + 특이사항.
/// 양산만 집계한다 (생산실적이 양산 기준).
/// </summary>
public sealed record DefectRateResponse(
    DefectFilter Filter,
    string Granularity,
    string Breakdown,
    decimal? TargetPct,
    DefectRatePointDto Total,
    IReadOnlyList<DefectRatePointDto> Trend,
    IReadOnlyList<DefectRateRowDto> Rows,
    IReadOnlyList<DefectCodeRefDto> Codes,
    IReadOnlyList<ReportNoteDto> Notes);

/// <summary>스트림의 하루 Cpk. Status = GOOD / WARNING / CRITICAL / UNKNOWN(부분군 부족)</summary>
public sealed record CpkDayDto(DateOnly Day, int SubgroupCount, decimal? Cpk, string Status);

public sealed record CpkTrendRowDto(
    int CtqId,
    string CtqCode,
    string PartNo,
    int MachineId,
    string MachineCode,
    string LineCode,
    int SubgroupCount,
    decimal? MonthCpk,
    string MonthStatus,
    IReadOnlyList<CpkDayDto> Days);

/// <summary>일자별 불량률 + 월 누적</summary>
public sealed record DailyRateDto(DateOnly Day, int ProducedQty, int DefectQty, decimal? RatePct, decimal? CumulativeRatePct, bool OutputMissing);

/// <summary>월별 알람 건수 (규칙별)</summary>
public sealed record AlarmMonthDto(int Year, int Month, int Total, IReadOnlyDictionary<string, int> ByRule);

public sealed record MonthKpiDto(int ProducedQty, int DefectQty, decimal? DefectRatePct, int InspectionCount, int AlarmCount, int StreamsBelowTarget, int StreamCount);

/// <summary>월 단위 대시보드 (W-02, FR-DB-04)</summary>
public sealed record MonthlyDashboardDto(
    int Year,
    int Month,
    int? LineId,
    DateTimeOffset GeneratedAt,
    decimal CpkTarget,
    decimal CpkWarn,
    decimal? DefectRateTargetPct,
    MonthKpiDto Kpi,
    IReadOnlyList<DateOnly> Days,
    IReadOnlyList<CpkTrendRowDto> CpkTrend,
    IReadOnlyList<DailyRateDto> DefectRate,
    IReadOnlyList<ParetoItemDto> DefectPareto,
    IReadOnlyList<ParetoItemDto> MachinePareto,
    IReadOnlyList<AlarmMonthDto> AlarmTrend,
    IReadOnlyDictionary<string, string> RuleNames);
