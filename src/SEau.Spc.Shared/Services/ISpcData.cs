using SEau.Spc.Contracts;

namespace SEau.Spc.Shared.Services;

/// <summary>
/// 화면이 쓰는 데이터 접근. 웹은 같은 프로세스의 업무 서비스를 직접 부르고(InProcessSpcData),
/// 앱은 REST API 를 부른다. 어느 쪽이든 오류는 <see cref="SpcDataException"/> 으로 온다.
/// </summary>
public interface ISpcData
{
    Task<IReadOnlyList<LineDto>> GetLinesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<StreamDto>> GetStreamsAsync(int? lineId, int? machineId, int days, CancellationToken ct = default);
    Task<DailyDashboardDto> GetDailyAsync(DateOnly? date, int? lineId, CancellationToken ct = default);
    Task<MonthlyDashboardDto> GetMonthlyAsync(int? year, int? month, int? lineId, CancellationToken ct = default);
    Task<ParetoResponse> GetParetoAsync(string dimension, DefectFilter filter, CancellationToken ct = default);
    Task<DefectRateResponse> GetDefectRateAsync(DefectFilter filter, string granularity, string breakdown, CancellationToken ct = default);
    Task<ReportNoteDto?> SaveReportNoteAsync(ReportNoteRequest request, CancellationToken ct = default);

    Task<ChartResponse> GetChartAsync(int ctqId, int? machineId, int? cavityNo, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct = default);
    Task<CapabilityResponse> GetCapabilityAsync(int ctqId, int? machineId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct = default);
    Task<IReadOnlyList<ControlLimitDto>> GetLimitsAsync(int ctqId, CancellationToken ct = default);
    Task<ControlLimitDto> CalculateLimitAsync(CalculateLimitRequest request, CancellationToken ct = default);
    Task<ControlLimitDto> CreateManualLimitAsync(ManualLimitRequest request, CancellationToken ct = default);
    Task<ControlLimitDto> ApproveLimitAsync(int controlLimitId, CancellationToken ct = default);

    Task<IReadOnlyList<AlarmSummaryDto>> GetAlarmsAsync(string? status, int? machineId, int take, CancellationToken ct = default);
    Task<AlarmDetailDto> GetAlarmAsync(long alarmId, CancellationToken ct = default);
    Task<AlarmDetailDto> AcknowledgeAlarmAsync(long alarmId, AlarmAckRequest request, CancellationToken ct = default);
    Task<AlarmDetailDto> CloseAlarmAsync(long alarmId, AlarmCloseRequest request, CancellationToken ct = default);
    Task<AlarmNoteDto> AddAlarmNoteAsync(long alarmId, AlarmNoteRequest request, CancellationToken ct = default);

    Task<IReadOnlyList<InspectionSummaryDto>> GetInspectionsAsync(int? machineId, bool mine, DateOnly? date, int take, CancellationToken ct = default);
    Task<InspectionDto> GetInspectionAsync(long inspectionId, CancellationToken ct = default);
    Task VoidInspectionAsync(long inspectionId, VoidInspectionRequest request, CancellationToken ct = default);

    Task<MasterSnapshot> GetSnapshotAsync(CancellationToken ct = default);

    // 검사 입력 (T-01)
    Task<ScanResponse> ScanAsync(string qrCode, CancellationToken ct = default);
    Task<IReadOnlyList<PartDto>> SearchPartsAsync(string? query, CancellationToken ct = default);
    Task<IReadOnlyList<CtqDto>> GetPartCtqsAsync(int partId, CancellationToken ct = default);
    Task<InspectionSubmitResponse> SubmitInspectionAsync(InspectionSubmitRequest request, CancellationToken ct = default);

    // 기준정보 관리 (W-08 ~ W-11). 조회·저장 모두 관리자, 사용자·기기 변경은 시스템 관리자
    Task<IReadOnlyList<MachineAdminDto>> GetMachinesAdminAsync(CancellationToken ct = default);
    Task<int> SaveMachineAsync(MachineSaveRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<PartAdminDto>> GetPartsAdminAsync(CancellationToken ct = default);
    Task<int> SavePartAsync(PartSaveRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<RunAdminDto>> GetRunsAsync(int machineId, CancellationToken ct = default);
    Task<long> StartRunAsync(StartRunRequest request, CancellationToken ct = default);
    Task EndRunAsync(long runId, CancellationToken ct = default);

    Task<IReadOnlyList<CtqAdminDto>> GetCtqsAdminAsync(int? partId, CancellationToken ct = default);
    Task<int> SaveCtqAsync(CtqSaveRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<ThresholdCodeDto>> GetThresholdCodesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<ThresholdDto>> GetThresholdsAsync(CancellationToken ct = default);
    Task<int> SaveThresholdAsync(ThresholdSaveRequest request, CancellationToken ct = default);
    Task DeleteThresholdAsync(int thresholdId, CancellationToken ct = default);

    Task<IReadOnlyList<DefectCodeAdminDto>> GetDefectCodesAdminAsync(CancellationToken ct = default);
    Task<IReadOnlyList<DefectRevisionDto>> GetDefectRevisionsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<ReasonCandidateDto>> GetOtherReasonsAsync(CancellationToken ct = default);
    Task SaveDefectCodeAsync(DefectCodeSaveRequest request, CancellationToken ct = default);

    Task<IReadOnlyList<RoleDto>> GetRolesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<UserAdminDto>> GetUsersAsync(CancellationToken ct = default);
    Task<int> SaveUserAsync(UserSaveRequest request, CancellationToken ct = default);
    Task ResetPinAsync(int userId, string newPin, CancellationToken ct = default);
    Task UnlockPinAsync(int userId, CancellationToken ct = default);
    Task<IReadOnlyList<RecipientGroupDto>> GetRecipientGroupsAsync(CancellationToken ct = default);
    Task<int> SaveRecipientGroupAsync(RecipientGroupSaveRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<DeviceAdminDto>> GetDevicesAsync(CancellationToken ct = default);
    Task BlockDeviceAsync(Guid deviceId, string reason, CancellationToken ct = default);
    Task UnblockDeviceAsync(Guid deviceId, CancellationToken ct = default);
}

/// <summary>업무 오류 (권한·검증·충돌 등). Message 는 사용자에게 그대로 보여 줄 수 있는 문장</summary>
public sealed class SpcDataException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

public enum LiveUpdateKind
{
    Inspection,
    Alarm,
    ControlLimit,
}

/// <summary>
/// 화면 실시간 갱신 신호 (NFR-02). 웹은 같은 프로세스에서 검사 저장·알람 변경 시 바로 알린다.
/// 화면은 이 신호 + 주기 새로고침(안전망)을 같이 쓴다.
/// </summary>
public interface ILiveUpdates
{
    event Action<LiveUpdateKind>? Changed;
}

/// <summary>신호를 보낼 수 없는 호스트용 (주기 새로고침만)</summary>
public sealed class NoLiveUpdates : ILiveUpdates
{
    public event Action<LiveUpdateKind>? Changed { add { } remove { } }
}
