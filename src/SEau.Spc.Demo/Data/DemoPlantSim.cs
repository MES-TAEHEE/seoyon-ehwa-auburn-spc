using SEau.Spc.Contracts;
using SEau.Spc.Demo.Services;
using static SEau.Spc.Infrastructure.Demo.DemoPlantModel;

namespace SEau.Spc.Demo.Data;

/// <summary>
/// 브라우저 안의 데모 공장. 서버의 Infrastructure/Demo/DemoPlant.cs 와 같은 일을 메모리 DB 에 한다.
/// 1) 이어 채우기: 스냅샷 끝(7일 이내)부터 지금까지 검사·불량·생산실적·4M 를 만들고, 관리한계 기준으로 의심되는 검사만 실제 알람 평가
/// 2) 실시간: 15초마다 도래한 검사를 넣고 실제 알람 평가 (MES 중량 15분, 태블릿 치수·불량 2시간 주기)
/// 3) 알람 처리: 발생 후 10~50분에 담당 엔지니어가 확인, 1~6시간 뒤 조치 내용과 함께 종결 (Cpk·불량률은 1~2일)
/// 공정 모델(DemoPlantModel)은 서버와 같은 파일이라 같은 시각이면 같은 값이 나온다.
/// </summary>
public sealed class DemoPlantSim(DemoDb db, PlantCalendar calendar, AlarmService alarms, DemoClock clock)
{
    private static readonly TimeSpan WeightEvery = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan TabletEvery = TimeSpan.FromHours(2);

    /// <summary>항상 켜져 있거나 교대 검사원이 쓰는 기기 (heartbeat 갱신 대상)</summary>
    private static readonly string[] LiveDevices = ["S1-TAB-01", "S1-TAB-02", "S2-TAB-01", "QA-PDA-01", "QA-TV-01", "S2-TV-01"];

    private readonly Dictionary<(int CtqId, int MachineId), double> _lastIndividual = new();
    private DateTimeOffset _until;
    private Context? _ctx;

    public sealed record TickResult(int Inspections, int Alarms, int AlarmUpdates);

    // ================================================================ 이어 채우기

    public async Task<int> CatchUpAsync(DateTimeOffset dataUntil, Func<string, Task>? progress = null)
    {
        var now = clock.UtcNow;
        var ctx = Ctx();
        var created = 0;
        var limits = LoadLimits();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan gen = default, eval = default;
        var suspects = 0;
        // 6시간씩 끊어 만들고 사이사이 화면에 양보한다 (백그라운드로 도는 동안 로그인·화면 조작 가능)
        for (var from = dataUntil; from < now; from = from.AddHours(6))
        {
            var to = from.AddHours(6) < now ? from.AddHours(6) : now;
            if (progress is not null)
                await progress($"Catching up the plant to now: {calendar.ToLocal(to):MMM d, h tt}");
            var t0 = sw.Elapsed;
            var ids = Generate(ctx, from, to, limits);
            gen += sw.Elapsed - t0;
            created += ids.Count;
            t0 = sw.Elapsed;
            foreach (var id in ids.Where(x => x.Suspect))
            {
                suspects++;
                await alarms.EvaluateInspectionAsync(id.InspectionId, CancellationToken.None);
            }
            eval += sw.Elapsed - t0;
        }
        _until = now;
        var t1 = sw.Elapsed;
        await DailyAlarmsAsync(dataUntil, now);
        var daily = sw.Elapsed - t1;
        t1 = sw.Elapsed;
        Settle(now);
        FleetTick(now, 8);
        Console.WriteLine($"  catch-up generate {gen.TotalSeconds:0.00}s, evaluate {eval.TotalSeconds:0.00}s ({suspects} suspect), daily {daily.TotalSeconds:0.00}s, settle {(sw.Elapsed - t1).TotalSeconds:0.00}s");
        return created;
    }

    /// <summary>실시간 1회: 직전 생성 이후 도래한 검사를 넣고, 실제 알람 평가, 알람 처리 진행</summary>
    public async Task<TickResult> TickAsync()
    {
        var now = clock.UtcNow;
        var ctx = Ctx();
        var ids = _until < now ? Generate(ctx, _until, now, null) : [];
        var from = _until;
        _until = now;
        var raised = 0;
        foreach (var id in ids)
            raised += (await alarms.EvaluateInspectionAsync(id.InspectionId, CancellationToken.None)).Count;
        // 자정을 넘기면 전날 일 평가
        if (calendar.Resolve(from).ProductionDate != calendar.Resolve(now).ProductionDate)
            await DailyAlarmsAsync(from, now);
        var updates = Settle(now);
        FleetTick(now, 1);
        return new TickResult(ids.Count, raised, updates);
    }

    /// <summary>전날 Cpk·불량률 일 평가 (서버 야간 작업과 같은 서비스). 발생 시각은 다음날 06:10 으로 맞춘다</summary>
    private async Task DailyAlarmsAsync(DateTimeOffset from, DateTimeOffset to)
    {
        var today = calendar.Resolve(to).ProductionDate;
        for (var d = DateOnly.FromDateTime(ToLocal(from)); d < today; d = d.AddDays(1))
        {
            var key = d.ToString("yyyyMMdd");
            bool Daily(AlarmRow a) => a.DedupeKey.StartsWith("CPK:" + key, StringComparison.Ordinal) || a.DedupeKey.StartsWith("RATE:" + key, StringComparison.Ordinal);
            if (db.Alarms.Any(Daily))
                continue;
            await alarms.EvaluateDailyAsync(db.Plant.PlantCode, d, CancellationToken.None);
            var at = Local(d.AddDays(1), 6 + 10 / 60.0);
            if (at > to) at = to;
            foreach (var a in db.Alarms.Where(Daily))
            {
                a.OccurredAt = at;
                foreach (var n in db.Notifications.Where(n => n.AlarmId == a.AlarmId))
                {
                    n.CreatedAt = at;
                    n.NextAttemptAt = at;
                }
            }
        }
    }

    // ================================================================ 생성

    private sealed record Created(long InspectionId, bool Suspect);

    private sealed record Ev(DateTimeOffset At, MachineDef M, bool Mes, List<(CtqDef Ctq, double[] Values)> Values, List<(string Code, int Qty, string? Reason)> Defects);

    private List<Created> Generate(Context ctx, DateTimeOffset from, DateTimeOffset to, Dictionary<(int, int), ControlLimitDto>? limits)
    {
        var events = new List<Ev>();
        foreach (var m in Machines.Where(m => m.PartNo is not null && ctx.Machines.ContainsKey(m.Code)))
        {
            var part = PartOf(m);
            var weight = part.Ctqs.First(c => c.Type == "WEIGHT");
            var dims = part.Ctqs.Where(c => c.Type != "WEIGHT").ToArray();

            // MES 중량: 15분 슬롯 + 설비별 오프셋
            for (var slot = Floor(from, WeightEvery); slot <= to; slot += WeightEvery)
            {
                var at = slot.AddSeconds((m.Order * 61 + (m.Line == "S2" ? 420 : 0)) % 840 + Stable($"wj|{m.Code}|{slot.UtcTicks}") % 40);
                if (at <= from || at > to || At(m, at).Down is not null)
                    continue;
                var shift = calendar.Resolve(at).ShiftCode;
                events.Add(new Ev(at, m, true, [(weight, Sample(m, weight, at, shift))], []));
            }

            // 태블릿: 2시간 슬롯, 치수 n개 + 직전 2시간 생산분의 불량
            for (var slot = Floor(from, TabletEvery); slot <= to; slot += TabletEvery)
            {
                var at = slot.AddMinutes(m.Order * 4 + (m.Line == "S2" ? 2 : 0)).AddSeconds(Stable($"tj|{m.Code}|{slot.UtcTicks}") % 360);
                if (at <= from || at > to || At(m, at).Down is not null)
                    continue;
                var shift = calendar.Resolve(at).ShiftCode;
                events.Add(new Ev(at, m, false, dims.Select(c => (c, Sample(m, c, at, shift))).ToList(), Defects(m, at, Produced(m, at - TabletEvery, at))));
            }
        }
        events.Sort((a, b) => a.At.CompareTo(b.At));

        var result = new List<Created>(events.Count);
        foreach (var e in events)
            result.Add(Insert(ctx, e, limits));
        FourM(ctx, from, to);
        Output(ctx, from, to);
        return result;
    }

    private Created Insert(Context ctx, Ev e, Dictionary<(int, int), ControlLimitDto>? limits)
    {
        var mc = ctx.Machines[e.M.Code];
        var shift = calendar.Resolve(e.At);
        var row = new InspectionRow
        {
            InspectionId = db.NextInspectionId(), ClientGuid = Guid.NewGuid(), LineId = mc.LineId, MachineId = mc.MachineId, PartId = mc.PartId,
            RunId = mc.RunId, MoldCode = mc.MoldCode, ShiftCode = shift.ShiftCode, ProductionDate = shift.ProductionDate, InspectedAt = e.At,
            ReceivedAt = e.At.AddSeconds(e.Mes ? 40 : 3), Source = e.Mes ? "MES" : "TABLET",
            SourceKey = e.Mes ? $"MES-{e.M.Code}-{e.At.UtcDateTime:yyyyMMddHHmmss}" : null, ProductionType = ProductionTypes.Mass,
            InspectorUserId = e.Mes ? null : ctx.Users.GetValueOrDefault(InspectorFor(shift.ShiftCode, e.M.Line)),
        };
        var suspect = false;
        foreach (var (c, values) in e.Values)
        {
            if (!ctx.Ctqs.TryGetValue((mc.PartId, c.Code), out var ctq))
                continue;
            for (var s = 0; s < values.Length; s++)
            {
                var value = (decimal)values[s];
                var outOfSpec = value < ctq.Lsl || value > ctq.Usl;
                suspect |= outOfSpec;
                row.Measurements.Add(new MeasurementRow
                {
                    MeasurementId = db.NextMeasurementId(), InspectionId = row.InspectionId, CtqId = ctq.CtqId, SampleNo = (byte)(s + 1),
                    Value = value, LslSnapshot = ctq.Lsl, UslSnapshot = ctq.Usl, OutOfSpecConfirmed = outOfSpec,
                });
            }
            suspect |= IsSuspect(limits, ctq.CtqId, mc.MachineId, c, values);
        }
        foreach (var (code, qty, reason) in e.Defects)
        {
            row.Defects.Add(new DefectEntryRow { DefectEntryId = db.NextDefectEntryId(), InspectionId = row.InspectionId, DefectCode = code, Qty = qty, Reason = reason });
            suspect |= qty >= 3;
        }
        db.AddInspection(row);
        return new Created(row.InspectionId, suspect);
    }

    /// <summary>관리한계 밖(또는 MR 초과)이면 실제 알람 평가 대상. 관리한계 목록이 없으면(실시간) 전부 평가</summary>
    private bool IsSuspect(Dictionary<(int, int), ControlLimitDto>? limits, int ctqId, int machineId, CtqDef c, double[] values)
    {
        var mean = values.Average();
        var key = (ctqId, machineId);
        var prev = _lastIndividual.TryGetValue(key, out var p) ? p : (double?)null;
        if (c.N == 1)
            _lastIndividual[key] = values[0];
        if (limits is null || !limits.TryGetValue(key, out var l))
            return limits is null;
        if (mean > (double)l.UclX || mean < (double)l.LclX)
            return true;
        var dispersion = c.N == 1 ? (prev is null ? 0 : Math.Abs(values[0] - prev.Value)) : values.Max() - values.Min();
        return dispersion > (double)l.UclDispersion;
    }

    /// <summary>4M 변경: 수지 로트 교체, 이상 원인 조치, 비가동(금형 청소·PM)</summary>
    private void FourM(Context ctx, DateTimeOffset from, DateTimeOffset to)
    {
        foreach (var m in Machines.Where(m => m.PartNo is not null && ctx.Machines.ContainsKey(m.Code)))
        {
            var mc = ctx.Machines[m.Code];
            for (var d = DateOnly.FromDateTime(ToLocal(from)).AddDays(-1); d <= DateOnly.FromDateTime(ToLocal(to)); d = d.AddDays(1))
            {
                var p = Plan(m, d);
                void Add(DateTimeOffset at, string category, string type, string text, string user)
                {
                    if (at <= from || at > to || db.Events4M.Any(x => x.MachineId == mc.MachineId && x.EventType == type && x.OccurredAt == at))
                        return;
                    db.Events4M.Add(new Event4MRow
                    {
                        EventId = db.NextEventId(), ClientGuid = Guid.NewGuid(), MachineId = mc.MachineId, PartId = mc.PartId, Category = category, EventType = type,
                        OccurredAt = at, Description = text, Source = "TABLET", CreatedBy = ctx.Users.GetValueOrDefault(user), CreatedAt = at,
                    });
                }
                if (p.LotChangeAt is { } lot)
                    Add(lot, "MATERIAL", "MATERIAL_LOT", $"Resin lot changed: LOT {p.LotNo} (PP-TD20, dried 3 h)", InspectorFor("DAY", m.Line));
                if (p.Episode is { } e)
                {
                    var (type, cat, text) = e.Kind switch
                    {
                        EpisodeKind.CoolingWater => ("REPAIR", "MACHINE", "Chiller return valve cleaned (mold temp B-side high)"),
                        EpisodeKind.HeaterBand => ("REPAIR", "MACHINE", "Barrel heater band zone 3 replaced"),
                        EpisodeKind.WetResin => ("MATERIAL_LOT", "MATERIAL", "Resin re-dried (dryer dew point out of range)"),
                        _ => ("CONDITION", "METHOD", "Mold vents cleaned, clamp force 1,150 → 1,180 t"),
                    };
                    Add(e.End.AddMinutes(-10), cat, type, text, EngineerFor(m.Line));
                }
                if (p.Down is { } down && down.Reason is "Mold cleaning" or "Planned PM")
                    Add(down.Start.AddMinutes(5), "MACHINE", down.Reason == "Planned PM" ? "REPAIR" : "MOLD_CHANGE", $"{down.Reason} ({(int)(down.End - down.Start).TotalMinutes} min)", EngineerFor(m.Line));
            }
        }
    }

    /// <summary>생산실적 (SIS 적재 흉내): [from, to] 에 걸친 교대의 누적 생산 수량</summary>
    private void Output(Context ctx, DateTimeOffset from, DateTimeOffset to)
    {
        for (var d = DateOnly.FromDateTime(ToLocal(from)).AddDays(-1); d <= DateOnly.FromDateTime(ToLocal(to)); d = d.AddDays(1))
        {
            foreach (var (shift, start, end) in new[] { ("DAY", Local(d, 7), Local(d, 19)), ("NIGHT", Local(d, 19), Local(d.AddDays(1), 7)) })
            {
                if (end <= from || start > to)
                    continue;
                foreach (var m in Machines.Where(m => m.PartNo is not null && ctx.Machines.ContainsKey(m.Code)))
                {
                    var mc = ctx.Machines[m.Code];
                    var qty = Produced(m, start, end < to ? end : to);
                    var row = db.Outputs.FirstOrDefault(o => o.ProductionDate == d && o.ShiftCode == shift && o.MachineId == mc.MachineId && o.PartId == mc.PartId);
                    if (row is null)
                        db.Outputs.Add(new ProductionOutputRow
                        {
                            OutputId = db.NextOutputId(), ProductionDate = d, ShiftCode = shift, LineId = mc.LineId, MachineId = mc.MachineId, PartId = mc.PartId,
                            ProducedQty = qty, Source = "SIS", SourceKey = $"SIS-{d:yyyyMMdd}-{shift}-{m.Code}", LoadedAt = clock.UtcNow,
                        });
                    else if (row.ProducedQty != qty)
                    {
                        row.ProducedQty = qty;
                        row.LoadedAt = clock.UtcNow;
                    }
                }
            }
        }
    }

    private Dictionary<(int, int), ControlLimitDto> LoadLimits()
    {
        var result = new Dictionary<(int, int), ControlLimitDto>();
        foreach (var l in db.ControlLimits.Where(l => l.Status == "APPROVED" && l.EffectiveTo is null && l.MachineId is not null))
            if (SpcData.LoadCurrentLimit(db, l.CtqId, l.MachineId, null) is { } cur)
                result[(l.CtqId, l.MachineId!.Value)] = cur;
        return result;
    }

    // ================================================================ 알람 처리 (확인·종결)

    /// <summary>
    /// 발생한 알람을 사람처럼 처리한다. 확인 = 발생 + 10~50분, 종결 = 확인 + 1~6시간 (Cpk·불량률은 1~2일).
    /// 시각이 지난 것만 바꾸므로 언제 보더라도 최근 알람은 미처리/확인 상태로 남아 있다.
    /// 데모를 보는 사람이 직접 확인·종결한 알람은 이미 상태가 바뀌어 있어 그대로 둔다.
    /// </summary>
    private int Settle(DateTimeOffset now)
    {
        var ctx = Ctx();
        var changes = 0;
        foreach (var a in db.Alarms.Where(a => a.Status != "CLOSED").ToList())
        {
            var machineCode = db.Machine(a.MachineId)?.MachineCode;
            var def = Machines.FirstOrDefault(m => m.Code == machineCode);
            var line = def?.Line ?? "S1";
            var h = Stable($"settle|{a.AlarmId}");
            var ackAt = a.OccurredAt.AddMinutes(10 + h % 40);
            var daily = a.RuleCode is "CPK_BELOW" or "DEFECT_RATE";
            var closeAt = ackAt.AddMinutes(daily ? 24 * 60 + h % (24 * 60) : 60 + h % 300);
            var ep = def is null ? null : At(def, a.OccurredAt).Episode;
            var (ackNote, closeNote) = AlarmNotes(a.RuleCode, ep, machineCode ?? "", a.AlarmId);
            var eng = ctx.Users.GetValueOrDefault(daily ? "9001" : EngineerFor(line));
            var engAck = ctx.Users.GetValueOrDefault(EngineerFor(line));

            if (a.Status == "OPEN" && ackAt <= now)
            {
                a.Status = "ACK"; a.AckBy = engAck; a.AckAt = ackAt; a.AssigneeUserId = engAck; a.UpdatedBy = engAck;
                db.AlarmNotes.Add(new AlarmNoteRow { AlarmNoteId = db.NextAlarmNoteId(), AlarmId = a.AlarmId, NoteText = ackNote, CreatedBy = engAck, CreatedAt = ackAt });
                changes++;
            }
            if (a.Status == "ACK" && closeAt <= now && (a.AckAt is null || closeAt > a.AckAt))
            {
                a.Status = "CLOSED"; a.ClosedBy = eng; a.ClosedAt = closeAt; a.UpdatedBy = eng;
                db.AlarmNotes.Add(new AlarmNoteRow { AlarmNoteId = db.NextAlarmNoteId(), AlarmId = a.AlarmId, NoteText = closeNote, CreatedBy = eng, CreatedAt = closeAt });
                changes++;
            }
        }
        // 발송: 데모에서는 발생 12초 뒤 보낸 것으로 표시
        foreach (var n in db.Notifications.Where(n => n.Status == "PENDING"))
        {
            if (!db.AlarmById.TryGetValue(n.AlarmId, out var a) || a.OccurredAt >= now.AddSeconds(-12))
                continue;
            n.Status = "SENT";
            n.Attempts = 1;
            n.SentAt = a.OccurredAt.AddSeconds(12);
        }
        return changes;
    }

    // ================================================================ 기기·로그인 (W-11 화면용)

    /// <summary>교대 시작에 라인 태블릿 로그인, 평일 아침 품질 엔지니어 웹 로그인. 켜져 있는 기기는 LastSeenAt 갱신</summary>
    private void FleetTick(DateTimeOffset now, int days)
    {
        var ctx = Ctx();
        var today = DateOnly.FromDateTime(ToLocal(now));
        var tablet = db.Devices.ToDictionary(d => d.DeviceName, d => d.DeviceId);
        for (var day = today.AddDays(-days); day <= today; day = day.AddDays(1))
        {
            foreach (var line in new[] { "S1", "S2" })
            {
                foreach (var (shift, startHour) in new[] { ("DAY", 7.0), ("NIGHT", 19.0) })
                {
                    var no = InspectorFor(shift, line);
                    var key = $"{no}|{day:yyyyMMdd}|{shift}";
                    var start = Local(day, startHour - (3 + Stable("s|" + key) % 6) / 60.0);
                    var end = Local(day, startHour + 12 + (2 + Stable("e|" + key) % 5) / 60.0);
                    Session(ctx, no, tablet.TryGetValue(line + "-TAB-01", out var dev) ? dev : null, start, end, "SHIFT", now);
                }
            }
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;
            foreach (var no in new[] { "2001", "2002", "9001", "3001", "3002" })
            {
                var key = $"{no}|{day:yyyyMMdd}|WEB";
                var start = Local(day, 7.4 + Stable("s|" + key) % 50 / 60.0);
                var end = Local(day, 16.8 + Stable("e|" + key) % 70 / 60.0);
                Session(ctx, no, no == "2001" && day.DayNumber % 3 == 0 && tablet.TryGetValue("QA-PDA-01", out var pda) ? pda : null, start, end, "LOGOUT", now);
            }
        }

        var sync = now.AddMinutes(-(now.Minute % 10)).AddSeconds(-now.Second);
        foreach (var d in db.Devices.Where(d => LiveDevices.Contains(d.DeviceName) && !d.IsBlocked))
        {
            d.LastSeenAt = now;
            if (d.DeviceType is DeviceTypes.Tablet or DeviceTypes.Pda)
                d.LastTemplateSyncAt = sync;
        }
    }

    private void Session(Context ctx, string no, Guid? deviceId, DateTimeOffset start, DateTimeOffset end, string reason, DateTimeOffset now)
    {
        if (start > now || !ctx.Users.TryGetValue(no, out var userId))
            return;
        var s = db.Sessions.FirstOrDefault(x => x.UserId == userId && Math.Abs((x.StartedAt - start).TotalMinutes) < 2);
        var activity = end <= now ? end.AddMinutes(-3) : now;
        if (s is null)
        {
            db.Sessions.Add(new LoginSessionRow
            {
                SessionId = Guid.NewGuid(), UserId = userId, DeviceId = deviceId, Method = 2, StartedAt = start, LastActivityAt = activity,
                EndedAt = end <= now ? end : null, EndReason = end <= now ? reason : null,
            });
        }
        else if (s.EndedAt is null && s.EndReason is null)
        {
            s.LastActivityAt = activity;
            if (end <= now)
            {
                s.EndedAt = end;
                s.EndReason = reason;
            }
        }
    }

    // ================================================================ 공용

    private sealed record MachineCtx(int MachineId, int LineId, int PartId, long? RunId, string? MoldCode);

    private sealed record CtqCtx(int CtqId, decimal Lsl, decimal Usl);

    private sealed record Context(Dictionary<string, MachineCtx> Machines, Dictionary<(int PartId, string Code), CtqCtx> Ctqs, Dictionary<string, int> Users);

    /// <summary>기준정보가 화면에서 바뀔 수 있으므로(금형 교체 등) 매번 새로 읽는다. 표가 작아 비용은 무시할 만하다</summary>
    private Context Ctx()
    {
        if (_ctx is not null && _ctxAt == db.Runs.Count + db.Ctqs.Count * 1000 + db.Users.Count * 1_000_000)
            return _ctx;
        var machines = new Dictionary<string, MachineCtx>();
        foreach (var m in db.Machines.Where(m => m.IsActive))
        {
            var run = db.CurrentRun(m.MachineId);
            if (run is not null)
                machines[m.MachineCode] = new MachineCtx(m.MachineId, m.LineId, run.PartId, run.RunId, run.MoldCode);
        }
        // 공정 모델의 품번과 지금 생산 품번이 다르면(화면에서 금형 교체) 그 설비는 만들지 않는다
        foreach (var def in Machines)
            if (machines.TryGetValue(def.Code, out var mc) && db.Part(mc.PartId)?.PartNo != def.PartNo)
                machines.Remove(def.Code);
        var ctqs = db.Ctqs.Where(c => c.IsActive && c.Lsl is not null && c.Usl is not null)
            .GroupBy(c => (c.PartId, c.CtqCode)).ToDictionary(g => g.Key, g => { var c = g.First(); return new CtqCtx(c.CtqId, c.Lsl!.Value, c.Usl!.Value); });
        var users = db.Users.GroupBy(u => u.EmployeeNo).ToDictionary(g => g.Key, g => g.First().UserId);
        _ctxAt = db.Runs.Count + db.Ctqs.Count * 1000 + db.Users.Count * 1_000_000;
        return _ctx = new Context(machines, ctqs, users);
    }

    private int _ctxAt = -1;

    /// <summary>화면에서 기준정보(생산 품번·CTQ)를 바꾼 뒤 다시 읽게 한다</summary>
    public void InvalidateContext() => _ctx = null;

    private static DateTimeOffset Floor(DateTimeOffset t, TimeSpan step) => new(t.UtcTicks - t.UtcTicks % step.Ticks, TimeSpan.Zero);
}
