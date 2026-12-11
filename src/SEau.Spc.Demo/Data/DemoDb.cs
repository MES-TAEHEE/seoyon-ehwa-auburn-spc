namespace SEau.Spc.Demo.Data;

// =====================================================================================================
// 브라우저 데모용 메모리 DB.
// SQL Server 표(database/*.sql)를 같은 이름·같은 컬럼의 클래스로 옮겼다. 서비스 이식은 SQL 을 LINQ 로 바꾸는 식으로 한다.
//  - 시각은 모두 UTC DateTimeOffset (DB 의 datetime2 = UTC 와 같다). DATE 는 DateOnly.
//  - 무효·비활성은 지우지 않고 표시만 한다 (DB 와 같다). temporal 이력은 없다.
//  - 검사의 측정값·불량은 검사 객체 안에 들고 있다 (spc.Measurement / spc.DefectEntry 조인 대신).
//  - 스레드: 브라우저(WASM)는 단일 스레드라 잠금이 필요 없다.
// =====================================================================================================

public sealed class DemoDb
{
    public const string PlantCode = "SEAU";

    public PlantRow Plant { get; set; } = new();
    public List<LineRow> Lines { get; } = [];
    public List<MachineRow> Machines { get; } = [];
    public List<ShiftRow> Shifts { get; } = [];
    public List<PartRow> Parts { get; } = [];
    public List<MachinePartRunRow> Runs { get; } = [];
    public List<CtqRow> Ctqs { get; } = [];
    public List<DefectCodeRevisionRow> DefectCodeRevisions { get; } = [];
    public List<DefectCodeRow> DefectCodes { get; } = [];
    public List<ThresholdCodeRow> ThresholdCodes { get; } = [];
    public List<ThresholdRow> Thresholds { get; } = [];
    public List<ProductionTypeCodeRow> ProductionTypes { get; } = [];

    public List<RoleRow> Roles { get; } = [];
    public List<AppUserRow> Users { get; } = [];
    public List<UserRoleRow> UserRoles { get; } = [];
    public List<UserCredentialRow> Credentials { get; } = [];
    public List<DeviceRow> Devices { get; } = [];
    public List<LoginSessionRow> Sessions { get; } = [];

    /// <summary>검사 (InspectedAt 오름차순으로 유지: 끝에 붙이는 검사는 항상 가장 최근)</summary>
    public List<InspectionRow> Inspections { get; } = [];
    public Dictionary<long, InspectionRow> InspectionById { get; } = [];
    public List<ControlLimitRow> ControlLimits { get; } = [];
    public List<ProductionOutputRow> Outputs { get; } = [];
    public List<Event4MRow> Events4M { get; } = [];
    public List<ReportNoteRow> ReportNotes { get; } = [];

    public List<AlarmRuleRow> AlarmRules { get; } = [];
    public List<AlarmRow> Alarms { get; } = [];
    public Dictionary<long, AlarmRow> AlarmById { get; } = [];
    public List<AlarmNoteRow> AlarmNotes { get; } = [];
    public List<RecipientGroupRow> RecipientGroups { get; } = [];
    public List<RecipientGroupMemberRow> RecipientGroupMembers { get; } = [];
    public List<AlarmRoutingRow> AlarmRoutings { get; } = [];
    public List<NotificationRow> Notifications { get; } = [];

    // ---------------------------------------------------------------- IDENTITY

    private long _inspectionId, _measurementId, _defectEntryId, _alarmId, _alarmNoteId, _notificationId, _eventId, _outputId;
    private int _controlLimitId, _reportNoteId, _thresholdId, _userId, _groupId, _memberId, _routingId, _machineId, _partId, _ctqId;
    private long _runId;

    public long NextInspectionId() => ++_inspectionId;
    public long NextMeasurementId() => ++_measurementId;
    public long NextDefectEntryId() => ++_defectEntryId;
    public long NextAlarmId() => ++_alarmId;
    public long NextAlarmNoteId() => ++_alarmNoteId;
    public long NextNotificationId() => ++_notificationId;
    public long NextEventId() => ++_eventId;
    public long NextOutputId() => ++_outputId;
    public long NextRunId() => ++_runId;
    public int NextControlLimitId() => ++_controlLimitId;
    public int NextReportNoteId() => ++_reportNoteId;
    public int NextThresholdId() => ++_thresholdId;
    public int NextUserId() => ++_userId;
    public int NextGroupId() => ++_groupId;
    public int NextMemberId() => ++_memberId;
    public int NextRoutingId() => ++_routingId;
    public int NextMachineId() => ++_machineId;
    public int NextPartId() => ++_partId;
    public int NextCtqId() => ++_ctqId;

    /// <summary>스냅샷을 읽은 뒤 IDENTITY 시작값을 최대값으로 맞춘다</summary>
    public void SyncIdentities()
    {
        _inspectionId = Inspections.Count == 0 ? 0 : InspectionById.Keys.Max();
        _measurementId = Inspections.SelectMany(i => i.Measurements).Select(m => m.MeasurementId).DefaultIfEmpty().Max();
        _defectEntryId = Inspections.SelectMany(i => i.Defects).Select(d => d.DefectEntryId).DefaultIfEmpty().Max();
        _alarmId = Alarms.Select(a => a.AlarmId).DefaultIfEmpty().Max();
        _alarmNoteId = AlarmNotes.Select(a => a.AlarmNoteId).DefaultIfEmpty().Max();
        _notificationId = Notifications.Select(a => a.NotificationId).DefaultIfEmpty().Max();
        _eventId = Events4M.Select(a => a.EventId).DefaultIfEmpty().Max();
        _outputId = Outputs.Select(a => a.OutputId).DefaultIfEmpty().Max();
        _runId = Runs.Select(a => a.RunId).DefaultIfEmpty().Max();
        _controlLimitId = ControlLimits.Select(a => a.ControlLimitId).DefaultIfEmpty().Max();
        _reportNoteId = ReportNotes.Select(a => a.ReportNoteId).DefaultIfEmpty().Max();
        _thresholdId = Thresholds.Select(a => a.ThresholdId).DefaultIfEmpty().Max();
        _userId = Users.Select(a => a.UserId).DefaultIfEmpty().Max();
        _groupId = RecipientGroups.Select(a => a.GroupId).DefaultIfEmpty().Max();
        _memberId = RecipientGroupMembers.Select(a => a.MemberId).DefaultIfEmpty().Max();
        _routingId = AlarmRoutings.Select(a => a.RoutingId).DefaultIfEmpty().Max();
        _machineId = Machines.Select(a => a.MachineId).DefaultIfEmpty().Max();
        _partId = Parts.Select(a => a.PartId).DefaultIfEmpty().Max();
        _ctqId = Ctqs.Select(a => a.CtqId).DefaultIfEmpty().Max();
    }

    // ---------------------------------------------------------------- 조회 도우미 (자주 쓰는 조인)

    public LineRow? Line(int? lineId) => lineId is null ? null : Lines.FirstOrDefault(l => l.LineId == lineId);
    public MachineRow? Machine(int? machineId) => machineId is null ? null : Machines.FirstOrDefault(m => m.MachineId == machineId);
    public PartRow? Part(int? partId) => partId is null ? null : Parts.FirstOrDefault(p => p.PartId == partId);
    public CtqRow? Ctq(int? ctqId) => ctqId is null ? null : Ctqs.FirstOrDefault(c => c.CtqId == ctqId);
    public AppUserRow? User(int? userId) => userId is null ? null : Users.FirstOrDefault(u => u.UserId == userId);
    public string? UserName(int? userId) => User(userId)?.DisplayName;
    public bool IsMass(string productionType) => ProductionTypes.FirstOrDefault(p => p.ProductionType == productionType)?.IsMass ?? productionType == "MASS";

    public IEnumerable<string> RolesOf(int userId) => UserRoles.Where(r => r.UserId == userId).Select(r => r.RoleCode);

    /// <summary>현재 생산 중인 품번 (설비당 종료되지 않은 가장 최근 생산, 활성 품번만)</summary>
    public MachinePartRunRow? CurrentRun(int machineId) => Runs
        .Where(r => r.MachineId == machineId && r.EndedAt is null && Part(r.PartId)?.IsActive == true)
        .OrderByDescending(r => r.StartedAt).FirstOrDefault();

    /// <summary>mst.fnThreshold: 품번 > 설비 > 라인 > 공장 기본</summary>
    public decimal? Threshold(string code, int? lineId, int? machineId, int? partId) => Thresholds
        .Where(t => t.ThresholdCode == code
                    && (t.LineId is null || t.LineId == lineId)
                    && (t.MachineId is null || t.MachineId == machineId)
                    && (t.PartId is null || t.PartId == partId))
        .OrderByDescending(t => (t.PartId is null ? 0 : 4) + (t.MachineId is null ? 0 : 2) + (t.LineId is null ? 0 : 1))
        .Select(t => (decimal?)t.Value).FirstOrDefault();

    /// <summary>spc.fnCurrentControlLimit: 설비·캐비티 전용 > 공통</summary>
    public ControlLimitRow? CurrentLimit(int ctqId, int? machineId, int? cavityNo) => ControlLimits
        .Where(l => l.CtqId == ctqId && l.Status == "APPROVED" && l.EffectiveTo is null
                    && (l.MachineId is null || l.MachineId == machineId)
                    && (l.CavityNo is null || l.CavityNo == cavityNo))
        .OrderByDescending(l => (l.MachineId is null ? 0 : 2) + (l.CavityNo is null ? 0 : 1))
        .FirstOrDefault();

    /// <summary>검사 추가 (시간 순서 유지)</summary>
    public void AddInspection(InspectionRow i)
    {
        if (Inspections.Count == 0 || Inspections[^1].InspectedAt <= i.InspectedAt)
            Inspections.Add(i);
        else
        {
            var at = Inspections.FindLastIndex(x => x.InspectedAt <= i.InspectedAt) + 1;
            Inspections.Insert(at, i);
        }
        InspectionById[i.InspectionId] = i;
    }

    public void AddAlarm(AlarmRow a)
    {
        Alarms.Add(a);
        AlarmById[a.AlarmId] = a;
    }
}

// ===================================================================================================== mst

public sealed class PlantRow
{
    public string PlantCode { get; set; } = DemoDb.PlantCode;
    public string CorpCode { get; set; } = "";
    public string PlantName { get; set; } = "";
    public string TimeZoneId { get; set; } = "America/Chicago";
    public bool IsActive { get; set; } = true;
}

public sealed class LineRow
{
    public int LineId { get; set; }
    public string LineCode { get; set; } = "";
    public string LineName { get; set; } = "";
    public string ProcessType { get; set; } = "";
    public string? ExternalCode { get; set; }
    public int DisplayOrder { get; set; }
    public bool IsActive { get; set; } = true;
}

public sealed class MachineRow
{
    public int MachineId { get; set; }
    public int LineId { get; set; }
    public string MachineCode { get; set; } = "";
    public string MachineName { get; set; } = "";
    public string QrCode { get; set; } = "";
    public int? Tonnage { get; set; }
    public string? ExternalCode { get; set; }
    public int DisplayOrder { get; set; }
    public bool IsSpcTarget { get; set; } = true;
    public bool IsActive { get; set; } = true;
    public int? UpdatedBy { get; set; }
}

public sealed class ShiftRow
{
    public string ShiftCode { get; set; } = "";
    public string ShiftName { get; set; } = "";
    public TimeSpan StartLocal { get; set; }
    public TimeSpan EndLocal { get; set; }
    public bool EndsNextDay { get; set; }
    public int DisplayOrder { get; set; }
    public bool IsActive { get; set; } = true;
}

public sealed class PartRow
{
    public int PartId { get; set; }
    public string PartNo { get; set; } = "";
    public string PartName { get; set; } = "";
    public string? CustomerCode { get; set; }
    public string? CarModel { get; set; }
    public string? ExternalCode { get; set; }
    public bool IsSpcTarget { get; set; } = true;
    public bool IsActive { get; set; } = true;
    public int? UpdatedBy { get; set; }
}

public sealed class MachinePartRunRow
{
    public long RunId { get; set; }
    public int MachineId { get; set; }
    public int PartId { get; set; }
    public string? MoldCode { get; set; }
    public byte? CavityCount { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public string Source { get; set; } = "MANUAL";
    public string? SourceKey { get; set; }
    public int? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class CtqRow
{
    public int CtqId { get; set; }
    public int PartId { get; set; }
    public string CtqCode { get; set; } = "";
    public string CtqName { get; set; } = "";
    public string? CtqNameLocal { get; set; }
    public string CtqType { get; set; } = "";
    public string Unit { get; set; } = "";
    public byte DecimalPlaces { get; set; }
    public decimal? TargetValue { get; set; }
    public decimal? Lsl { get; set; }
    public decimal? Usl { get; set; }
    public byte SubgroupSize { get; set; }
    public string ChartType { get; set; } = "";
    public int? SampleIntervalMin { get; set; }
    public string DataSource { get; set; } = "";
    public bool PerCavity { get; set; }
    public string? Gauge { get; set; }
    public int DisplayOrder { get; set; }
    public bool IsActive { get; set; } = true;
    public int? UpdatedBy { get; set; }
}

public sealed class DefectCodeRevisionRow
{
    public string RevisionNo { get; set; } = "";
    public DateOnly EffectiveDate { get; set; }
    public string? Summary { get; set; }
    public int? ApprovedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class DefectCodeRow
{
    public string DefectCode { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string? NameKo { get; set; }
    public int DisplayOrder { get; set; }
    public string? ColorHex { get; set; }
    public bool RequiresReason { get; set; }
    public string IntroducedRevision { get; set; } = "";
    public string? PromotedFromReason { get; set; }
    public bool IsActive { get; set; } = true;
    public int? UpdatedBy { get; set; }
}

public sealed class ThresholdCodeRow
{
    public string ThresholdCode { get; set; } = "";
    public string Unit { get; set; } = "";
    public string Description { get; set; } = "";
}

public sealed class ThresholdRow
{
    public int ThresholdId { get; set; }
    public string ThresholdCode { get; set; } = "";
    public int? LineId { get; set; }
    public int? MachineId { get; set; }
    public int? PartId { get; set; }
    public decimal Value { get; set; }
    public string? Note { get; set; }
    public int? UpdatedBy { get; set; }
    /// <summary>temporal ValidFrom (마지막 변경 시각)</summary>
    public DateTimeOffset ValidFrom { get; set; }
}

// ===================================================================================================== sec

public sealed class RoleRow
{
    public string RoleCode { get; set; } = "";
    public string RoleName { get; set; } = "";
    public string? Description { get; set; }
}

public sealed class AppUserRow
{
    public int UserId { get; set; }
    public string EmployeeNo { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? DisplayNameLocal { get; set; }
    public string? Email { get; set; }
    public string PreferredLanguage { get; set; } = "en";
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public int? CreatedBy { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public int? UpdatedBy { get; set; }
}

public sealed class UserRoleRow
{
    public int UserId { get; set; }
    public string RoleCode { get; set; } = "";
    public DateTimeOffset GrantedAt { get; set; }
    public int? GrantedBy { get; set; }
}

/// <summary>sec.UserCredential. 데모에는 해시 대신 PIN 원문을 둔다 (공개 데모 전용 값, 실제 계정과 무관)</summary>
public sealed class UserCredentialRow
{
    public int UserId { get; set; }
    public string CredentialType { get; set; } = "PIN";
    public string Pin { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
    public bool MustChange { get; set; }
    public int FailedCount { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
}

public sealed class DeviceRow
{
    public Guid DeviceId { get; set; }
    public string DeviceType { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string? Model { get; set; }
    public string? SerialNo { get; set; }
    public string? AppVersion { get; set; }
    public bool IsBlocked { get; set; }
    public DateTimeOffset? BlockedAt { get; set; }
    public string? BlockedReason { get; set; }
    public DateTimeOffset RegisteredAt { get; set; }
    public int? RegisteredBy { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public DateTimeOffset? LastTemplateSyncAt { get; set; }
}

public sealed class LoginSessionRow
{
    public Guid SessionId { get; set; }
    public int UserId { get; set; }
    public Guid? DeviceId { get; set; }
    /// <summary>1 = 지문, 2 = PIN, 3 = 비밀번호 (sec.AuthMethodCode)</summary>
    public byte Method { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? LastActivityAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public string? EndReason { get; set; }
    public bool IsOfflineStart { get; set; }
}

// ===================================================================================================== spc

public sealed class ProductionTypeCodeRow
{
    public string ProductionType { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string NameKo { get; set; } = "";
    public bool IsMass { get; set; }
    public int DisplayOrder { get; set; }
}

public sealed class InspectionRow
{
    public long InspectionId { get; set; }
    public Guid ClientGuid { get; set; }
    public int LineId { get; set; }
    public int MachineId { get; set; }
    public int PartId { get; set; }
    public long? RunId { get; set; }
    public string? MoldCode { get; set; }
    public string ShiftCode { get; set; } = "";
    public DateOnly ProductionDate { get; set; }
    public DateTimeOffset InspectedAt { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    /// <summary>TABLET / MES / WEB / IMPORT</summary>
    public string Source { get; set; } = "";
    public string? SourceKey { get; set; }
    public string ProductionType { get; set; } = "MASS";
    public int? InspectorUserId { get; set; }
    public Guid? SessionId { get; set; }
    public Guid? DeviceId { get; set; }
    public bool IsOfflineCaptured { get; set; }
    public string? Note { get; set; }
    public bool IsVoided { get; set; }
    public string? VoidReason { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public int? UpdatedBy { get; set; }
    public string? ChangeReason { get; set; }

    public List<MeasurementRow> Measurements { get; } = [];
    public List<DefectEntryRow> Defects { get; } = [];
}

public sealed class MeasurementRow
{
    public long MeasurementId { get; set; }
    public long InspectionId { get; set; }
    public int CtqId { get; set; }
    public byte SampleNo { get; set; }
    public byte? CavityNo { get; set; }
    public decimal Value { get; set; }
    public decimal? LslSnapshot { get; set; }
    public decimal? UslSnapshot { get; set; }
    public bool OutOfSpecConfirmed { get; set; }

    /// <summary>계산 컬럼 (Value &lt; LslSnapshot OR Value &gt; UslSnapshot)</summary>
    public bool IsOutOfSpec => Value < LslSnapshot || Value > UslSnapshot;
}

public sealed class DefectEntryRow
{
    public long DefectEntryId { get; set; }
    public long InspectionId { get; set; }
    public string DefectCode { get; set; } = "";
    public int Qty { get; set; }
    public byte? CavityNo { get; set; }
    public string? Reason { get; set; }
}

public sealed class ControlLimitRow
{
    public int ControlLimitId { get; set; }
    public int PartId { get; set; }
    public int CtqId { get; set; }
    public int? MachineId { get; set; }
    public byte? CavityNo { get; set; }
    public string ChartType { get; set; } = "";
    public byte SubgroupSize { get; set; }
    public decimal CenterX { get; set; }
    public decimal UclX { get; set; }
    public decimal LclX { get; set; }
    public decimal CenterDispersion { get; set; }
    public decimal UclDispersion { get; set; }
    public decimal LclDispersion { get; set; }
    public decimal? SigmaWithin { get; set; }
    /// <summary>CALCULATED / MANUAL</summary>
    public string Method { get; set; } = "";
    public DateTimeOffset? BasisFrom { get; set; }
    public DateTimeOffset? BasisTo { get; set; }
    public int? BasisSubgroups { get; set; }
    public DateTimeOffset EffectiveFrom { get; set; }
    public DateTimeOffset? EffectiveTo { get; set; }
    /// <summary>DRAFT / APPROVED / RETIRED</summary>
    public string Status { get; set; } = "";
    public int? ApprovedBy { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public string? Note { get; set; }
    public int? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class ProductionOutputRow
{
    public long OutputId { get; set; }
    public DateOnly ProductionDate { get; set; }
    public string ShiftCode { get; set; } = "";
    public int LineId { get; set; }
    public int MachineId { get; set; }
    public int PartId { get; set; }
    public int ProducedQty { get; set; }
    public string Source { get; set; } = "SIS";
    public string? SourceKey { get; set; }
    public DateTimeOffset LoadedAt { get; set; }
}

public sealed class Event4MRow
{
    public long EventId { get; set; }
    public Guid ClientGuid { get; set; }
    public int MachineId { get; set; }
    public int? PartId { get; set; }
    public string Category { get; set; } = "";
    public string EventType { get; set; } = "";
    public DateTimeOffset OccurredAt { get; set; }
    public string? Description { get; set; }
    public string Source { get; set; } = "";
    public int? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class ReportNoteRow
{
    public int ReportNoteId { get; set; }
    public DateOnly ProductionDate { get; set; }
    public int? LineId { get; set; }
    public string Note { get; set; } = "";
    public int UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

// ===================================================================================================== alm

public sealed class AlarmRuleRow
{
    public string RuleCode { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string NameKo { get; set; } = "";
    public string Category { get; set; } = "";
    public string DefaultSeverity { get; set; } = "";
    public bool IsEnabled { get; set; } = true;
    public string? Description { get; set; }
}

public sealed class AlarmRow
{
    public long AlarmId { get; set; }
    public Guid AlarmGuid { get; set; }
    public string DedupeKey { get; set; } = "";
    public string RuleCode { get; set; } = "";
    public string Severity { get; set; } = "";
    public int? LineId { get; set; }
    public int? MachineId { get; set; }
    public int? PartId { get; set; }
    public int? CtqId { get; set; }
    public byte? CavityNo { get; set; }
    public string? DefectCode { get; set; }
    public long? InspectionId { get; set; }
    public int? ControlLimitId { get; set; }
    public DateOnly? ProductionDate { get; set; }
    public decimal? ObservedValue { get; set; }
    public decimal? LimitValue { get; set; }
    public string Message { get; set; } = "";
    public DateTimeOffset OccurredAt { get; set; }
    /// <summary>OPEN / ACK / CLOSED</summary>
    public string Status { get; set; } = "OPEN";
    public int? AssigneeUserId { get; set; }
    public int? AckBy { get; set; }
    public DateTimeOffset? AckAt { get; set; }
    public int? ClosedBy { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public int? UpdatedBy { get; set; }
}

public sealed class AlarmNoteRow
{
    public long AlarmNoteId { get; set; }
    public long AlarmId { get; set; }
    public string NoteText { get; set; } = "";
    public int CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class RecipientGroupRow
{
    public int GroupId { get; set; }
    public string GroupCode { get; set; } = "";
    public string GroupName { get; set; } = "";
    public string? TeamsWebhookRef { get; set; }
    public bool IsActive { get; set; } = true;
    public int? UpdatedBy { get; set; }
}

public sealed class RecipientGroupMemberRow
{
    public int MemberId { get; set; }
    public int GroupId { get; set; }
    public int? UserId { get; set; }
    public string? ExternalEmail { get; set; }
    public int? AddedBy { get; set; }
    public DateTimeOffset AddedAt { get; set; }
}

public sealed class AlarmRoutingRow
{
    public int RoutingId { get; set; }
    public string RuleCode { get; set; } = "";
    public string MinSeverity { get; set; } = "";
    public int? LineId { get; set; }
    public int GroupId { get; set; }
    /// <summary>EMAIL / TEAMS</summary>
    public string Channel { get; set; } = "";
    public bool IsActive { get; set; } = true;
}

public sealed class NotificationRow
{
    public long NotificationId { get; set; }
    public long AlarmId { get; set; }
    public int? RoutingId { get; set; }
    public string Channel { get; set; } = "";
    public string Target { get; set; } = "";
    /// <summary>PENDING / SENT / FAILED</summary>
    public string Status { get; set; } = "PENDING";
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? SentAt { get; set; }
}
