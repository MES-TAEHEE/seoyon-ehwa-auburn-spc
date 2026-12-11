using System.Globalization;
using SEau.Spc.Contracts;
using SEau.Spc.Demo.Data;
using SEau.Spc.Engine;

namespace SEau.Spc.Demo.Services;

/// <summary>알람 평가 설정 (Infrastructure AlarmOptions 중 판정에 쓰는 값만. 메일·Teams 설정은 데모에 없다)</summary>
public sealed class AlarmOptions
{
    /// <summary>일 Cpk 판정에 필요한 최소 부분군 수 (적으면 판정하지 않음)</summary>
    public int MinSubgroupsForDailyCpk { get; set; } = 10;

    /// <summary>런·트렌드 판정에 쓰는 직전 부분군 수</summary>
    public int RuleWindow { get; set; } = 15;
}

/// <summary>
/// 알람 생성·조회·처리 (FR-AL-01~06). Infrastructure/AlarmService.cs 의 메모리판.
/// 생성 경로: 검사 저장 직후(규격 이탈·관리한계 이탈·런 룰·불량 급증) + 주기 평가(Cpk 미달·불량률 초과).
/// 알람 1건 = 발송 대기열(alm.Notification, PENDING)까지 기록. 데모에는 외부 이벤트(ifc.OutboundEvent) 표가 없어 생략.
/// </summary>
public sealed class AlarmService(DemoDb db, DemoClock clock, AlarmOptions options)
{
    // ---------------------------------------------------------------- 평가

    /// <summary>검사 1건 저장 직후 평가. 생성된 알람 룰 코드 목록을 돌려준다</summary>
    public Task<IReadOnlyList<string>> EvaluateInspectionAsync(long inspectionId, CancellationToken ct)
    {
        IReadOnlyList<string> result = EvaluateInspection(inspectionId);
        return Task.FromResult(result);
    }

    private List<string> EvaluateInspection(long inspectionId)
    {
        // 검사 + 설비 + 품번 (SQL 의 내부 조인: 하나라도 없으면 평가하지 않음)
        if (!db.InspectionById.TryGetValue(inspectionId, out var h) || h.IsVoided)
            return [];
        var machine = db.Machine(h.MachineId);
        var part = db.Part(h.PartId);
        if (machine is null || part is null)
            return [];
        var plantCode = db.Plant.PlantCode;
        var isMass = db.IsMass(h.ProductionType);

        var raised = new List<string>();
        var at = h.InspectedAt;
        var prodDate = h.ProductionDate;
        AlarmDraft Draft(string rule, string key) => new(plantCode, rule, key, at, h.LineId, h.MachineId, h.PartId) { InspectionId = h.InspectionId, ProductionDate = prodDate };

        // 1) 규격 이탈: 생산 구분과 관계없이 (초품 규격 이탈도 알린다)
        var oos = h.Measurements
            .Where(m => m.IsOutOfSpec)
            .Select(m => (M: m, C: db.Ctq(m.CtqId)))
            .Where(x => x.C is not null)
            .OrderBy(x => x.M.CtqId).ThenBy(x => x.M.SampleNo)
            .ToList();
        foreach (var g in oos.GroupBy(o => o.M.CtqId))
        {
            var (worst, wc) = g.OrderByDescending(o => Math.Max(o.M.Value - (o.M.UslSnapshot ?? o.M.Value), (o.M.LslSnapshot ?? o.M.Value) - o.M.Value)).First();
            var limit = worst.UslSnapshot is { } u && worst.Value > u ? u : worst.LslSnapshot;
            var msg = $"{machine.MachineCode} / {part.PartNo} / {wc!.CtqCode}: {Fmt(worst.Value)} {wc.Unit} is outside spec "
                    + $"[{Fmt(worst.LslSnapshot)} – {Fmt(worst.UslSnapshot)}] ({g.Count()} value(s)).";
            if (Raise(Draft(AlarmRules.OutOfSpec, $"OOS:{inspectionId}:{g.Key}") with
                { CtqId = g.Key, CavityNo = worst.CavityNo, Observed = worst.Value, Limit = limit, Message = msg }))
                raised.Add(AlarmRules.OutOfSpec);
        }

        // 2) 관리도 판정: 양산만, 승인된 관리한계가 있는 스트림만
        if (isMass)
        {
            var runRules = IsEnabled(AlarmRules.RunRule);
            var streams = h.Measurements.Select(m => (m.CtqId, m.CavityNo)).Distinct()
                .OrderBy(s => s.CtqId).ThenBy(s => s.CavityNo).ToList();
            foreach (var (ctqId, cavity) in streams)
            {
                var limit = SpcData.LoadCurrentLimit(db, ctqId, h.MachineId, cavity);
                if (limit is null)
                    continue;
                var ctq = SpcData.LoadCtq(db, plantCode, ctqId);
                var stream = SpcData.LoadSubgroups(db, ctqId, h.MachineId, cavity, null, at, options.RuleWindow);
                var idx = stream.FindLastIndex(s => s.InspectionId == inspectionId && s.CavityNo == cavity);
                if (idx < 0)
                    continue;
                stream = stream.Take(idx + 1).ToList();
                var engineLimits = limit.ToEngine();
                var (points, violations) = SpcData.Evaluate(ctq.ChartType, stream, engineLimits, runRules);
                var v = violations[idx];
                var p = points[idx];
                var where = $"{machine.MachineCode} / {part.PartNo} / {ctq.Ctq.CtqCode}" + (cavity is null ? "" : $" / cav {cavity}");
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
                    if (Raise(Draft(AlarmRules.OutOfControl, $"OOC:{inspectionId}:{ctqId}:{cavity}") with
                        { CtqId = ctqId, CavityNo = cavity, ControlLimitId = limit.ControlLimitId, Observed = SpcData.Dec(observed), Limit = bound, Message = msg }))
                        raised.Add(AlarmRules.OutOfControl);
                }

                if (runRules && (v & RuleViolations.RunRules) != 0)
                {
                    var names = string.Join(", ", (v & RuleViolations.RunRules).Split().Select(Describe));
                    if (Raise(Draft(AlarmRules.RunRule, $"RUN:{inspectionId}:{ctqId}:{cavity}") with
                        { CtqId = ctqId, CavityNo = cavity, ControlLimitId = limit.ControlLimitId, Observed = SpcData.Dec(p.X), Message = $"{where}: {names}." }))
                        raised.Add(AlarmRules.RunRule);
                }
            }
        }

        // 3) 불량 급증: 같은 설비·유형이 창 안에서 기준 건수 이상
        var defects = h.Defects.Where(d => d.Qty > 0).Select(d => d.DefectCode)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var code in defects)
        {
            var count = SpcData.Threshold(db, "SURGE_COUNT", h.LineId, h.MachineId, h.PartId);
            var window = SpcData.Threshold(db, "SURGE_WINDOW_MIN", h.LineId, h.MachineId, h.PartId);
            if (count is not > 0 || window is not > 0)
                continue;
            var minutes = (int)window.Value;
            var qty = SurgeQty(h.MachineId, code, minutes, h.InspectedAt);
            if (qty < count.Value)
                continue;
            var bucket = at.ToUnixTimeSeconds() / (minutes * 60L);
            var msg = $"{machine.MachineCode} / {part.PartNo}: defect {code} reached {qty} in {minutes} min (threshold {Fmt(count)}).";
            if (Raise(Draft(AlarmRules.DefectSurge, $"SURGE:{h.MachineId}:{code}:{bucket}") with
                { DefectCode = code, Observed = qty, Limit = count, Message = msg }))
                raised.Add(AlarmRules.DefectSurge);
        }

        return raised;
    }

    /// <summary>(at - minutes, at] 구간의 같은 설비·유형 불량 수량 합 (무효 검사 제외). at 위치를 이분 탐색 후 과거로 훑는다</summary>
    private int SurgeQty(int machineId, string code, int minutes, DateTimeOffset at)
    {
        var since = at.AddMinutes(-minutes);
        var qty = 0;
        for (var k = SpcServiceQueries.UpperBound(db.Inspections, at) - 1; k >= 0; k--)
        {
            var i = db.Inspections[k];
            if (i.InspectedAt <= since)
                break;
            if (i.MachineId != machineId || i.IsVoided)
                continue;
            foreach (var d in i.Defects)
                if (SpcServiceQueries.Eq(d.DefectCode, code))
                    qty += d.Qty;
        }
        return qty;
    }

    /// <summary>생산일자 단위 평가: Cpk 목표 미달, 불량률 목표 초과. 같은 날·같은 대상은 1건만</summary>
    public Task<int> EvaluateDailyAsync(string plantCode, DateOnly productionDate, CancellationToken ct)
        => Task.FromResult(EvaluateDaily(plantCode, productionDate));

    private int EvaluateDaily(string plantCode, DateOnly productionDate)
    {
        var raised = 0;
        var now = clock.UtcNow;
        var ownPlant = SpcServiceQueries.IsOwnPlant(db, plantCode);

        if (IsEnabled(AlarmRules.CpkBelow) && ownPlant)
        {
            // CTQ × 설비 × 라인 × 품번 스트림 (양산·유효 검사), 첫·마지막 검사 시각
            var streams = new Dictionary<(int CtqId, int MachineId, int LineId, int PartId), (DateTimeOffset FirstAt, DateTimeOffset LastAt)>();
            foreach (var i in db.Inspections)
            {
                if (i.ProductionDate != productionDate || i.IsVoided || !db.IsMass(i.ProductionType))
                    continue;
                foreach (var ctqId in i.Measurements.Select(m => m.CtqId).Distinct())
                {
                    var key = (ctqId, i.MachineId, i.LineId, i.PartId);
                    streams[key] = streams.TryGetValue(key, out var r)
                        ? (i.InspectedAt < r.FirstAt ? i.InspectedAt : r.FirstAt, i.InspectedAt > r.LastAt ? i.InspectedAt : r.LastAt)
                        : (i.InspectedAt, i.InspectedAt);
                }
            }
            foreach (var (s, span) in streams.OrderBy(x => x.Key.MachineId).ThenBy(x => x.Key.CtqId).ThenBy(x => x.Key.LineId).ThenBy(x => x.Key.PartId))
            {
                var machine = db.Machine(s.MachineId);
                if (machine is null)
                    continue;
                var ctq = SpcData.LoadCtq(db, plantCode, s.CtqId);
                var cap = SpcService.Capability(db, ctq, s.MachineId, span.FirstAt, span.LastAt);
                if (cap.SubgroupCount < options.MinSubgroupsForDailyCpk || cap.Cpk is null || cap.Cpk >= cap.CpkTarget)
                    continue;
                var msg = $"{machine.MachineCode} / {ctq.PartNo} / {ctq.Ctq.CtqCode}: Cpk {cap.Cpk:0.00} is below target {cap.CpkTarget:0.00} "
                        + $"on {productionDate:yyyy-MM-dd} ({cap.SubgroupCount} subgroups).";
                if (Raise(new AlarmDraft(plantCode, AlarmRules.CpkBelow, $"CPK:{productionDate:yyyyMMdd}:{s.CtqId}:{s.MachineId}", now, s.LineId, s.MachineId, s.PartId)
                    { CtqId = s.CtqId, ProductionDate = productionDate, Observed = cap.Cpk, Limit = cap.CpkTarget, Message = msg }))
                    raised++;
            }
        }

        if (IsEnabled(AlarmRules.DefectRate) && ownPlant)
        {
            foreach (var r in DefectRates(productionDate))
            {
                var target = SpcData.Threshold(db, "DEFECT_RATE_TARGET", r.LineId, r.MachineId, r.PartId);
                if (target is null || r.DefectRatePct is null || r.DefectRatePct <= target)
                    continue;
                var msg = $"{r.MachineCode} / {r.PartNo}: defect rate {r.DefectRatePct:0.###}% ({r.DefectQty}/{r.ProducedQty}) exceeds target {target:0.###}% on {productionDate:yyyy-MM-dd}.";
                if (Raise(new AlarmDraft(plantCode, AlarmRules.DefectRate, $"RATE:{productionDate:yyyyMMdd}:{r.MachineId}:{r.PartId}", now, r.LineId, r.MachineId, r.PartId)
                    { ProductionDate = productionDate, Observed = r.DefectRatePct, Limit = target, Message = msg }))
                    raised++;
            }
        }
        return raised;
    }

    private sealed record RateRow(int LineId, int MachineId, int PartId, int ProducedQty, int DefectQty, decimal? DefectRatePct, string MachineCode, string PartNo);

    /// <summary>
    /// spc.vDefectRateDaily 중 실적 있는 행 (ProducedQty &gt; 0) + 설비·품번 조인.
    /// 불량 집계(def)는 라인까지 묶고 실적과는 라인 없이 조인한다 (뷰와 같다)
    /// </summary>
    private List<RateRow> DefectRates(DateOnly date)
    {
        // def: 생산일자·교대·라인·설비·품번별 불량 수량 (유효 검사, Qty > 0)
        var def = new Dictionary<(string Shift, int LineId, int MachineId, int PartId), int>();
        foreach (var i in db.Inspections)
        {
            if (i.ProductionDate != date || i.IsVoided)
                continue;
            foreach (var d in i.Defects)
            {
                if (d.Qty <= 0)
                    continue;
                var key = (i.ShiftCode.ToUpperInvariant(), i.LineId, i.MachineId, i.PartId);
                def[key] = def.GetValueOrDefault(key) + d.Qty;
            }
        }

        var rows = new List<RateRow>();
        foreach (var o in db.Outputs.Where(o => o.ProductionDate == date && o.ProducedQty > 0).OrderBy(o => o.OutputId))
        {
            var machine = db.Machine(o.MachineId);
            var part = db.Part(o.PartId);
            if (machine is null || part is null)
                continue;
            var matches = def.Where(d => d.Key.Shift == o.ShiftCode.ToUpperInvariant() && d.Key.MachineId == o.MachineId && d.Key.PartId == o.PartId)
                .Select(d => d.Value).ToList();
            if (matches.Count == 0)
                matches.Add(0);
            foreach (var defectQty in matches)
            {
                var pct = Math.Round(100.0m * defectQty / o.ProducedQty, 4, MidpointRounding.AwayFromZero);
                rows.Add(new RateRow(o.LineId, o.MachineId, o.PartId, o.ProducedQty, defectQty, pct, machine.MachineCode, part.PartNo));
            }
        }
        return rows;
    }

    // ---------------------------------------------------------------- 조회·처리

    public Task<IReadOnlyList<AlarmSummaryDto>> ListAsync(Actor actor, string? status, int? machineId, int take, CancellationToken ct)
    {
        take = Math.Clamp(take, 1, 500);
        IReadOnlyList<AlarmSummaryDto> rows = !SpcServiceQueries.IsOwnPlant(db, actor.PlantCode)
            ? []
            : db.Alarms
                .Where(a => (status is null || SpcServiceQueries.Eq(a.Status, status)) && (machineId is null || a.MachineId == machineId))
                .Select(a => (A: a, R: Rule(a.RuleCode)))
                .Where(x => x.R is not null)
                .OrderByDescending(x => x.A.OccurredAt).ThenByDescending(x => x.A.AlarmId)
                .Take(take)
                .Select(x => ToSummary(x.A, x.R!))
                .ToList();
        return Task.FromResult(rows);
    }

    public Task<AlarmDetailDto> GetAsync(Actor actor, long alarmId, CancellationToken ct)
        => Task.FromResult(LoadDetail(actor.PlantCode, alarmId));

    /// <summary>확인(ACK): 담당자 지정·메모 (FR-AL-02)</summary>
    public Task<AlarmDetailDto> AcknowledgeAsync(Actor actor, long alarmId, AlarmAckRequest request, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var a = Find(actor.PlantCode, alarmId);
        if (a is null || a.Status != AlarmStatuses.Open)
            throw NotOpen(a, "Only open alarms can be acknowledged.");
        a.Status = AlarmStatuses.Ack;
        a.AckBy = actor.UserId;
        a.AckAt = now;
        a.AssigneeUserId = request.AssigneeUserId ?? a.AssigneeUserId;
        a.UpdatedBy = actor.UserId;
        if (!string.IsNullOrWhiteSpace(request.Note))
            InsertNote(alarmId, request.Note, actor.UserId, now);
        return Task.FromResult(LoadDetail(actor.PlantCode, alarmId));
    }

    /// <summary>종결: 조치 내용 필수. 확인 없이 바로 종결하면 종결자가 확인자로도 기록된다</summary>
    public Task<AlarmDetailDto> CloseAsync(Actor actor, long alarmId, AlarmCloseRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Note) || request.Note.Trim().Length < 3)
            throw new ApiException(400, ApiErrorCodes.ReasonRequired, "Describe the action taken (at least 3 characters).");
        var now = clock.UtcNow;
        var a = Find(actor.PlantCode, alarmId);
        if (a is null || (a.Status != AlarmStatuses.Open && a.Status != AlarmStatuses.Ack))
            throw NotOpen(a, "Alarm is already closed.");
        a.Status = AlarmStatuses.Closed;
        a.ClosedBy = actor.UserId;
        a.ClosedAt = now;
        a.AckBy ??= actor.UserId;
        a.AckAt ??= now;
        a.UpdatedBy = actor.UserId;
        InsertNote(alarmId, request.Note, actor.UserId, now);
        return Task.FromResult(LoadDetail(actor.PlantCode, alarmId));
    }

    public Task<AlarmNoteDto> AddNoteAsync(Actor actor, long alarmId, AlarmNoteRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Note))
            throw ApiException.Validation(nameof(request.Note), "Note is required.");
        if (Find(actor.PlantCode, alarmId) is null)
            throw ApiException.NotFound("Alarm");
        var id = InsertNote(alarmId, request.Note, actor.UserId, clock.UtcNow);
        return Task.FromResult(LoadDetail(actor.PlantCode, alarmId).Notes.Single(n => n.AlarmNoteId == id));
    }

    // ---------------------------------------------------------------- 내부

    private sealed record AlarmDraft(string PlantCode, string RuleCode, string DedupeKey, DateTimeOffset OccurredAt, int? LineId, int? MachineId, int? PartId)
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

    /// <summary>알람 + 발송 대기열. 룰이 꺼져 있거나 같은 DedupeKey 가 있으면 false (UQ_Alarm_Dedupe)</summary>
    private bool Raise(AlarmDraft d)
    {
        var severity = db.AlarmRules.FirstOrDefault(r => SpcServiceQueries.Eq(r.RuleCode, d.RuleCode) && r.IsEnabled)?.DefaultSeverity;
        if (severity is null)
            return false;
        if (!SpcServiceQueries.IsOwnPlant(db, d.PlantCode))
            return false;
        // UQ_Alarm_Dedupe (PlantCode, DedupeKey): 데모는 공장 1개라 키만 본다
        for (var k = db.Alarms.Count - 1; k >= 0; k--)
            if (SpcServiceQueries.Eq(db.Alarms[k].DedupeKey, d.DedupeKey))
                return false;

        var now = clock.UtcNow;
        var alarm = new AlarmRow
        {
            AlarmId = db.NextAlarmId(),
            AlarmGuid = Guid.NewGuid(),
            DedupeKey = d.DedupeKey,
            RuleCode = d.RuleCode,
            Severity = severity,
            LineId = d.LineId,
            MachineId = d.MachineId,
            PartId = d.PartId,
            CtqId = d.CtqId,
            CavityNo = (byte?)d.CavityNo,
            DefectCode = d.DefectCode,
            InspectionId = d.InspectionId,
            ControlLimitId = d.ControlLimitId,
            ProductionDate = d.ProductionDate,
            ObservedValue = d.Observed,
            LimitValue = d.Limit,
            Message = d.Message.Length > 400 ? d.Message[..400] : d.Message,
            OccurredAt = d.OccurredAt,
            Status = AlarmStatuses.Open,
        };
        db.AddAlarm(alarm);

        // 라우팅: 룰 + 최소 심각도 + 라인 → 그룹 × 채널. 메일은 그룹 구성원 주소를 모아 1건, Teams 는 그룹 웹훅 1건
        var rank = SeverityRank(severity);
        foreach (var r in db.AlarmRoutings
                     .Where(r => r.IsActive && SpcServiceQueries.Eq(r.RuleCode, d.RuleCode)
                                 && (r.LineId is null || r.LineId == d.LineId)
                                 && rank >= SeverityRank(r.MinSeverity))
                     .OrderBy(r => r.RoutingId))
        {
            var g = db.RecipientGroups.FirstOrDefault(x => x.GroupId == r.GroupId && x.IsActive);
            if (g is null)
                continue;
            var target = SpcServiceQueries.Eq(r.Channel, "TEAMS") ? g.TeamsWebhookRef : EmailTarget(g.GroupId);
            if (target is null)
                continue;
            db.Notifications.Add(new NotificationRow
            {
                NotificationId = db.NextNotificationId(),
                AlarmId = alarm.AlarmId,
                RoutingId = r.RoutingId,
                Channel = r.Channel,
                Target = target,
                Status = "PENDING",
                Attempts = 0,
                NextAttemptAt = now,
                CreatedAt = now,
            });
        }
        return true;
    }

    /// <summary>그룹 구성원 메일 주소 (활성 사용자 메일 또는 외부 주소, 중복 제거) ';' 연결. 없으면 null</summary>
    private string? EmailTarget(int groupId)
    {
        var addresses = db.RecipientGroupMembers
            .Where(gm => gm.GroupId == groupId)
            .Select(gm => (gm.UserId is null ? null : db.Users.FirstOrDefault(u => u.UserId == gm.UserId && u.IsActive)?.Email) ?? gm.ExternalEmail)
            .Where(x => x is not null)
            .Select(x => x!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return addresses.Count == 0 ? null : string.Join(';', addresses);
    }

    private static int SeverityRank(string severity) => severity.TrimEnd().ToUpperInvariant() switch
    {
        "CRITICAL" => 3,
        "WARNING" => 2,
        _ => 1,
    };

    private long InsertNote(long alarmId, string note, int userId, DateTimeOffset now)
    {
        var row = new AlarmNoteRow { AlarmNoteId = db.NextAlarmNoteId(), AlarmId = alarmId, NoteText = note.Trim(), CreatedBy = userId, CreatedAt = now };
        db.AlarmNotes.Add(row);
        return row.AlarmNoteId;
    }

    private AlarmRow? Find(string plant, long alarmId)
        => SpcServiceQueries.IsOwnPlant(db, plant) && db.AlarmById.TryGetValue(alarmId, out var a) ? a : null;

    private static ApiException NotOpen(AlarmRow? a, string message)
        => a is null ? ApiException.NotFound("Alarm") : ApiException.Conflict(message);

    private bool IsEnabled(string rule) => Rule(rule)?.IsEnabled ?? false;

    private AlarmRuleRow? Rule(string ruleCode) => db.AlarmRules.FirstOrDefault(r => SpcServiceQueries.Eq(r.RuleCode, ruleCode));

    private AlarmSummaryDto ToSummary(AlarmRow a, AlarmRuleRow? rule) => new(a.AlarmId, a.AlarmGuid, a.RuleCode, rule?.NameEn ?? "", a.Severity, a.Status, a.OccurredAt,
        db.Line(a.LineId)?.LineCode, db.Machine(a.MachineId)?.MachineCode, db.Part(a.PartId)?.PartNo, db.Ctq(a.CtqId)?.CtqCode, a.DefectCode, a.InspectionId,
        a.ObservedValue, a.LimitValue, a.Message, db.UserName(a.AssigneeUserId));

    private AlarmDetailDto LoadDetail(string plant, long alarmId)
    {
        var a = Find(plant, alarmId) ?? throw ApiException.NotFound("Alarm");
        var summary = ToSummary(a, Rule(a.RuleCode));
        var notes = db.AlarmNotes
            .Where(n => n.AlarmId == alarmId)
            .Select(n => (N: n, U: db.User(n.CreatedBy)))
            .Where(x => x.U is not null)
            .OrderBy(x => x.N.CreatedAt).ThenBy(x => x.N.AlarmNoteId)
            .Select(x => new AlarmNoteDto(x.N.AlarmNoteId, x.N.NoteText, x.U!.DisplayName, x.N.CreatedAt))
            .ToList();
        var sends = db.Notifications
            .Where(s => s.AlarmId == alarmId)
            .OrderBy(s => s.NotificationId)
            .Select(s => new NotificationDto(s.NotificationId, s.Channel, s.Channel == "TEAMS" ? s.Target : MaskEmails(s.Target), s.Status, s.Attempts, s.SentAt, s.LastError))
            .ToList();
        return new AlarmDetailDto(summary, a.MachineId, a.PartId, a.CtqId, a.CavityNo, db.UserName(a.AckBy), a.AckAt, db.UserName(a.ClosedBy), a.ClosedAt, notes, sends);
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
}
