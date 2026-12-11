using SEau.Spc.Contracts;

namespace SEau.Spc.Shared.Services;

/// <summary>앱에 REST 클라이언트가 붙기 전 임시 구현: 조회 화면은 "서버 미연결" 안내를 띄운다</summary>
public sealed class NotConnectedSpcData : ISpcData
{
    private static Task<T> Fail<T>() => Task.FromException<T>(new SpcDataException(503, "not_connected", "The SPC server is not connected on this device yet."));

    public Task<IReadOnlyList<LineDto>> GetLinesAsync(CancellationToken ct = default) => Fail<IReadOnlyList<LineDto>>();
    public Task<IReadOnlyList<StreamDto>> GetStreamsAsync(int? lineId, int? machineId, int days, CancellationToken ct = default) => Fail<IReadOnlyList<StreamDto>>();
    public Task<DailyDashboardDto> GetDailyAsync(DateOnly? date, int? lineId, CancellationToken ct = default) => Fail<DailyDashboardDto>();
    public Task<MonthlyDashboardDto> GetMonthlyAsync(int? year, int? month, int? lineId, CancellationToken ct = default) => Fail<MonthlyDashboardDto>();
    public Task<ParetoResponse> GetParetoAsync(string dimension, DefectFilter filter, CancellationToken ct = default) => Fail<ParetoResponse>();
    public Task<DefectRateResponse> GetDefectRateAsync(DefectFilter filter, string granularity, string breakdown, CancellationToken ct = default) => Fail<DefectRateResponse>();
    public Task<ReportNoteDto?> SaveReportNoteAsync(ReportNoteRequest request, CancellationToken ct = default) => Fail<ReportNoteDto?>();
    public Task<ChartResponse> GetChartAsync(int ctqId, int? machineId, int? cavityNo, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct = default) => Fail<ChartResponse>();
    public Task<CapabilityResponse> GetCapabilityAsync(int ctqId, int? machineId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct = default) => Fail<CapabilityResponse>();
    public Task<IReadOnlyList<ControlLimitDto>> GetLimitsAsync(int ctqId, CancellationToken ct = default) => Fail<IReadOnlyList<ControlLimitDto>>();
    public Task<ControlLimitDto> CalculateLimitAsync(CalculateLimitRequest request, CancellationToken ct = default) => Fail<ControlLimitDto>();
    public Task<ControlLimitDto> CreateManualLimitAsync(ManualLimitRequest request, CancellationToken ct = default) => Fail<ControlLimitDto>();
    public Task<ControlLimitDto> ApproveLimitAsync(int controlLimitId, CancellationToken ct = default) => Fail<ControlLimitDto>();
    public Task<IReadOnlyList<AlarmSummaryDto>> GetAlarmsAsync(string? status, int? machineId, int take, CancellationToken ct = default) => Fail<IReadOnlyList<AlarmSummaryDto>>();
    public Task<AlarmDetailDto> GetAlarmAsync(long alarmId, CancellationToken ct = default) => Fail<AlarmDetailDto>();
    public Task<AlarmDetailDto> AcknowledgeAlarmAsync(long alarmId, AlarmAckRequest request, CancellationToken ct = default) => Fail<AlarmDetailDto>();
    public Task<AlarmDetailDto> CloseAlarmAsync(long alarmId, AlarmCloseRequest request, CancellationToken ct = default) => Fail<AlarmDetailDto>();
    public Task<AlarmNoteDto> AddAlarmNoteAsync(long alarmId, AlarmNoteRequest request, CancellationToken ct = default) => Fail<AlarmNoteDto>();
    public Task<IReadOnlyList<InspectionSummaryDto>> GetInspectionsAsync(int? machineId, bool mine, DateOnly? date, int take, CancellationToken ct = default) => Fail<IReadOnlyList<InspectionSummaryDto>>();
    public Task<InspectionDto> GetInspectionAsync(long inspectionId, CancellationToken ct = default) => Fail<InspectionDto>();
    public Task VoidInspectionAsync(long inspectionId, VoidInspectionRequest request, CancellationToken ct = default) => Fail<bool>();
    public Task<MasterSnapshot> GetSnapshotAsync(CancellationToken ct = default) => Fail<MasterSnapshot>();
    public Task<ScanResponse> ScanAsync(string qrCode, CancellationToken ct = default) => Fail<ScanResponse>();
    public Task<IReadOnlyList<PartDto>> SearchPartsAsync(string? query, CancellationToken ct = default) => Fail<IReadOnlyList<PartDto>>();
    public Task<IReadOnlyList<CtqDto>> GetPartCtqsAsync(int partId, CancellationToken ct = default) => Fail<IReadOnlyList<CtqDto>>();
    public Task<InspectionSubmitResponse> SubmitInspectionAsync(InspectionSubmitRequest request, CancellationToken ct = default) => Fail<InspectionSubmitResponse>();

    public Task<IReadOnlyList<MachineAdminDto>> GetMachinesAdminAsync(CancellationToken ct = default) => Fail<IReadOnlyList<MachineAdminDto>>();
    public Task<int> SaveMachineAsync(MachineSaveRequest request, CancellationToken ct = default) => Fail<int>();
    public Task<IReadOnlyList<PartAdminDto>> GetPartsAdminAsync(CancellationToken ct = default) => Fail<IReadOnlyList<PartAdminDto>>();
    public Task<int> SavePartAsync(PartSaveRequest request, CancellationToken ct = default) => Fail<int>();
    public Task<IReadOnlyList<RunAdminDto>> GetRunsAsync(int machineId, CancellationToken ct = default) => Fail<IReadOnlyList<RunAdminDto>>();
    public Task<long> StartRunAsync(StartRunRequest request, CancellationToken ct = default) => Fail<long>();
    public Task EndRunAsync(long runId, CancellationToken ct = default) => Fail<bool>();
    public Task<IReadOnlyList<CtqAdminDto>> GetCtqsAdminAsync(int? partId, CancellationToken ct = default) => Fail<IReadOnlyList<CtqAdminDto>>();
    public Task<int> SaveCtqAsync(CtqSaveRequest request, CancellationToken ct = default) => Fail<int>();
    public Task<IReadOnlyList<ThresholdCodeDto>> GetThresholdCodesAsync(CancellationToken ct = default) => Fail<IReadOnlyList<ThresholdCodeDto>>();
    public Task<IReadOnlyList<ThresholdDto>> GetThresholdsAsync(CancellationToken ct = default) => Fail<IReadOnlyList<ThresholdDto>>();
    public Task<int> SaveThresholdAsync(ThresholdSaveRequest request, CancellationToken ct = default) => Fail<int>();
    public Task DeleteThresholdAsync(int thresholdId, CancellationToken ct = default) => Fail<bool>();
    public Task<IReadOnlyList<DefectCodeAdminDto>> GetDefectCodesAdminAsync(CancellationToken ct = default) => Fail<IReadOnlyList<DefectCodeAdminDto>>();
    public Task<IReadOnlyList<DefectRevisionDto>> GetDefectRevisionsAsync(CancellationToken ct = default) => Fail<IReadOnlyList<DefectRevisionDto>>();
    public Task<IReadOnlyList<ReasonCandidateDto>> GetOtherReasonsAsync(CancellationToken ct = default) => Fail<IReadOnlyList<ReasonCandidateDto>>();
    public Task SaveDefectCodeAsync(DefectCodeSaveRequest request, CancellationToken ct = default) => Fail<bool>();
    public Task<IReadOnlyList<RoleDto>> GetRolesAsync(CancellationToken ct = default) => Fail<IReadOnlyList<RoleDto>>();
    public Task<IReadOnlyList<UserAdminDto>> GetUsersAsync(CancellationToken ct = default) => Fail<IReadOnlyList<UserAdminDto>>();
    public Task<int> SaveUserAsync(UserSaveRequest request, CancellationToken ct = default) => Fail<int>();
    public Task ResetPinAsync(int userId, string newPin, CancellationToken ct = default) => Fail<bool>();
    public Task UnlockPinAsync(int userId, CancellationToken ct = default) => Fail<bool>();
    public Task<IReadOnlyList<RecipientGroupDto>> GetRecipientGroupsAsync(CancellationToken ct = default) => Fail<IReadOnlyList<RecipientGroupDto>>();
    public Task<int> SaveRecipientGroupAsync(RecipientGroupSaveRequest request, CancellationToken ct = default) => Fail<int>();
    public Task<IReadOnlyList<DeviceAdminDto>> GetDevicesAsync(CancellationToken ct = default) => Fail<IReadOnlyList<DeviceAdminDto>>();
    public Task BlockDeviceAsync(Guid deviceId, string reason, CancellationToken ct = default) => Fail<bool>();
    public Task UnblockDeviceAsync(Guid deviceId, CancellationToken ct = default) => Fail<bool>();
}
