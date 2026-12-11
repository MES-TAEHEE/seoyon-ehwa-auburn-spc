namespace SEau.Spc.Contracts;

/// <summary>관리도 스트림 1개 (CTQ × 설비). 화면의 스트림 선택·TV 순환 목록</summary>
public sealed record StreamDto(
    int CtqId,
    string CtqCode,
    string CtqName,
    string Unit,
    string ChartType,
    int PartId,
    string PartNo,
    int MachineId,
    string MachineCode,
    int LineId,
    string LineCode,
    int SubgroupCount,
    DateTimeOffset LastInspectedAt,
    bool HasApprovedLimit);

public sealed record KpiDto(
    int DefectQty,
    int InspectionCount,
    int ActiveMachines,
    int OutOfControlAlarms,
    int OpenAlarms,
    int CriticalOpenAlarms);

public sealed record ParetoItemDto(string Key, string Label, int Qty, decimal SharePct, decimal CumulativePct);

/// <summary>스트림별 Cpk (최근 30일). Status = GOOD / WARNING / CRITICAL / UNKNOWN</summary>
public sealed record CpkRowDto(
    int CtqId,
    string CtqCode,
    string PartNo,
    int MachineId,
    string MachineCode,
    int SubgroupCount,
    decimal? Cpk,
    string Status);

/// <summary>
/// 일 단위 5-Panel (W-01, FR-DB-01).
/// 상단 KPI + ① 관리도(화면이 Streams 에서 골라 /spc/chart 로 따로 읽음) ② 불량유형 파레토 ③ 설비별 불량 TOP5 ④ Cpk ⑤ 알람.
/// 가동 설비 = 그날 검사가 1건 이상 있는 설비 (SCADA 연동 전 대체 기준, 요구사항 8장 #8)
/// </summary>
public sealed record DailyDashboardDto(
    DateOnly ProductionDate,
    int? LineId,
    DateTimeOffset GeneratedAt,
    KpiDto Kpi,
    IReadOnlyList<ParetoItemDto> DefectPareto,
    IReadOnlyList<ParetoItemDto> TopMachines,
    IReadOnlyList<CpkRowDto> Cpk,
    IReadOnlyList<AlarmSummaryDto> Alarms,
    IReadOnlyList<StreamDto> Streams,
    int TvRotateSeconds,
    decimal CpkTarget);

public sealed record LineDto(int LineId, string LineCode, string LineName);
