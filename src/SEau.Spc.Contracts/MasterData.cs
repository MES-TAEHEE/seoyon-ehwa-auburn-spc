namespace SEau.Spc.Contracts;

public sealed record CtqDto(
    int CtqId,
    string CtqCode,
    string CtqName,
    string? CtqNameLocal,
    string CtqType,
    string Unit,
    int DecimalPlaces,
    decimal? TargetValue,
    decimal? Lsl,
    decimal? Usl,
    int SubgroupSize,
    string ChartType,
    string DataSource,
    bool PerCavity,
    int DisplayOrder,
    int? SampleIntervalMin = null);

public sealed record PartDto(int PartId, string PartNo, string PartName, string? CustomerCode, bool IsSpcTarget);

/// <summary>설비에서 현재 생산 중인 품번 (MachinePartRun 의 열린 행) + 그 품번의 CTQ</summary>
public sealed record RunningPartDto(long RunId, PartDto Part, string? MoldCode, int? CavityCount, IReadOnlyList<CtqDto> Ctqs);

public sealed record MachineDto(int MachineId, string MachineCode, string MachineName, string QrCode, int LineId, string LineCode);

public sealed record ShiftNow(string ShiftCode, DateOnly ProductionDate);

/// <summary>
/// QR 스캔 결과 (FR-TB-02). RunningParts 가 1개면 자동 세팅, 여러 개면 선택, 0개면 품번 검색.
/// </summary>
public sealed record ScanResponse(MachineDto Machine, IReadOnlyList<RunningPartDto> RunningParts, ShiftNow Shift);

public sealed record DefectCodeDto(string DefectCode, string NameEn, string? NameKo, int DisplayOrder, string? ColorHex, bool RequiresReason);

public sealed record ProductionTypeDto(string ProductionType, string NameEn, string NameKo, bool IsMass, int DisplayOrder);

/// <summary>
/// 태블릿 오프라인 캐시용 기준정보 묶음 (FR-TB-09). Wi-Fi 음영에서도 QR 스캔 → 입력이 되도록
/// 대상 설비·생산 품번·CTQ·코드를 한 번에 내려준다.
/// </summary>
public sealed record MasterSnapshot(
    DateTimeOffset GeneratedAt,
    IReadOnlyList<MachineDto> Machines,
    IReadOnlyList<MachineRunsDto> Runs,
    IReadOnlyList<DefectCodeDto> DefectCodes,
    IReadOnlyList<ProductionTypeDto> ProductionTypes);

public sealed record MachineRunsDto(int MachineId, IReadOnlyList<RunningPartDto> RunningParts);
