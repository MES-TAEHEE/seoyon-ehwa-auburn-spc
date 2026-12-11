namespace SEau.Spc.Contracts;

/// <summary>관리도 스트림 = 품번 × CTQ × 설비 × (캐비티). CTQ 가 품번을 정하므로 CtqId 로 충분하다</summary>
public sealed record StreamKey(int CtqId, int? MachineId, int? CavityNo);

/// <summary>최근 양산 부분군으로 관리한계 초안(DRAFT) 산출. 품질팀 승인 후 적용</summary>
public sealed record CalculateLimitRequest(int CtqId, int? MachineId, int? CavityNo, DateTimeOffset? UpTo, int? Subgroups);

public sealed record ManualLimitRequest(
    int CtqId,
    int? MachineId,
    int? CavityNo,
    decimal CenterX,
    decimal UclX,
    decimal LclX,
    decimal CenterDispersion,
    decimal UclDispersion,
    decimal LclDispersion,
    decimal? SigmaWithin,
    string Note);

public sealed record ControlLimitDto(
    int ControlLimitId,
    int CtqId,
    int? MachineId,
    int? CavityNo,
    string ChartType,
    int SubgroupSize,
    decimal CenterX,
    decimal UclX,
    decimal LclX,
    decimal CenterDispersion,
    decimal UclDispersion,
    decimal LclDispersion,
    decimal? SigmaWithin,
    string Method,
    string Status,
    int? BasisSubgroups,
    DateTimeOffset? BasisFrom,
    DateTimeOffset? BasisTo,
    DateTimeOffset EffectiveFrom,
    DateTimeOffset? EffectiveTo,
    string? ApprovedByName,
    DateTimeOffset? ApprovedAt,
    string? Note);

public sealed record ChartPointDto(
    long InspectionId,
    DateTimeOffset InspectedAt,
    DateOnly ProductionDate,
    string ShiftCode,
    int SampleCount,
    decimal X,
    decimal? Dispersion,
    bool OutOfSpec,
    IReadOnlyList<string> Violations);

public sealed record Event4MDto(long EventId, DateTimeOffset OccurredAt, string Category, string EventType, string? Description);

/// <summary>관리도 화면 데이터 (W-03). 판정은 현재 승인된 관리한계 기준</summary>
public sealed record ChartResponse(
    CtqDto Ctq,
    string PartNo,
    int? MachineId,
    int? CavityNo,
    ControlLimitDto? Limits,
    IReadOnlyList<ChartPointDto> Points,
    IReadOnlyList<Event4MDto> Events);

public sealed record HistogramBinDto(decimal From, decimal To, int Count);

/// <summary>공정능력 (W-04). Status = GOOD / WARNING / CRITICAL / UNKNOWN (신호등)</summary>
public sealed record CapabilityResponse(
    int CtqId,
    int? MachineId,
    DateTimeOffset From,
    DateTimeOffset To,
    int SampleCount,
    int SubgroupCount,
    decimal? Mean,
    decimal? SigmaWithin,
    decimal? SigmaOverall,
    decimal? Cp,
    decimal? Cpk,
    decimal? Pp,
    decimal? Ppk,
    decimal? Lsl,
    decimal? Usl,
    decimal CpkTarget,
    decimal CpkWarn,
    string Status,
    string SigmaSource,
    IReadOnlyList<HistogramBinDto> Histogram,
    CtqDto? Ctq = null);
