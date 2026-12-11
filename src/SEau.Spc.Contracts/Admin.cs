namespace SEau.Spc.Contracts;

// 기준정보 관리 화면 (W-08 ~ W-11) 용 계약. 조회는 비활성 항목까지 모두 내려주고, 저장은 Id 가 null 이면 신규.

// ---------------------------------------------------------------- W-08 설비·품번·생산 품번

public sealed record MachineAdminDto(
    int MachineId,
    int LineId,
    string LineCode,
    string MachineCode,
    string MachineName,
    string QrCode,
    int? Tonnage,
    string? ExternalCode,
    int DisplayOrder,
    bool IsSpcTarget,
    bool IsActive,
    IReadOnlyList<RunAdminDto> OpenRuns,
    DateTimeOffset? LastInspectionAt,
    int InspectionsToday);

public sealed record MachineSaveRequest(
    int? MachineId,
    int LineId,
    string MachineCode,
    string MachineName,
    int? Tonnage,
    string? ExternalCode,
    int DisplayOrder,
    bool IsSpcTarget,
    bool IsActive);

public sealed record PartAdminDto(
    int PartId,
    string PartNo,
    string PartName,
    string? CustomerCode,
    string? CarModel,
    string? ExternalCode,
    bool IsSpcTarget,
    bool IsActive,
    int CtqCount,
    IReadOnlyList<string> RunningOn);

public sealed record PartSaveRequest(
    int? PartId,
    string PartNo,
    string PartName,
    string? CustomerCode,
    string? CarModel,
    string? ExternalCode,
    bool IsSpcTarget,
    bool IsActive);

/// <summary>설비별 생산 품번 (현재 + 이력)</summary>
public sealed record RunAdminDto(
    long RunId,
    int MachineId,
    string MachineCode,
    int PartId,
    string PartNo,
    string PartName,
    string? MoldCode,
    int? CavityCount,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string Source,
    string? SourceKey,
    string? CreatedByName);

/// <summary>설비에 품번을 수동으로 올린다. EndOthers = 같은 설비의 열린 생산 품번을 지금 시각으로 종료(금형 교체)</summary>
public sealed record StartRunRequest(int MachineId, int PartId, string? MoldCode, int? CavityCount, bool EndOthers);

// ---------------------------------------------------------------- W-09 CTQ 컨트롤플랜 · 임계값

public sealed record CtqAdminDto(
    int CtqId,
    int PartId,
    string PartNo,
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
    int? SampleIntervalMin,
    string DataSource,
    bool PerCavity,
    string? Gauge,
    int DisplayOrder,
    bool IsActive,
    bool HasApprovedLimit,
    int SubgroupsLast30d);

public sealed record CtqSaveRequest(
    int? CtqId,
    int PartId,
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
    int? SampleIntervalMin,
    string DataSource,
    bool PerCavity,
    string? Gauge,
    int DisplayOrder,
    bool IsActive);

/// <summary>임계값 한 행. LineId·MachineId·PartId 가 모두 null 이면 공장 기본값</summary>
public sealed record ThresholdDto(
    int ThresholdId,
    string ThresholdCode,
    string Unit,
    string Description,
    int? LineId,
    string? LineCode,
    int? MachineId,
    string? MachineCode,
    int? PartId,
    string? PartNo,
    decimal Value,
    string? Note);

public sealed record ThresholdSaveRequest(int? ThresholdId, string ThresholdCode, int? LineId, int? MachineId, int? PartId, decimal Value, string? Note);

public sealed record ThresholdCodeDto(string ThresholdCode, string Unit, string Description);

// ---------------------------------------------------------------- W-10 부적합 코드

public sealed record DefectCodeAdminDto(
    string DefectCode,
    string NameEn,
    string? NameKo,
    int DisplayOrder,
    string? ColorHex,
    bool RequiresReason,
    string IntroducedRevision,
    string? PromotedFromReason,
    bool IsActive,
    int Last30Days);

/// <summary>IsNew = 신규 코드 (RevisionNo 가 없으면 새 개정을 같이 만든다)</summary>
public sealed record DefectCodeSaveRequest(
    bool IsNew,
    string DefectCode,
    string NameEn,
    string? NameKo,
    int DisplayOrder,
    string? ColorHex,
    bool IsActive,
    string? RevisionNo,
    string? RevisionSummary,
    string? PromotedFromReason);

public sealed record DefectRevisionDto(string RevisionNo, DateOnly EffectiveDate, string? Summary, string? ApprovedByName, int CodeCount);

/// <summary>AA(기타) 상세 사유 집계 — 승격 후보</summary>
public sealed record ReasonCandidateDto(string Reason, int Entries, int Quantity, DateTimeOffset LastSeenAt, int Machines);

// ---------------------------------------------------------------- W-11 사용자·수신자 그룹·기기

public sealed record UserAdminDto(
    int UserId,
    string EmployeeNo,
    string DisplayName,
    string? DisplayNameLocal,
    string? Email,
    string PreferredLanguage,
    bool IsActive,
    IReadOnlyList<string> Roles,
    bool HasPin,
    bool PinMustChange,
    bool PinLocked,
    int Fingerprints,
    DateTimeOffset? LastLoginAt,
    DateTimeOffset? LastInspectionAt);

/// <summary>InitialPin 은 신규 사용자에게만 (기존 사용자는 PIN 초기화를 따로 부른다)</summary>
public sealed record UserSaveRequest(
    int? UserId,
    string EmployeeNo,
    string DisplayName,
    string? DisplayNameLocal,
    string? Email,
    string PreferredLanguage,
    bool IsActive,
    IReadOnlyList<string> Roles,
    string? InitialPin);

public sealed record RoleDto(string RoleCode, string RoleName, string? Description);

public sealed record RecipientGroupDto(
    int GroupId,
    string GroupCode,
    string GroupName,
    string? TeamsWebhookRef,
    bool IsActive,
    IReadOnlyList<RecipientMemberDto> Members,
    IReadOnlyList<string> Rules,
    int SentLast7Days);

public sealed record RecipientMemberDto(int? UserId, string Name, string? Email);

public sealed record RecipientGroupSaveRequest(
    int? GroupId,
    string GroupCode,
    string GroupName,
    string? TeamsWebhookRef,
    bool IsActive,
    IReadOnlyList<int> UserIds,
    IReadOnlyList<string> ExternalEmails);

public sealed record DeviceAdminDto(
    Guid DeviceId,
    string DeviceType,
    string DeviceName,
    string? Model,
    string? SerialNo,
    string? AppVersion,
    bool IsBlocked,
    DateTimeOffset? BlockedAt,
    string? BlockedReason,
    DateTimeOffset RegisteredAt,
    string? RegisteredByName,
    DateTimeOffset? LastSeenAt,
    DateTimeOffset? LastTemplateSyncAt,
    bool HasKey,
    string? LastUserName);
