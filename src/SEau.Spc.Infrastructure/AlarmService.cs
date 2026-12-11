using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using SEau.Spc.Contracts;
using SEau.Spc.Engine;

namespace SEau.Spc.Infrastructure;

public sealed class AlarmOptions
{
    public const string Section = "Alarms";

    /// <summary>메일·Teams 본문의 링크 기준 주소 (예: https://spc.seau.local)</summary>
    public string? PublicBaseUrl { get; set; }

    public SmtpOptions Smtp { get; set; } = new();
    public TeamsOptions Teams { get; set; } = new();

    /// <summary>백그라운드 작업(발송·일일 평가) 실행 여부. 통합 테스트에서는 끈다</summary>
    public bool WorkersEnabled { get; set; } = true;

    public int NotificationPollSeconds { get; set; } = 15;
    public int DailyEvaluationMinutes { get; set; } = 10;

    /// <summary>일 Cpk 판정에 필요한 최소 부분군 수 (적으면 판정하지 않음)</summary>
    public int MinSubgroupsForDailyCpk { get; set; } = 10;

    /// <summary>런·트렌드 판정에 쓰는 직전 부분군 수</summary>
    public int RuleWindow { get; set; } = 15;
}

public sealed class SmtpOptions
{
    public string? Host { get; set; }
    public int Port { get; set; } = 587;
    public bool EnableSsl { get; set; } = true;
    public string? UserName { get; set; }
    public string? Password { get; set; }
    public string? From { get; set; }
}

public sealed class TeamsOptions
{
    /// <summary>웹훅 키 이름(alm.RecipientGroup.TeamsWebhookRef) → Teams Workflows 웹훅 URL. URL 은 비밀값</summary>
    public Dictionary<string, string> Webhooks { get; set; } = [];
}

/// <summary>
/// 알람 생성·조회·처리 (FR-AL-01~06).
/// 생성 경로: 검사 저장 직후(규격 이탈·관리한계 이탈·런 룰·불량 급증) + 주기 평가(Cpk 미달·불량률 초과).
/// 알람 1건 = 같은 트랜잭션에서 발송 대기열(alm.Notification) + 외부 이벤트(ifc.OutboundEvent)까지 기록.
/// </summary>
public sealed class AlarmService(SqlConnectionFactory db, AlarmOptions options, TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // ---------------------------------------------------------------- 평가

    /// <summary>검사 1건 저장 직후 평가. 생성된 알람 룰 코드 목록을 돌려준다</summary>
    public async Task<IReadOnlyList<string>> EvaluateInspectionAsync(long inspectionId, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var h = await conn.QuerySingleOrDefaultAsync<InspectionRow>(new CommandDefinition("""
            SELECT i.InspectionId, i.PlantCode, i.LineId, i.MachineId, i.PartId, i.InspectedAt, i.ProductionDate, i.IsVoided,
                   p.IsMass, m.MachineCode, pt.PartNo
            FROM spc.Inspection AS i
            JOIN spc.ProductionTypeCode AS p ON p.ProductionType = i.ProductionType
            JOIN mst.Machine AS m ON m.MachineId = i.MachineId
            JOIN mst.Part AS pt ON pt.PartId = i.PartId
            WHERE i.InspectionId = @inspectionId
            """, new { inspectionId }, cancellationToken: ct));
        if (h is null || h.IsVoided)
            return [];

        var raised = new List<string>();
        var at = Db.FromUtc(h.InspectedAt);
        var prodDate = DateOnly.FromDateTime(h.ProductionDate);
        AlarmDraft Draft(string rule, string key) => new(h.PlantCode, rule, key, at, h.LineId, h.MachineId, h.PartId) { InspectionId = h.InspectionId, ProductionDate = prodDate };

        // 1) 규격 이탈: 생산 구분과 관계없이 (초품 규격 이탈도 알린다)
        var oos = await conn.QueryAsync<OutOfSpecRow>(new CommandDefinition("""
            SELECT m.CtqId, c.CtqCode, c.Unit, m.CavityNo, m.Value, m.LslSnapshot, m.UslSnapshot
            FROM spc.Measurement AS m JOIN mst.Ctq AS c ON c.CtqId = m.CtqId
            WHERE m.InspectionId = @inspectionId AND m.IsOutOfSpec = 1
            ORDER BY m.CtqId, m.SampleNo
            """, new { inspectionId }, cancellationToken: ct));
        foreach (var g in oos.GroupBy(o => o.CtqId))
        {
            var worst = g.OrderByDescending(o => Math.Max((o.Value - (o.UslSnapshot ?? o.Value)), ((o.LslSnapshot ?? o.Value) - o.Value))).First();
            var limit = worst.UslSnapshot is { } u && worst.Value > u ? u : worst.LslSnapshot;
            var msg = $"{h.MachineCode} / {h.PartNo} / {worst.CtqCode}: {Fmt(worst.Value)} {worst.Unit} is outside spec "
                    + $"[{Fmt(worst.LslSnapshot)} – {Fmt(worst.UslSnapshot)}] ({g.Count()} value(s)).";
            if (await RaiseAsync(conn, Draft(AlarmRules.OutOfSpec, $"OOS:{inspectionId}:{g.Key}") with
                { CtqId = g.Key, CavityNo = worst.CavityNo, Observed = worst.Value, Limit = limit, Message = msg }, ct))
                raised.Add(AlarmRules.OutOfSpec);
        }

        // 2) 관리도 판정: 양산만, 승인된 관리한계가 있는 스트림만
        if (h.IsMass)
        {
            var runRules = await IsEnabledAsync(conn, AlarmRules.RunRule, ct);
            var streams = await conn.QueryAsync<(int CtqId, byte? CavityNo)>(new CommandDefinition(
                "SELECT DISTINCT CtqId, CavityNo FROM spc.Measurement WHERE InspectionId = @inspectionId",
                new { inspectionId }, cancellationToken: ct));
            foreach (var (ctqId, cavity) in streams)
            {
                var limit = await SpcData.LoadCurrentLimitAsync(conn, ctqId, h.MachineId, cavity, ct);
                if (limit is null)
                    continue;
                var ctq = await SpcData.LoadCtqAsync(conn, h.PlantCode, ctqId, ct);
                var stream = await SpcData.LoadSubgroupsAsync(conn, ctqId, h.MachineId, cavity, null, at, options.RuleWindow, ct);
                var idx = stream.FindLastIndex(s => s.InspectionId == inspectionId && s.CavityNo == cavity);
                if (idx < 0)
                    continue;
                stream = stream.Take(idx + 1).ToList();
                var engineLimits = limit.ToEngine();
                var (points, violations) = SpcData.Evaluate(ctq.ChartType, stream, engineLimits, runRules);
                var v = violations[idx];
                var p = points[idx];
                var where = $"{h.MachineCode} / {h.PartNo} / {ctq.Ctq.CtqCode}" + (cavity is null ? "" : $" / cav {cavity}");
                var dispName = ctq.ChartType switch { ChartType.XbarS => "S", ChartType.IMR => "MR", _ => "R" };
                var xName = ctq.ChartType == ChartType.IMR ? "I" : "X̄";

                if ((v & RuleViolations.OutOfControl) != 0)
                {
                    var beyondX = v.HasFlag(RuleViolation.BeyondLimits);
                    var observed = beyondX ? p.X : p.Dispersion ?? 0;
                    var bound = beyondX ? (p.X > engineLimits.UclX ? limit.UclX : limit.LclX) : limit.UclDispersion;
                    var msg = beyondX
                        ? $"{where}: {xName} = {Fmt(observed)} is outside control limits [{Fmt(limit.LclX)} – {Fmt(limit.UclX)}]."
                        : $"{where}: {dispName} = {Fmt(observed)} exceeds UCL {Fmt(limit.UclDispersion)}.";
                    if (await RaiseAsync(conn, Draft(AlarmRules.OutOfControl, $"OOC:{inspectionId}:{ctqId}:{cavity}") with
                        { CtqId = ctqId, CavityNo = cavity, ControlLimitId = limit.ControlLimitId, Observed = SpcData.Dec(observed), Limit = bound, Message = msg }, ct))
                        raised.Add(AlarmRules.OutOfControl);
                }

                if (runRules && (v & RuleViolations.RunRules) != 0)
                {
                    var names = string.Join(", ", (v & RuleViolations.RunRules).Split().Select(Describe));
                    if (await RaiseAsync(conn, Draft(AlarmRules.RunRule, $"RUN:{inspectionId}:{ctqId}:{cavity}") with
                        { CtqId = ctqId, CavityNo = cavity, ControlLimitId = limit.ControlLimitId, Observed = SpcData.Dec(p.X), Message = $"{where}: {names}." }, ct))
                        raised.Add(AlarmRules.RunRule);
                }
            }
        }

        // 3) 불량 급증: 같은 설비·유형이 창 안에서 기준 건수 이상
        var defects = await conn.QueryAsync<string>(new CommandDefinition(
            "SELECT DISTINCT DefectCode FROM spc.DefectEntry WHERE InspectionId = @inspectionId AND Qty > 0",
            new { inspectionId }, cancellationToken: ct));
        foreach (var code in defects)
        {
            var count = await SpcData.ThresholdAsync(conn, h.PlantCode, "SURGE_COUNT", h.LineId, h.MachineId, h.PartId, ct);
            var window = await SpcData.ThresholdAsync(conn, h.PlantCode, "SURGE_WINDOW_MIN", h.LineId, h.MachineId, h.PartId, ct);
            if (count is not > 0 || window is not > 0)
                continue;
            var minutes = (int)window.Value;
            var qty = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT ISNULL(SUM(d.Qty), 0)
                FROM spc.DefectEntry AS d JOIN spc.Inspection AS i ON i.InspectionId = d.InspectionId
                WHERE i.MachineId = @machineId AND d.DefectCode = @code AND i.IsVoided = 0
                  AND i.InspectedAt > DATEADD(MINUTE, -@minutes, @at) AND i.InspectedAt <= @at
                """, new { machineId = h.MachineId, code, minutes, at = h.InspectedAt }, cancellationToken: ct));
            if (qty < count.Value)
                continue;
            var bucket = at.ToUnixTimeSeconds() / (minutes * 60L);
            var msg = $"{h.MachineCode} / {h.PartNo}: defect {code} reached {qty} in {minutes} min (threshold {Fmt(count)}).";
            if (await RaiseAsync(conn, Draft(AlarmRules.DefectSurge, $"SURGE:{h.MachineId}:{code}:{bucket}") with
                { DefectCode = code, Observed = qty, Limit = count, Message = msg }, ct))
                raised.Add(AlarmRules.DefectSurge);
        }

        return raised;
    }

    /// <summary>생산일자 단위 평가: Cpk 목표 미달, 불량률 목표 초과. 같은 날·같은 대상은 1건만</summary>
    public async Task<int> EvaluateDailyAsync(string plantCode, DateOnly productionDate, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var date = productionDate.ToDateTime(TimeOnly.MinValue);
        var raised = 0;
        var now = clock.GetUtcNow();

        if (await IsEnabledAsync(conn, AlarmRules.CpkBelow, ct))
        {
            var streams = await conn.QueryAsync<DailyStreamRow>(new CommandDefinition("""
                SELECT m.CtqId, i.MachineId, i.LineId, i.PartId, mc.MachineCode, MIN(i.InspectedAt) AS FirstAt, MAX(i.InspectedAt) AS LastAt
                FROM spc.Inspection AS i
                JOIN spc.ProductionTypeCode AS p ON p.ProductionType = i.ProductionType AND p.IsMass = 1
                JOIN spc.Measurement AS m ON m.InspectionId = i.InspectionId
                JOIN mst.Machine AS mc ON mc.MachineId = i.MachineId
                WHERE i.PlantCode = @plantCode AND i.ProductionDate = @date AND i.IsVoided = 0
                GROUP BY m.CtqId, i.MachineId, i.LineId, i.PartId, mc.MachineCode
                """, new { plantCode, date }, cancellationToken: ct));
            foreach (var s in streams)
            {
                var ctq = await SpcData.LoadCtqAsync(conn, plantCode, s.CtqId, ct);
                var cap = await SpcService.CapabilityAsync(conn, ctq, s.MachineId, Db.FromUtc(s.FirstAt), Db.FromUtc(s.LastAt), ct);
                if (cap.SubgroupCount < options.MinSubgroupsForDailyCpk || cap.Cpk is null || cap.Cpk >= cap.CpkTarget)
                    continue;
                var msg = $"{s.MachineCode} / {ctq.PartNo} / {ctq.Ctq.CtqCode}: Cpk {cap.Cpk:0.00} is below target {cap.CpkTarget:0.00} "
                        + $"on {productionDate:yyyy-MM-dd} ({cap.SubgroupCount} subgroups).";
                if (await RaiseAsync(conn, new AlarmDraft(plantCode, AlarmRules.CpkBelow, $"CPK:{productionDate:yyyyMMdd}:{s.CtqId}:{s.MachineId}", now, s.LineId, s.MachineId, s.PartId)
                    { CtqId = s.CtqId, ProductionDate = productionDate, Observed = cap.Cpk, Limit = cap.CpkTarget, Message = msg }, ct))
                    raised++;
            }
        }

        if (await IsEnabledAsync(conn, AlarmRules.DefectRate, ct))
        {
            var rates = await conn.QueryAsync<RateRow>(new CommandDefinition("""
                SELECT r.LineId, r.MachineId, r.PartId, r.ProducedQty, r.DefectQty, r.DefectRatePct, m.MachineCode, p.PartNo
                FROM spc.vDefectRateDaily AS r
                JOIN mst.Machine AS m ON m.MachineId = r.MachineId
                JOIN mst.Part AS p ON p.PartId = r.PartId
                WHERE r.PlantCode = @plantCode AND r.ProductionDate = @date AND r.ProducedQty > 0
                """, new { plantCode, date }, cancellationToken: ct));
            foreach (var r in rates)
            {
                var target = await SpcData.ThresholdAsync(conn, plantCode, "DEFECT_RATE_TARGET", r.LineId, r.MachineId, r.PartId, ct);
                if (target is null || r.DefectRatePct is null || r.DefectRatePct <= target)
                    continue;
                var msg = $"{r.MachineCode} / {r.PartNo}: defect rate {r.DefectRatePct:0.###}% ({r.DefectQty}/{r.ProducedQty}) exceeds target {target:0.###}% on {productionDate:yyyy-MM-dd}.";
                if (await RaiseAsync(conn, new AlarmDraft(plantCode, AlarmRules.DefectRate, $"RATE:{productionDate:yyyyMMdd}:{r.MachineId}:{r.PartId}", now, r.LineId, r.MachineId, r.PartId)
                    { ProductionDate = productionDate, Observed = r.DefectRatePct, Limit = target, Message = msg }, ct))
                    raised++;
            }
        }
        return raised;
    }

    // ---------------------------------------------------------------- 조회·처리

    public async Task<IReadOnlyList<AlarmSummaryDto>> ListAsync(Actor actor, string? status, int? machineId, int take, CancellationToken ct)
    {
        take = Math.Clamp(take, 1, 500);
        await using var conn = await db.OpenAsync(ct);
        var rows = await conn.QueryAsync<SummaryRow>(new CommandDefinition(SummarySelect + """
             WHERE a.PlantCode = @plant AND (@status IS NULL OR a.Status = @status) AND (@machineId IS NULL OR a.MachineId = @machineId)
             ORDER BY a.OccurredAt DESC, a.AlarmId DESC
             OFFSET 0 ROWS FETCH NEXT @take ROWS ONLY
            """, new { plant = actor.PlantCode, status, machineId, take }, cancellationToken: ct));
        return rows.Select(r => r.ToDto()).ToList();
    }

    public async Task<AlarmDetailDto> GetAsync(Actor actor, long alarmId, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        return await LoadDetailAsync(conn, actor.PlantCode, alarmId, ct);
    }

    /// <summary>확인(ACK): 담당자 지정·메모 (FR-AL-02)</summary>
    public async Task<AlarmDetailDto> AcknowledgeAsync(Actor actor, long alarmId, AlarmAckRequest request, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var now = Db.Utc(clock.GetUtcNow());
        await Db.InTransactionAsync(conn, async tx =>
        {
            var n = await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE alm.Alarm SET Status = 'ACK', AckBy = @userId, AckAt = @now, AssigneeUserId = COALESCE(@assignee, AssigneeUserId), UpdatedBy = @userId
                WHERE AlarmId = @alarmId AND PlantCode = @plant AND Status = 'OPEN'
                """, new { alarmId, plant = actor.PlantCode, userId = actor.UserId, now, assignee = request.AssigneeUserId }, tx, cancellationToken: ct));
            if (n == 0)
                throw await NotOpenAsync(conn, tx, actor.PlantCode, alarmId, "Only open alarms can be acknowledged.", ct);
            if (!string.IsNullOrWhiteSpace(request.Note))
                await InsertNoteAsync(conn, tx, alarmId, request.Note, actor.UserId, ct);
            await WriteEventAsync(conn, tx, alarmId, "alarm.acknowledged", ct);
            return n;
        });
        return await LoadDetailAsync(conn, actor.PlantCode, alarmId, ct);
    }

    /// <summary>종결: 조치 내용 필수. 확인 없이 바로 종결하면 종결자가 확인자로도 기록된다</summary>
    public async Task<AlarmDetailDto> CloseAsync(Actor actor, long alarmId, AlarmCloseRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Note) || request.Note.Trim().Length < 3)
            throw new ApiException(400, ApiErrorCodes.ReasonRequired, "Describe the action taken (at least 3 characters).");
        await using var conn = await db.OpenAsync(ct);
        var now = Db.Utc(clock.GetUtcNow());
        await Db.InTransactionAsync(conn, async tx =>
        {
            var n = await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE alm.Alarm
                SET Status = 'CLOSED', ClosedBy = @userId, ClosedAt = @now,
                    AckBy = COALESCE(AckBy, @userId), AckAt = COALESCE(AckAt, @now), UpdatedBy = @userId
                WHERE AlarmId = @alarmId AND PlantCode = @plant AND Status IN ('OPEN', 'ACK')
                """, new { alarmId, plant = actor.PlantCode, userId = actor.UserId, now }, tx, cancellationToken: ct));
            if (n == 0)
                throw await NotOpenAsync(conn, tx, actor.PlantCode, alarmId, "Alarm is already closed.", ct);
            await InsertNoteAsync(conn, tx, alarmId, request.Note, actor.UserId, ct);
            await WriteEventAsync(conn, tx, alarmId, "alarm.closed", ct);
            return n;
        });
        return await LoadDetailAsync(conn, actor.PlantCode, alarmId, ct);
    }

    public async Task<AlarmNoteDto> AddNoteAsync(Actor actor, long alarmId, AlarmNoteRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Note))
            throw ApiException.Validation(nameof(request.Note), "Note is required.");
        await using var conn = await db.OpenAsync(ct);
        var exists = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM alm.Alarm WHERE AlarmId = @alarmId AND PlantCode = @plant", new { alarmId, plant = actor.PlantCode }, cancellationToken: ct));
        if (exists == 0)
            throw ApiException.NotFound("Alarm");
        var id = await InsertNoteAsync(conn, null, alarmId, request.Note, actor.UserId, ct);
        return (await LoadDetailAsync(conn, actor.PlantCode, alarmId, ct)).Notes.Single(n => n.AlarmNoteId == id);
    }

    internal static async Task<AlarmSummaryDto?> LoadSummaryAsync(SqlConnection conn, long alarmId, CancellationToken ct)
        => (await conn.QuerySingleOrDefaultAsync<SummaryRow>(new CommandDefinition(SummarySelect + " WHERE a.AlarmId = @alarmId",
            new { alarmId }, cancellationToken: ct)))?.ToDto();

    // ---------------------------------------------------------------- 내부

    internal sealed record AlarmDraft(string PlantCode, string RuleCode, string DedupeKey, DateTimeOffset OccurredAt, int? LineId, int? MachineId, int? PartId)
    {
        public int? CtqId { get; init; }
        public int? CavityNo { get; init; }
        public string? DefectCode { get; init; }
        public long? InspectionId { get; init; }
        public int? ControlLimitId { get; init; }
        public DateOnly? ProductionDate { get; init; }
        public decimal? Observed { get; init; }
        public decimal? Limit { get; init; }
        public string Message { get; init; } = "";
    }

    /// <summary>알람 + 발송 대기열 + 외부 이벤트를 한 트랜잭션으로. 룰이 꺼져 있거나 같은 DedupeKey 가 있으면 false</summary>
    private async Task<bool> RaiseAsync(SqlConnection conn, AlarmDraft d, CancellationToken ct)
    {
        var severity = await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT DefaultSeverity FROM alm.AlarmRule WHERE RuleCode = @RuleCode AND IsEnabled = 1", new { d.RuleCode }, cancellationToken: ct));
        if (severity is null)
            return false;

        try
        {
            return await Db.InTransactionAsync(conn, async tx =>
            {
                var alarmId = await conn.ExecuteScalarAsync<long?>(new CommandDefinition("""
                    INSERT alm.Alarm (DedupeKey, PlantCode, RuleCode, Severity, LineId, MachineId, PartId, CtqId, CavityNo, DefectCode,
                                      InspectionId, ControlLimitId, ProductionDate, ObservedValue, LimitValue, Message, OccurredAt)
                    OUTPUT inserted.AlarmId
                    SELECT @DedupeKey, @PlantCode, @RuleCode, @severity, @LineId, @MachineId, @PartId, @CtqId, @CavityNo, @DefectCode,
                           @InspectionId, @ControlLimitId, @productionDate, @Observed, @Limit, LEFT(@Message, 400), @occurredAt
                    WHERE NOT EXISTS (SELECT 1 FROM alm.Alarm WITH (UPDLOCK, HOLDLOCK) WHERE PlantCode = @PlantCode AND DedupeKey = @DedupeKey)
                    """, new
                {
                    d.DedupeKey,
                    d.PlantCode,
                    d.RuleCode,
                    severity,
                    d.LineId,
                    d.MachineId,
                    d.PartId,
                    d.CtqId,
                    d.CavityNo,
                    d.DefectCode,
                    d.InspectionId,
                    d.ControlLimitId,
                    productionDate = d.ProductionDate?.ToDateTime(TimeOnly.MinValue),
                    d.Observed,
                    d.Limit,
                    d.Message,
                    occurredAt = Db.Utc(d.OccurredAt),
                }, tx, cancellationToken: ct));
                if (alarmId is null)
                    return false;

                // 라우팅: 룰 + 최소 심각도 + 라인 → 그룹 × 채널. 메일은 그룹 구성원 주소를 모아 1건, Teams 는 그룹 웹훅 1건
                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT alm.Notification (AlarmId, RoutingId, Channel, Target)
                    SELECT @alarmId, r.RoutingId, r.Channel, t.Target
                    FROM alm.AlarmRouting AS r
                    JOIN alm.RecipientGroup AS g ON g.GroupId = r.GroupId AND g.IsActive = 1
                    CROSS APPLY (SELECT CASE WHEN r.Channel = 'TEAMS' THEN g.TeamsWebhookRef ELSE
                                     (SELECT STRING_AGG(CAST(x.Address AS NVARCHAR(MAX)), ';')
                                      FROM (SELECT DISTINCT COALESCE(u.Email, gm.ExternalEmail) AS Address
                                            FROM alm.RecipientGroupMember AS gm
                                            LEFT JOIN sec.AppUser AS u ON u.UserId = gm.UserId AND u.IsActive = 1
                                            WHERE gm.GroupId = g.GroupId AND COALESCE(u.Email, gm.ExternalEmail) IS NOT NULL) AS x)
                                 END AS Target) AS t
                    WHERE r.PlantCode = @plant AND r.RuleCode = @rule AND r.IsActive = 1
                      AND (r.LineId IS NULL OR r.LineId = @lineId)
                      AND (CASE @severity WHEN 'CRITICAL' THEN 3 WHEN 'WARNING' THEN 2 ELSE 1 END)
                       >= (CASE r.MinSeverity WHEN 'CRITICAL' THEN 3 WHEN 'WARNING' THEN 2 ELSE 1 END)
                      AND t.Target IS NOT NULL
                    """, new { alarmId, plant = d.PlantCode, rule = d.RuleCode, lineId = d.LineId, severity }, tx, cancellationToken: ct));

                await WriteEventAsync(conn, tx, alarmId.Value, "alarm.created", ct);
                return true;
            });
        }
        catch (SqlException ex) when (Db.IsUniqueViolation(ex))
        {
            return false;   // 동시에 같은 알람이 생성된 경우
        }
    }

    private static async Task WriteEventAsync(SqlConnection conn, SqlTransaction tx, long alarmId, string eventType, CancellationToken ct)
    {
        var a = await conn.QuerySingleAsync<SummaryRow>(new CommandDefinition(SummarySelect + " WHERE a.AlarmId = @alarmId", new { alarmId }, tx, cancellationToken: ct));
        var payload = JsonSerializer.Serialize(a.ToDto(), Json);
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT ifc.OutboundEvent (PlantCode, EventType, AggregateId, PayloadJson)
            SELECT PlantCode, @eventType, CONVERT(VARCHAR(50), AlarmGuid), @payload FROM alm.Alarm WHERE AlarmId = @alarmId
            """, new { alarmId, eventType, payload }, tx, cancellationToken: ct));
    }

    private static Task<long> InsertNoteAsync(SqlConnection conn, SqlTransaction? tx, long alarmId, string note, int userId, CancellationToken ct)
        => conn.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT alm.AlarmNote (AlarmId, NoteText, CreatedBy) OUTPUT inserted.AlarmNoteId VALUES (@alarmId, @note, @userId)
            """, new { alarmId, note = note.Trim(), userId }, tx, cancellationToken: ct));

    private static async Task<ApiException> NotOpenAsync(SqlConnection conn, SqlTransaction tx, string plant, long alarmId, string message, CancellationToken ct)
    {
        var exists = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM alm.Alarm WHERE AlarmId = @alarmId AND PlantCode = @plant", new { alarmId, plant }, tx, cancellationToken: ct));
        return exists == 0 ? ApiException.NotFound("Alarm") : ApiException.Conflict(message);
    }

    private static async Task<bool> IsEnabledAsync(SqlConnection conn, string rule, CancellationToken ct)
        => await conn.ExecuteScalarAsync<bool?>(new CommandDefinition(
            "SELECT IsEnabled FROM alm.AlarmRule WHERE RuleCode = @rule", new { rule }, cancellationToken: ct)) ?? false;

    private static async Task<AlarmDetailDto> LoadDetailAsync(SqlConnection conn, string plant, long alarmId, CancellationToken ct)
    {
        var a = await conn.QuerySingleOrDefaultAsync<DetailRow>(new CommandDefinition("""
            SELECT a.PlantCode, a.MachineId, a.PartId, a.CtqId, a.CavityNo, ua.DisplayName AS AckByName, a.AckAt, uc.DisplayName AS ClosedByName, a.ClosedAt
            FROM alm.Alarm AS a
            LEFT JOIN sec.AppUser AS ua ON ua.UserId = a.AckBy
            LEFT JOIN sec.AppUser AS uc ON uc.UserId = a.ClosedBy
            WHERE a.AlarmId = @alarmId
            """, new { alarmId }, cancellationToken: ct));
        if (a is null || a.PlantCode != plant)
            throw ApiException.NotFound("Alarm");
        var summary = (await LoadSummaryAsync(conn, alarmId, ct))!;
        var notes = await conn.QueryAsync<NoteRow>(new CommandDefinition("""
            SELECT n.AlarmNoteId, n.NoteText, u.DisplayName AS CreatedByName, n.CreatedAt
            FROM alm.AlarmNote AS n JOIN sec.AppUser AS u ON u.UserId = n.CreatedBy
            WHERE n.AlarmId = @alarmId ORDER BY n.CreatedAt, n.AlarmNoteId
            """, new { alarmId }, cancellationToken: ct));
        var sends = await conn.QueryAsync<NotificationRow>(new CommandDefinition("""
            SELECT NotificationId, Channel, Target, Status, Attempts, SentAt, LastError
            FROM alm.Notification WHERE AlarmId = @alarmId ORDER BY NotificationId
            """, new { alarmId }, cancellationToken: ct));
        return new AlarmDetailDto(summary, a.MachineId, a.PartId, a.CtqId, a.CavityNo, a.AckByName, Db.FromUtc(a.AckAt), a.ClosedByName, Db.FromUtc(a.ClosedAt),
            notes.Select(n => new AlarmNoteDto(n.AlarmNoteId, n.NoteText, n.CreatedByName, Db.FromUtc(n.CreatedAt))).ToList(),
            sends.Select(s => new NotificationDto(s.NotificationId, s.Channel, s.Channel == "TEAMS" ? s.Target : MaskEmails(s.Target), s.Status, s.Attempts, Db.FromUtc(s.SentAt), s.LastError)).ToList());
    }

    /// <summary>알람 상세 화면에는 수신자 주소를 일부만 보여 준다</summary>
    private static string MaskEmails(string target)
        => string.Join("; ", target.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(e =>
        {
            var at = e.IndexOf('@');
            return at <= 1 ? e : e[0] + new string('*', Math.Min(at - 1, 5)) + e[at..];
        }));

    private static string Describe(RuleViolation v) => v switch
    {
        RuleViolation.RunSameSide => "8 points in a row on one side of the center line",
        RuleViolation.Trend => "6 points in a row steadily increasing or decreasing",
        RuleViolation.TwoOfThreeBeyond2Sigma => "2 of 3 points beyond 2σ on the same side",
        RuleViolation.FourOfFiveBeyond1Sigma => "4 of 5 points beyond 1σ on the same side",
        _ => v.ToString(),
    };

    private static string Fmt(decimal? v) => v is null ? "—" : v.Value.ToString("0.####", CultureInfo.InvariantCulture);

    private static string Fmt(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);

    private const string SummarySelect = """
        SELECT a.AlarmId, a.AlarmGuid, a.RuleCode, r.NameEn AS RuleName, a.Severity, a.Status, a.OccurredAt,
               l.LineCode, m.MachineCode, p.PartNo, c.CtqCode, a.DefectCode, a.InspectionId, a.ObservedValue, a.LimitValue, a.Message,
               u.DisplayName AS AssigneeName
        FROM alm.Alarm AS a
        JOIN alm.AlarmRule AS r ON r.RuleCode = a.RuleCode
        LEFT JOIN mst.Line AS l ON l.LineId = a.LineId
        LEFT JOIN mst.Machine AS m ON m.MachineId = a.MachineId
        LEFT JOIN mst.Part AS p ON p.PartId = a.PartId
        LEFT JOIN mst.Ctq AS c ON c.CtqId = a.CtqId
        LEFT JOIN sec.AppUser AS u ON u.UserId = a.AssigneeUserId
        """;

    private sealed class InspectionRow
    {
        public long InspectionId { get; set; }
        public string PlantCode { get; set; } = "";
        public int LineId { get; set; }
        public int MachineId { get; set; }
        public int PartId { get; set; }
        public DateTime InspectedAt { get; set; }
        public DateTime ProductionDate { get; set; }
        public bool IsVoided { get; set; }
        public bool IsMass { get; set; }
        public string MachineCode { get; set; } = "";
        public string PartNo { get; set; } = "";
    }

    private sealed class OutOfSpecRow
    {
        public int CtqId { get; set; }
        public string CtqCode { get; set; } = "";
        public string Unit { get; set; } = "";
        public byte? CavityNo { get; set; }
        public decimal Value { get; set; }
        public decimal? LslSnapshot { get; set; }
        public decimal? UslSnapshot { get; set; }
    }

    private sealed class DailyStreamRow
    {
        public int CtqId { get; set; }
        public int MachineId { get; set; }
        public int LineId { get; set; }
        public int PartId { get; set; }
        public string MachineCode { get; set; } = "";
        public DateTime FirstAt { get; set; }
        public DateTime LastAt { get; set; }
    }

    private sealed class RateRow
    {
        public int LineId { get; set; }
        public int MachineId { get; set; }
        public int PartId { get; set; }
        public int ProducedQty { get; set; }
        public int DefectQty { get; set; }
        public decimal? DefectRatePct { get; set; }
        public string MachineCode { get; set; } = "";
        public string PartNo { get; set; } = "";
    }

    private sealed class SummaryRow
    {
        public long AlarmId { get; set; }
        public Guid AlarmGuid { get; set; }
        public string RuleCode { get; set; } = "";
        public string RuleName { get; set; } = "";
        public string Severity { get; set; } = "";
        public string Status { get; set; } = "";
        public DateTime OccurredAt { get; set; }
        public string? LineCode { get; set; }
        public string? MachineCode { get; set; }
        public string? PartNo { get; set; }
        public string? CtqCode { get; set; }
        public string? DefectCode { get; set; }
        public long? InspectionId { get; set; }
        public decimal? ObservedValue { get; set; }
        public decimal? LimitValue { get; set; }
        public string Message { get; set; } = "";
        public string? AssigneeName { get; set; }

        public AlarmSummaryDto ToDto() => new(AlarmId, AlarmGuid, RuleCode, RuleName, Severity, Status, Db.FromUtc(OccurredAt), LineCode, MachineCode,
            PartNo, CtqCode, DefectCode, InspectionId, ObservedValue, LimitValue, Message, AssigneeName);
    }

    private sealed class DetailRow
    {
        public string PlantCode { get; set; } = "";
        public int? MachineId { get; set; }
        public int? PartId { get; set; }
        public int? CtqId { get; set; }
        public byte? CavityNo { get; set; }
        public string? AckByName { get; set; }
        public DateTime? AckAt { get; set; }
        public string? ClosedByName { get; set; }
        public DateTime? ClosedAt { get; set; }
    }

    private sealed class NoteRow
    {
        public long AlarmNoteId { get; set; }
        public string NoteText { get; set; } = "";
        public string CreatedByName { get; set; } = "";
        public DateTime CreatedAt { get; set; }
    }

    private sealed class NotificationRow
    {
        public long NotificationId { get; set; }
        public string Channel { get; set; } = "";
        public string Target { get; set; } = "";
        public string Status { get; set; } = "";
        public int Attempts { get; set; }
        public DateTime? SentAt { get; set; }
        public string? LastError { get; set; }
    }
}
