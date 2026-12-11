using SEau.Spc.Contracts;
using SEau.Spc.Demo.Data;
using SEau.Spc.Demo.Services;
using SEau.Spc.Shared.Services;

namespace SEau.Spc.Demo.Host;

/// <summary>화면 실시간 갱신 신호 (브라우저 안 공용). 검사 저장·알람 변경·관리한계 승인 시 Publish</summary>
public sealed class LiveUpdates : ILiveUpdates
{
    public event Action<LiveUpdateKind>? Changed;

    public void Publish(LiveUpdateKind kind) => Changed?.Invoke(kind);
}

/// <summary>
/// 웹 화면용 데이터 접근 (브라우저 데모). 서버의 InProcessSpcData 와 같은 모양으로 메모리 DB 의 업무 서비스를 부른다.
/// 권한 규칙도 서버와 같다 (검사원·관리자·시스템 관리자).
/// </summary>
public sealed class BrowserSpcData(
    UserSession session,
    SpcOptions options,
    AuthService auth,
    DashboardService dashboard,
    AnalyticsService analytics,
    SpcService spc,
    AlarmService alarms,
    InspectionService inspections,
    MasterDataService master,
    AdminService admin,
    DeviceService devices,
    DemoPlantSim plant,
    LiveUpdates live) : ISpcData
{
    public Task<IReadOnlyList<LineDto>> GetLinesAsync(CancellationToken ct = default)
        => Run(a => dashboard.GetLinesAsync(a.PlantCode, ct));

    public Task<IReadOnlyList<StreamDto>> GetStreamsAsync(int? lineId, int? machineId, int days, CancellationToken ct = default)
        => Run(a => dashboard.GetStreamsAsync(a.PlantCode, lineId, machineId, days, ct));

    public Task<DailyDashboardDto> GetDailyAsync(DateOnly? date, int? lineId, CancellationToken ct = default)
        => Run(a => dashboard.GetDailyAsync(a.PlantCode, date, lineId, ct));

    public Task<MonthlyDashboardDto> GetMonthlyAsync(int? year, int? month, int? lineId, CancellationToken ct = default)
        => Run(a => analytics.GetMonthlyAsync(a.PlantCode, year, month, lineId, ct));

    public Task<ParetoResponse> GetParetoAsync(string dimension, DefectFilter filter, CancellationToken ct = default)
        => Run(a => analytics.GetParetoAsync(a.PlantCode, dimension, filter, ct));

    public Task<DefectRateResponse> GetDefectRateAsync(DefectFilter filter, string granularity, string breakdown, CancellationToken ct = default)
        => Run(a => analytics.GetDefectRateAsync(a.PlantCode, filter, granularity, breakdown, ct));

    public Task<ReportNoteDto?> SaveReportNoteAsync(ReportNoteRequest request, CancellationToken ct = default)
        => Run(a => analytics.SaveNoteAsync(a, request, ct), Manager);

    public Task<ChartResponse> GetChartAsync(int ctqId, int? machineId, int? cavityNo, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct = default)
        => Run(a => spc.GetChartAsync(a, ctqId, machineId, cavityNo, from, to, ct));

    public Task<CapabilityResponse> GetCapabilityAsync(int ctqId, int? machineId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct = default)
        => Run(a => spc.GetCapabilityAsync(a, ctqId, machineId, from, to, ct));

    public Task<IReadOnlyList<ControlLimitDto>> GetLimitsAsync(int ctqId, CancellationToken ct = default)
        => Run(a => spc.ListLimitsAsync(a, ctqId, ct));

    public Task<ControlLimitDto> CalculateLimitAsync(CalculateLimitRequest request, CancellationToken ct = default)
        => Run(a => spc.CalculateDraftAsync(a, request, ct), Manager);

    public Task<ControlLimitDto> CreateManualLimitAsync(ManualLimitRequest request, CancellationToken ct = default)
        => Run(a => spc.CreateManualDraftAsync(a, request, ct), Manager);

    public async Task<ControlLimitDto> ApproveLimitAsync(int controlLimitId, CancellationToken ct = default)
    {
        var result = await Run(a => spc.ApproveAsync(a, controlLimitId, ct), Manager);
        live.Publish(LiveUpdateKind.ControlLimit);
        return result;
    }

    public Task<IReadOnlyList<AlarmSummaryDto>> GetAlarmsAsync(string? status, int? machineId, int take, CancellationToken ct = default)
        => Run(a => alarms.ListAsync(a, status, machineId, take, ct));

    public Task<AlarmDetailDto> GetAlarmAsync(long alarmId, CancellationToken ct = default)
        => Run(a => alarms.GetAsync(a, alarmId, ct));

    public async Task<AlarmDetailDto> AcknowledgeAlarmAsync(long alarmId, AlarmAckRequest request, CancellationToken ct = default)
    {
        var result = await Run(a => alarms.AcknowledgeAsync(a, alarmId, request, ct), Inspector);
        live.Publish(LiveUpdateKind.Alarm);
        return result;
    }

    public async Task<AlarmDetailDto> CloseAlarmAsync(long alarmId, AlarmCloseRequest request, CancellationToken ct = default)
    {
        var result = await Run(a => alarms.CloseAsync(a, alarmId, request, ct), Manager);
        live.Publish(LiveUpdateKind.Alarm);
        return result;
    }

    public Task<AlarmNoteDto> AddAlarmNoteAsync(long alarmId, AlarmNoteRequest request, CancellationToken ct = default)
        => Run(a => alarms.AddNoteAsync(a, alarmId, request, ct), Inspector);

    public Task<IReadOnlyList<InspectionSummaryDto>> GetInspectionsAsync(int? machineId, bool mine, DateOnly? date, int take, CancellationToken ct = default)
        => Run(a => inspections.ListRecentAsync(a, machineId, mine, take, ct, date));

    public Task<InspectionDto> GetInspectionAsync(long inspectionId, CancellationToken ct = default)
        => Run(a => inspections.GetAsync(a, inspectionId, ct));

    public async Task VoidInspectionAsync(long inspectionId, VoidInspectionRequest request, CancellationToken ct = default)
    {
        await Run(async a => { await inspections.VoidAsync(a, inspectionId, request, ct); return true; }, Inspector);
        live.Publish(LiveUpdateKind.Inspection);
    }

    public Task<MasterSnapshot> GetSnapshotAsync(CancellationToken ct = default)
        => Run(a => master.GetSnapshotAsync(a.PlantCode, ct));

    // ---------------------------------------------------------------- 검사 입력 (T-01)

    public Task<ScanResponse> ScanAsync(string qrCode, CancellationToken ct = default)
        => Run(a => master.ScanAsync(a.PlantCode, qrCode, ct), Inspector);

    public Task<IReadOnlyList<PartDto>> SearchPartsAsync(string? query, CancellationToken ct = default)
        => Run(a => master.SearchPartsAsync(a.PlantCode, query, 20, ct), Inspector);

    public Task<IReadOnlyList<CtqDto>> GetPartCtqsAsync(int partId, CancellationToken ct = default)
        => Run(a => master.GetCtqsAsync(a.PlantCode, partId, ct), Inspector);

    /// <summary>서버와 같은 순서: 저장 → 실시간 신호 → 알람 평가(실패해도 저장은 유지)</summary>
    public async Task<InspectionSubmitResponse> SubmitInspectionAsync(InspectionSubmitRequest request, CancellationToken ct = default)
    {
        var result = await Run(a => inspections.SubmitAsync(a, request, ct), Inspector);
        if (result.WasDuplicate)
            return result;
        live.Publish(LiveUpdateKind.Inspection);
        try
        {
            result = result with { RaisedAlarms = await alarms.EvaluateInspectionAsync(result.InspectionId, ct) };
            if (result.RaisedAlarms.Count > 0)
                live.Publish(LiveUpdateKind.Alarm);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"Alarm evaluation failed for inspection {result.InspectionId}: {ex}");
        }
        return result;
    }

    // ---------------------------------------------------------------- 기준정보 관리 (W-08 ~ W-11)

    public Task<IReadOnlyList<MachineAdminDto>> GetMachinesAdminAsync(CancellationToken ct = default) => Run(a => admin.ListMachinesAsync(a, ct), Manager);
    public Task<int> SaveMachineAsync(MachineSaveRequest request, CancellationToken ct = default) => Changed(Run(a => admin.SaveMachineAsync(a, request, ct), Manager));
    public Task<IReadOnlyList<PartAdminDto>> GetPartsAdminAsync(CancellationToken ct = default) => Run(a => admin.ListPartsAsync(a, ct), Manager);
    public Task<int> SavePartAsync(PartSaveRequest request, CancellationToken ct = default) => Changed(Run(a => admin.SavePartAsync(a, request, ct), Manager));
    public Task<IReadOnlyList<RunAdminDto>> GetRunsAsync(int machineId, CancellationToken ct = default) => Run(a => admin.ListRunsAsync(a, machineId, ct), Manager);
    public Task<long> StartRunAsync(StartRunRequest request, CancellationToken ct = default) => Changed(Run(a => admin.StartRunAsync(a, request, ct), Manager));
    public Task EndRunAsync(long runId, CancellationToken ct = default) => Changed(Run(async a => { await admin.EndRunAsync(a, runId, ct); return true; }, Manager));

    public Task<IReadOnlyList<CtqAdminDto>> GetCtqsAdminAsync(int? partId, CancellationToken ct = default) => Run(a => admin.ListCtqsAsync(a, partId, ct), Manager);
    public Task<int> SaveCtqAsync(CtqSaveRequest request, CancellationToken ct = default) => Changed(Run(a => admin.SaveCtqAsync(a, request, ct), Manager));
    public Task<IReadOnlyList<ThresholdCodeDto>> GetThresholdCodesAsync(CancellationToken ct = default) => Run(_ => admin.ListThresholdCodesAsync(ct), Manager);
    public Task<IReadOnlyList<ThresholdDto>> GetThresholdsAsync(CancellationToken ct = default) => Run(a => admin.ListThresholdsAsync(a, ct), Manager);
    public Task<int> SaveThresholdAsync(ThresholdSaveRequest request, CancellationToken ct = default) => Run(a => admin.SaveThresholdAsync(a, request, ct), Manager);
    public Task DeleteThresholdAsync(int thresholdId, CancellationToken ct = default) => Run(async a => { await admin.DeleteThresholdAsync(a, thresholdId, ct); return true; }, Manager);

    public Task<IReadOnlyList<DefectCodeAdminDto>> GetDefectCodesAdminAsync(CancellationToken ct = default) => Run(a => admin.ListDefectCodesAsync(a, ct), Manager);
    public Task<IReadOnlyList<DefectRevisionDto>> GetDefectRevisionsAsync(CancellationToken ct = default) => Run(a => admin.ListDefectRevisionsAsync(a, ct), Manager);
    public Task<IReadOnlyList<ReasonCandidateDto>> GetOtherReasonsAsync(CancellationToken ct = default) => Run(a => admin.ListOtherReasonsAsync(a, ct), Manager);
    public Task SaveDefectCodeAsync(DefectCodeSaveRequest request, CancellationToken ct = default) => Run(async a => { await admin.SaveDefectCodeAsync(a, request, ct); return true; }, Manager);

    public Task<IReadOnlyList<RoleDto>> GetRolesAsync(CancellationToken ct = default) => Run(_ => admin.ListRolesAsync(ct), Manager);
    public Task<IReadOnlyList<UserAdminDto>> GetUsersAsync(CancellationToken ct = default) => Run(a => admin.ListUsersAsync(a, ct), Manager);
    public Task<int> SaveUserAsync(UserSaveRequest request, CancellationToken ct = default) => Changed(Run(a => admin.SaveUserAsync(a, request, ct), Admin));
    public Task ResetPinAsync(int userId, string newPin, CancellationToken ct = default) => Run(async a => { await auth.SetPinAsync(a, userId, new SetPinRequest(newPin), ct); return true; }, Manager);
    public Task UnlockPinAsync(int userId, CancellationToken ct = default) => Run(async a => { await admin.UnlockPinAsync(a, userId, ct); return true; }, Manager);
    public Task<IReadOnlyList<RecipientGroupDto>> GetRecipientGroupsAsync(CancellationToken ct = default) => Run(a => admin.ListGroupsAsync(a, ct), Manager);
    public Task<int> SaveRecipientGroupAsync(RecipientGroupSaveRequest request, CancellationToken ct = default) => Run(a => admin.SaveGroupAsync(a, request, ct), Manager);
    public Task<IReadOnlyList<DeviceAdminDto>> GetDevicesAsync(CancellationToken ct = default) => Run(a => admin.ListDevicesAsync(a, ct), Manager);
    public Task BlockDeviceAsync(Guid deviceId, string reason, CancellationToken ct = default) => Run(async a => { await devices.BlockAsync(a, deviceId, reason, ct); return true; }, Admin);
    public Task UnblockDeviceAsync(Guid deviceId, CancellationToken ct = default) => Run(async a => { await devices.UnblockAsync(a, deviceId, ct); return true; }, Admin);

    // ------------------------------------------------------------------

    private static readonly string[] Inspector = [Roles.Inspector, Roles.QaManager, Roles.SysAdmin];
    private static readonly string[] Manager = [Roles.QaManager, Roles.SysAdmin];
    private static readonly string[] Admin = [Roles.SysAdmin];

    /// <summary>기준정보(생산 품번·CTQ·사용자)가 바뀌면 데모 공장이 다시 읽게 한다</summary>
    private async Task<T> Changed<T>(Task<T> call)
    {
        var result = await call;
        plant.InvalidateContext();
        return result;
    }

    private async Task Changed(Task call)
    {
        await call;
        plant.InvalidateContext();
    }

    private async Task<T> Run<T>(Func<Actor, Task<T>> call, string[]? roles = null)
    {
        if (session is not { UserId: { } userId, SessionId: { } sessionId })
            throw new SpcDataException(401, "unauthenticated", "Please sign in.");
        if (!await auth.IsSessionActiveAsync(sessionId, CancellationToken.None))
        {
            session.SignOut();
            throw new SpcDataException(401, "session_ended", "Your session has ended. Please sign in again.");
        }
        if (roles is not null && !session.HasAnyRole(roles))
            throw new SpcDataException(403, ApiErrorCodes.Forbidden, "You do not have permission for this action.");

        // 화면이 먼저 그려지도록 한 번 양보한다 (WASM 은 단일 스레드)
        await Task.Yield();
        try
        {
            return await call(new Actor(userId, options.PlantCode, sessionId, null, session.Roles));
        }
        catch (ApiException ex)
        {
            var extra = ex.Errors?.Values.SelectMany(v => v).Where(m => m != ex.Message).Distinct().ToList() ?? [];
            throw new SpcDataException(ex.Status, ex.Code, extra.Count == 0 ? ex.Message : $"{ex.Message} {string.Join(" ", extra)}");
        }
    }
}
