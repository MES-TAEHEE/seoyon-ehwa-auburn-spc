namespace SEau.Spc.Contracts;

public static class ProductionTypes
{
    public const string Mass = "MASS";
    public const string First = "FIRST";
    public const string Last = "LAST";
    public const string MoldChange = "MOLD_CHANGE";
    public const string Test = "TEST";
}

public sealed record MeasurementInput(int CtqId, int SampleNo, int? CavityNo, decimal Value, bool OutOfSpecConfirmed);

public sealed record DefectInput(string DefectCode, int Qty, int? CavityNo, string? Reason);

/// <summary>
/// 태블릿 검사 저장 (FR-TB-02~09). ClientGuid 는 기기가 만든다 — 같은 값으로 다시 보내면 기존 결과를 돌려준다(오프라인 재전송).
/// 교대·생산일자는 서버가 InspectedAt 과 공장 시간대로 계산한다.
/// </summary>
public sealed record InspectionSubmitRequest(
    Guid ClientGuid,
    int MachineId,
    int PartId,
    string ProductionType,
    DateTimeOffset InspectedAt,
    string? MoldCode,
    string? Note,
    bool IsOfflineCaptured,
    IReadOnlyList<MeasurementInput> Measurements,
    IReadOnlyList<DefectInput> Defects);

public sealed record InspectionSubmitResponse(
    long InspectionId,
    Guid ClientGuid,
    bool WasDuplicate,
    string ShiftCode,
    DateOnly ProductionDate,
    int OutOfSpecCount,
    IReadOnlyList<string>? RaisedAlarms = null);

public sealed record MeasurementDto(
    long MeasurementId,
    int CtqId,
    string CtqCode,
    int SampleNo,
    int? CavityNo,
    decimal Value,
    decimal? Lsl,
    decimal? Usl,
    bool IsOutOfSpec,
    bool OutOfSpecConfirmed,
    string? ChangeReason);

public sealed record DefectEntryDto(long DefectEntryId, string DefectCode, int Qty, int? CavityNo, string? Reason);

public sealed record InspectionDto(
    long InspectionId,
    Guid ClientGuid,
    int MachineId,
    string MachineCode,
    int PartId,
    string PartNo,
    string ShiftCode,
    DateOnly ProductionDate,
    DateTimeOffset InspectedAt,
    string Source,
    string ProductionType,
    int? InspectorUserId,
    string? InspectorName,
    string? MoldCode,
    string? Note,
    bool IsVoided,
    string? VoidReason,
    IReadOnlyList<MeasurementDto> Measurements,
    IReadOnlyList<DefectEntryDto> Defects);

public sealed record InspectionSummaryDto(
    long InspectionId,
    string MachineCode,
    string PartNo,
    DateTimeOffset InspectedAt,
    string ProductionType,
    int MeasurementCount,
    int OutOfSpecCount,
    int DefectQty,
    bool IsVoided,
    string? Source = null,
    string? InspectorName = null);

public sealed record VoidInspectionRequest(string Reason);

public sealed record CorrectMeasurementRequest(decimal Value, string Reason);
