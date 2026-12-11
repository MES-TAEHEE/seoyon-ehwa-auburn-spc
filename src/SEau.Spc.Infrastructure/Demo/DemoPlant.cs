using System.Data;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Data.SqlClient;
using SEau.Spc.Contracts;
using static SEau.Spc.Infrastructure.Demo.DemoPlantModel;

namespace SEau.Spc.Infrastructure.Demo;

/// <summary>
/// 데모 공장 (개발 환경 전용, Demo:Enabled = true).
/// 1) 기준정보: 사출 호기 14대, 품번 11개(HMMA·KMMG), CTQ, 부적합 코드 27종, 검사원·품질 엔지니어
/// 2) 이력 채우기: 마지막 데이터 이후(처음이면 60일 전)부터 지금까지 검사·불량·생산실적·4M 를 한 번에 넣는다
///    처음에는 5일치로 관리한계를 산출·승인하고, 그 이전 9개월은 월별 알람 이력만 만든다 (12개월 알람 추이용)
/// 3) 실시간: 워커가 15초마다 지금까지 도래한 검사를 넣고 실제 알람 평가를 돌린다
///    MES 중량은 설비마다 15분, 태블릿 치수·불량은 2시간 주기
/// 4) 알람 처리: 발생 후 10~50분에 담당 엔지니어가 확인, 1~6시간 뒤 조치 내용과 함께 종결 (Cpk 미달은 1~2일)
/// 데이터 정합성(실제 SIS·MES 연동)은 실제 프로젝트에서 맞춘다. 여기서는 화면이 실제처럼 보이는 것이 목적이다.
/// </summary>
public sealed partial class DemoPlant(SqlConnectionFactory db, PlantCalendar calendar, SpcService spc, AlarmService alarms, TimeProvider clock)
{
    public const int HistoryDays = 60;
    private static readonly TimeSpan WeightEvery = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan TabletEvery = TimeSpan.FromHours(2);

    private readonly Dictionary<(int CtqId, int MachineId), double> _lastIndividual = new();
    private DateTimeOffset? _until;
    private Context? _ctx;

    public sealed record TickResult(int Inspections, int Alarms, int AlarmUpdates);

    // ================================================================ 기준정보

    public async Task EnsureMastersAsync(string plant, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var now = clock.GetUtcNow();

        foreach (var m in Machines)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                DECLARE @lineId INT = (SELECT LineId FROM mst.Line WHERE PlantCode = @plant AND LineCode = @Line);
                MERGE mst.Machine AS t
                USING (SELECT @Code AS MachineCode) AS s ON t.PlantCode = @plant AND t.MachineCode = s.MachineCode
                WHEN NOT MATCHED THEN INSERT (PlantCode, LineId, MachineCode, MachineName, QrCode, Tonnage, ExternalCode, DisplayOrder)
                     VALUES (@plant, @lineId, @Code, @name, 'SEAU:M:' + @Code, @Tonnage, @ext, @Order);
                """, new { plant, m.Line, m.Code, name = $"{m.Line} #{m.Order:00} {m.Maker} {m.Tonnage}T", m.Tonnage, m.Order, ext = $"INJ-{m.Line}-{m.Order:00}" }, cancellationToken: ct));
        }

        await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE mst.Part SET IsActive = 0, IsSpcTarget = 0 WHERE PlantCode = @plant AND PartNo LIKE 'DEV-%' AND IsActive = 1", new { plant }, cancellationToken: ct));
        foreach (var p in Parts)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                MERGE mst.Part AS t
                USING (SELECT @PartNo AS PartNo) AS s ON t.PlantCode = @plant AND t.PartNo = s.PartNo
                WHEN NOT MATCHED THEN INSERT (PlantCode, PartNo, PartName, CustomerCode, CarModel, ExternalCode, IsSpcTarget)
                     VALUES (@plant, @PartNo, @Name, @Customer, @Car, @PartNo, 1);
                """, new { plant, p.PartNo, p.Name, p.Customer, p.Car }, cancellationToken: ct));
            var order = 1;
            foreach (var c in p.Ctqs)
            {
                await conn.ExecuteAsync(new CommandDefinition("""
                    DECLARE @partId INT = (SELECT PartId FROM mst.Part WHERE PlantCode = @plant AND PartNo = @PartNo);
                    MERGE mst.Ctq AS t
                    USING (SELECT @partId AS PartId, @Code AS CtqCode) AS s ON t.PartId = s.PartId AND t.CtqCode = s.CtqCode
                    WHEN NOT MATCHED THEN INSERT (PlantCode, PartId, CtqCode, CtqName, CtqNameLocal, CtqType, Unit, DecimalPlaces, TargetValue, Lsl, Usl,
                                                  SubgroupSize, ChartType, SampleIntervalMin, DataSource, Gauge, DisplayOrder)
                         VALUES (@plant, @partId, @Code, @Name, @NameKo, @Type, @Unit, @Dec, @Target, @lsl, @usl, @N, @Chart, @IntervalMin, @Source, @Gauge, @order);
                    """, new
                {
                    plant, p.PartNo, c.Code, c.Name, c.NameKo, c.Type, c.Unit, c.Dec, c.Target,
                    lsl = Math.Round(c.Target - c.Tol, c.Dec + 2), usl = Math.Round(c.Target + c.Tol, c.Dec + 2),
                    c.N, c.Chart, c.IntervalMin, c.Source, c.Gauge, order = order++,
                }, cancellationToken: ct));
            }
        }

        var display = 1;
        foreach (var (code, en, ko, _) in DefectCodes)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                MERGE mst.DefectCode AS t
                USING (SELECT @code AS DefectCode) AS s ON t.PlantCode = @plant AND t.DefectCode = s.DefectCode
                WHEN NOT MATCHED THEN INSERT (PlantCode, DefectCode, NameEn, NameKo, DisplayOrder, RequiresReason, IntroducedRevision)
                     VALUES (@plant, @code, @en, @ko, @display, @reason, 'Rev.02');
                """, new { plant, code, en, ko, display = code == "AA" ? 999 : display, reason = code == "AA" }, cancellationToken: ct));
            display++;
        }

        foreach (var (code, value) in new (string, decimal)[] { ("DEFECT_RATE_TARGET", 2.0m), ("SURGE_COUNT", 9), ("SURGE_WINDOW_MIN", 240), ("TV_ROTATE_SEC", 20) })
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                MERGE mst.Threshold AS t
                USING (SELECT @code AS ThresholdCode) AS s
                   ON t.PlantCode = @plant AND t.ThresholdCode = s.ThresholdCode AND t.LineId IS NULL AND t.MachineId IS NULL AND t.PartId IS NULL
                WHEN MATCHED THEN UPDATE SET Value = @value
                WHEN NOT MATCHED THEN INSERT (PlantCode, ThresholdCode, Value) VALUES (@plant, @code, @value);
                """, new { plant, code, value }, cancellationToken: ct));
        }

        foreach (var (no, name, ko, role) in People)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                MERGE sec.AppUser AS t
                USING (SELECT @no AS EmployeeNo) AS s ON t.PlantCode = @plant AND t.EmployeeNo = s.EmployeeNo
                WHEN NOT MATCHED THEN INSERT (PlantCode, EmployeeNo, DisplayName, DisplayNameLocal, PreferredLanguage) VALUES (@plant, @no, @name, @ko, 'en');
                INSERT sec.UserRole (UserId, RoleCode)
                SELECT u.UserId, @role FROM sec.AppUser AS u
                WHERE u.PlantCode = @plant AND u.EmployeeNo = @no AND NOT EXISTS (SELECT 1 FROM sec.UserRole r WHERE r.UserId = u.UserId);
                """, new { plant, no, name, ko, role }, cancellationToken: ct));
        }
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT alm.RecipientGroupMember (GroupId, UserId)
            SELECT g.GroupId, u.UserId FROM alm.RecipientGroup AS g
            JOIN sec.AppUser AS u ON u.PlantCode = g.PlantCode AND u.EmployeeNo IN ('2001', '2002', '9001')
            WHERE g.PlantCode = @plant AND g.GroupCode = 'QA_TEAM'
              AND NOT EXISTS (SELECT 1 FROM alm.RecipientGroupMember x WHERE x.GroupId = g.GroupId AND x.UserId = u.UserId);
            """, new { plant }, cancellationToken: ct));

        // 생산 품번: 개발 샘플 품번은 종료, 데모 품번은 75일 전부터 생산 중
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE r SET EndedAt = DATEADD(MINUTE, 1, r.StartedAt)
            FROM mst.MachinePartRun AS r JOIN mst.Part AS p ON p.PartId = r.PartId
            WHERE r.PlantCode = @plant AND r.EndedAt IS NULL AND p.PartNo LIKE 'DEV-%';
            """, new { plant }, cancellationToken: ct));
        foreach (var m in Machines.Where(m => m.PartNo is not null))
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                DECLARE @machineId INT = (SELECT MachineId FROM mst.Machine WHERE PlantCode = @plant AND MachineCode = @Code);
                DECLARE @partId INT = (SELECT PartId FROM mst.Part WHERE PlantCode = @plant AND PartNo = @PartNo);
                IF NOT EXISTS (SELECT 1 FROM mst.MachinePartRun WHERE MachineId = @machineId AND PartId = @partId AND EndedAt IS NULL)
                    INSERT mst.MachinePartRun (PlantCode, MachineId, PartId, MoldCode, CavityCount, StartedAt, Source, SourceKey)
                    VALUES (@plant, @machineId, @partId, @mold, @Cavities, @started, 'MES', @wo);
                """, new
            {
                plant, m.Code, m.PartNo, m.Cavities,
                mold = $"M{m.PartNo!.Replace("-", "")[..9]}-{m.Order:00}",
                started = Db.Utc(now.AddDays(-75)),
                wo = $"WO-{now.AddDays(-75):yyMMdd}-{m.Code}",
            }, cancellationToken: ct));
        }
        await EnsureFleetAsync(conn, plant, now, ct);
        _ctx = null;
    }

    // ================================================================ 이력 채우기

    /// <summary>마지막 데이터 이후 지금까지 채운다. 처음이면 60일 전부터 + 관리한계 승인 + 과거 알람 이력</summary>
    public async Task<int> CatchUpAsync(string plant, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var ctx = await ContextAsync(plant, ct);
        var last = await LastGeneratedAsync(ct);
        var created = 0;

        if (last is null)
        {
            var start = now.AddDays(-HistoryDays);
            var phase1 = start.AddDays(5);
            created += (await GenerateAsync(ctx, start, phase1, null, ct)).Count;
            await ApproveInitialLimitsAsync(ctx, phase1, ct);
            await HistoricAlarmsAsync(ctx, start, ct);
            last = phase1;
        }

        // 하루씩: 넣고 → 관리한계 기준으로 의심되는 검사만 실제 알람 평가 → 일 단위 평가
        var limits = await LoadLimitsAsync(ct);
        for (var from = last.Value; from < now; from = from.AddDays(1))
        {
            var to = from.AddDays(1) < now ? from.AddDays(1) : now;
            var ids = await GenerateAsync(ctx, from, to, limits, ct);
            created += ids.Count;
            foreach (var id in ids.Where(x => x.Suspect))
                await alarms.EvaluateInspectionAsync(id.InspectionId, ct);
        }
        _until = now;
        await DailyAlarmsAsync(ctx, last.Value, now, ct);
        await SettleAsync(ctx, now, ct);
        await FleetTickAsync(ctx, now, 7, ct);
        return created;
    }

    /// <summary>실시간 1회: 직전 생성 이후 도래한 검사를 넣고, 실제 알람 평가, 알람 처리 진행</summary>
    public async Task<TickResult> TickAsync(string plant, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var ctx = await ContextAsync(plant, ct);
        var last = _until ?? await LastGeneratedAsync(ct) ?? now.AddMinutes(-1);
        var ids = last < now ? await GenerateAsync(ctx, last, now, null, ct) : [];
        _until = now;
        var raised = 0;
        foreach (var id in ids)
            raised += (await alarms.EvaluateInspectionAsync(id.InspectionId, ct)).Count;
        var updates = await SettleAsync(ctx, now, ct);
        await FleetTickAsync(ctx, now, 1, ct);
        return new TickResult(ids.Count, raised, updates);
    }

    /// <summary>전날 Cpk·불량률 일 평가 (실제 야간 워커와 같은 서비스). 발생 시각은 다음날 06:10 으로 맞춘다</summary>
    public async Task DailyAlarmsAsync(Context ctx, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var today = (await calendar.ResolveAsync(ctx.Plant, to, ct)).ProductionDate;
        var first = DateOnly.FromDateTime(ToLocal(from));
        for (var d = first; d < today; d = d.AddDays(1))
        {
            var key = d.ToString("yyyyMMdd");
            var done = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM alm.Alarm WHERE PlantCode = @Plant AND (DedupeKey LIKE 'CPK:' + @key + '%' OR DedupeKey LIKE 'RATE:' + @key + '%')",
                new { ctx.Plant, key }, cancellationToken: ct));
            if (done > 0)
                continue;
            await alarms.EvaluateDailyAsync(ctx.Plant, d, ct);
            var at = Local(d.AddDays(1), 6 + 10 / 60.0);
            if (at > to) at = to;
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE alm.Alarm SET OccurredAt = @at
                WHERE PlantCode = @Plant AND (DedupeKey LIKE 'CPK:' + @key + '%' OR DedupeKey LIKE 'RATE:' + @key + '%');
                UPDATE n SET CreatedAt = @at, NextAttemptAt = @at
                FROM alm.Notification AS n JOIN alm.Alarm AS a ON a.AlarmId = n.AlarmId
                WHERE a.PlantCode = @Plant AND (a.DedupeKey LIKE 'CPK:' + @key + '%' OR a.DedupeKey LIKE 'RATE:' + @key + '%');
                """, new { ctx.Plant, key, at = Db.Utc(at) }, cancellationToken: ct));
        }
    }

    // ================================================================ 생성

    public sealed record Created(long InspectionId, bool Suspect);

    private sealed record Ev(DateTimeOffset At, MachineDef M, bool Mes, List<(CtqDef Ctq, double[] Values)> Values, List<(string Code, int Qty, string? Reason)> Defects);

    private async Task<List<Created>> GenerateAsync(Context ctx, DateTimeOffset from, DateTimeOffset to, Dictionary<(int, int), ControlLimitDto>? limits, CancellationToken ct)
    {
        var events = new List<Ev>();
        foreach (var m in Machines.Where(m => m.PartNo is not null))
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
                var shift = (await calendar.ResolveAsync(ctx.Plant, at, ct)).ShiftCode;
                events.Add(new Ev(at, m, true, [(weight, Sample(m, weight, at, shift))], []));
            }

            // 태블릿: 2시간 슬롯, 치수 n개 + 직전 2시간 생산분의 불량
            for (var slot = Floor(from, TabletEvery); slot <= to; slot += TabletEvery)
            {
                var at = slot.AddMinutes(m.Order * 4 + (m.Line == "S2" ? 2 : 0)).AddSeconds(Stable($"tj|{m.Code}|{slot.UtcTicks}") % 360);
                if (at <= from || at > to || At(m, at).Down is not null)
                    continue;
                var shift = (await calendar.ResolveAsync(ctx.Plant, at, ct)).ShiftCode;
                events.Add(new Ev(at, m, false, dims.Select(c => (c, Sample(m, c, at, shift))).ToList(), Defects(m, at, Produced(m, at - TabletEvery, at))));
            }
        }
        events.Sort((a, b) => a.At.CompareTo(b.At));

        var result = new List<Created>();
        await using var conn = await db.OpenAsync(ct);
        foreach (var chunk in events.Chunk(3000))
            result.AddRange(await InsertAsync(conn, ctx, chunk, limits, ct));

        await FourMAsync(conn, ctx, from, to, ct);
        await OutputAsync(conn, ctx, from, to, ct);
        return result;
    }

    private async Task<List<Created>> InsertAsync(SqlConnection conn, Context ctx, Ev[] events, Dictionary<(int, int), ControlLimitDto>? limits, CancellationToken ct)
    {
        var head = new DataTable();
        foreach (var (name, type) in new (string, Type)[]
                 {
                     ("ClientGuid", typeof(Guid)), ("PlantCode", typeof(string)), ("LineId", typeof(int)), ("MachineId", typeof(int)), ("PartId", typeof(int)),
                     ("RunId", typeof(long)), ("MoldCode", typeof(string)), ("ShiftCode", typeof(string)), ("ProductionDate", typeof(DateTime)),
                     ("InspectedAt", typeof(DateTime)), ("ReceivedAt", typeof(DateTime)), ("Source", typeof(string)), ("SourceKey", typeof(string)),
                     ("ProductionType", typeof(string)), ("InspectorUserId", typeof(int)), ("IsOfflineCaptured", typeof(bool)), ("IsVoided", typeof(bool)),
                 })
            head.Columns.Add(name, type);

        var guids = new Guid[events.Length];
        for (var i = 0; i < events.Length; i++)
        {
            var e = events[i];
            var mc = ctx.Machines[e.M.Code];
            var shift = await calendar.ResolveAsync(ctx.Plant, e.At, ct);
            guids[i] = Guid.NewGuid();
            head.Rows.Add(guids[i], ctx.Plant, mc.LineId, mc.MachineId, mc.PartId, (object?)mc.RunId ?? DBNull.Value, (object?)mc.MoldCode ?? DBNull.Value, shift.ShiftCode,
                shift.ProductionDate.ToDateTime(TimeOnly.MinValue), e.At.UtcDateTime, e.At.UtcDateTime.AddSeconds(e.Mes ? 40 : 3),
                e.Mes ? "MES" : "TABLET", e.Mes ? (object)$"MES-{e.M.Code}-{e.At:yyyyMMddHHmmss}" : DBNull.Value, ProductionTypes.Mass,
                e.Mes ? DBNull.Value : (object)ctx.Users[InspectorFor(shift.ShiftCode, e.M.Line)], false, false);
        }
        await BulkAsync(conn, "spc.Inspection", head, ct);

        var ids = (await conn.QueryAsync<(Guid, long)>(new CommandDefinition(
            "SELECT ClientGuid, InspectionId FROM spc.Inspection WHERE InspectedAt BETWEEN @a AND @b",
            new { a = events[0].At.UtcDateTime, b = events[^1].At.UtcDateTime }, cancellationToken: ct))).ToDictionary(x => x.Item1, x => x.Item2);

        var meas = new DataTable();
        foreach (var (name, type) in new (string, Type)[]
                 {
                     ("InspectionId", typeof(long)), ("CtqId", typeof(int)), ("SampleNo", typeof(byte)), ("Value", typeof(decimal)),
                     ("LslSnapshot", typeof(decimal)), ("UslSnapshot", typeof(decimal)), ("OutOfSpecConfirmed", typeof(bool)),
                 })
            meas.Columns.Add(name, type);
        var defects = new DataTable();
        foreach (var (name, type) in new (string, Type)[]
                 {
                     ("InspectionId", typeof(long)), ("PlantCode", typeof(string)), ("DefectCode", typeof(string)), ("Qty", typeof(int)), ("Reason", typeof(string)),
                 })
            defects.Columns.Add(name, type);

        var result = new List<Created>();
        for (var i = 0; i < events.Length; i++)
        {
            var e = events[i];
            var id = ids[guids[i]];
            var mc = ctx.Machines[e.M.Code];
            var suspect = false;
            foreach (var (c, values) in e.Values)
            {
                var ctq = ctx.Ctqs[(mc.PartId, c.Code)];
                for (var s = 0; s < values.Length; s++)
                {
                    var outOfSpec = values[s] < (double)ctq.Lsl || values[s] > (double)ctq.Usl;
                    suspect |= outOfSpec;
                    meas.Rows.Add(id, ctq.CtqId, (byte)(s + 1), (decimal)values[s], ctq.Lsl, ctq.Usl, outOfSpec);
                }
                suspect |= IsSuspect(limits, ctq.CtqId, mc.MachineId, c, values);
            }
            foreach (var (code, qty, reason) in e.Defects)
            {
                defects.Rows.Add(id, ctx.Plant, code, qty, (object?)reason ?? DBNull.Value);
                suspect |= qty >= 3;
            }
            result.Add(new Created(id, suspect));
        }
        await BulkAsync(conn, "spc.Measurement", meas, ct);
        if (defects.Rows.Count > 0)
            await BulkAsync(conn, "spc.DefectEntry", defects, ct);
        return result;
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

    private static async Task BulkAsync(SqlConnection conn, string table, DataTable data, CancellationToken ct)
    {
        using var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.CheckConstraints, null) { DestinationTableName = table, BatchSize = 5000, BulkCopyTimeout = 300 };
        foreach (DataColumn c in data.Columns)
            bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
        await bulk.WriteToServerAsync(data, ct);
    }

    /// <summary>4M 변경: 수지 로트 교체, 이상 원인 조치, 비가동(금형 청소·PM)</summary>
    private static async Task FourMAsync(SqlConnection conn, Context ctx, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var rows = new List<object>();
        foreach (var m in Machines.Where(m => m.PartNo is not null))
        {
            var mc = ctx.Machines[m.Code];
            for (var d = DateOnly.FromDateTime(ToLocal(from)).AddDays(-1); d <= DateOnly.FromDateTime(ToLocal(to)); d = d.AddDays(1))
            {
                var p = Plan(m, d);
                void Add(DateTimeOffset at, string category, string type, string text, string user)
                {
                    if (at > from && at <= to)
                        rows.Add(new
                        {
                            guid = DeterministicGuid($"4m|{m.Code}|{type}|{at.UtcTicks}"), ctx.Plant, mc.MachineId, mc.PartId, category, type,
                            at = at.UtcDateTime, text, user = ctx.Users[user],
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
        if (rows.Count > 0)
            await conn.ExecuteAsync(new CommandDefinition("""
                IF NOT EXISTS (SELECT 1 FROM spc.Event4M WHERE ClientGuid = @guid)
                INSERT spc.Event4M (ClientGuid, PlantCode, MachineId, PartId, Category, EventType, OccurredAt, Description, Source, CreatedBy)
                VALUES (@guid, @Plant, @MachineId, @PartId, @category, @type, @at, @text, 'TABLET', @user);
                """, rows, cancellationToken: ct));
    }

    /// <summary>생산실적 (SIS 적재 흉내): [from, to] 에 걸친 교대의 누적 생산 수량</summary>
    private static async Task OutputAsync(SqlConnection conn, Context ctx, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var rows = new List<object>();
        for (var d = DateOnly.FromDateTime(ToLocal(from)).AddDays(-1); d <= DateOnly.FromDateTime(ToLocal(to)); d = d.AddDays(1))
        {
            foreach (var (shift, start, end) in new[] { ("DAY", Local(d, 7), Local(d, 19)), ("NIGHT", Local(d, 19), Local(d.AddDays(1), 7)) })
            {
                if (end <= from || start > to)
                    continue;
                foreach (var m in Machines.Where(m => m.PartNo is not null))
                {
                    var mc = ctx.Machines[m.Code];
                    var qty = Produced(m, start, end < to ? end : to);
                    rows.Add(new { ctx.Plant, day = d.ToDateTime(TimeOnly.MinValue), shift, mc.LineId, mc.MachineId, mc.PartId, qty, key = $"SIS-{d:yyyyMMdd}-{shift}-{m.Code}" });
                }
            }
        }
        await conn.ExecuteAsync(new CommandDefinition("""
            MERGE spc.ProductionOutput AS t
            USING (SELECT @Plant AS PlantCode, @day AS ProductionDate, @shift AS ShiftCode, @MachineId AS MachineId, @PartId AS PartId) AS s
               ON t.PlantCode = s.PlantCode AND t.ProductionDate = s.ProductionDate AND t.ShiftCode = s.ShiftCode AND t.MachineId = s.MachineId AND t.PartId = s.PartId
            WHEN MATCHED AND t.ProducedQty <> @qty THEN UPDATE SET ProducedQty = @qty, LoadedAt = SYSUTCDATETIME()
            WHEN NOT MATCHED THEN INSERT (PlantCode, ProductionDate, ShiftCode, LineId, MachineId, PartId, ProducedQty, Source, SourceKey)
                 VALUES (@Plant, @day, @shift, @LineId, @MachineId, @PartId, @qty, 'SIS', @key);
            """, rows, cancellationToken: ct));
    }

    // ================================================================ 관리한계·과거 알람

    private async Task ApproveInitialLimitsAsync(Context ctx, DateTimeOffset at, CancellationToken ct)
    {
        var manager = new Actor(ctx.Users["9001"], ctx.Plant, null, null, new HashSet<string> { Roles.QaManager });
        await using var conn = await db.OpenAsync(ct);
        foreach (var m in Machines.Where(m => m.PartNo is not null))
        {
            var mc = ctx.Machines[m.Code];
            foreach (var c in PartOf(m).Ctqs)
            {
                var ctq = ctx.Ctqs[(mc.PartId, c.Code)];
                var draft = await spc.CalculateDraftAsync(manager, new CalculateLimitRequest(ctq.CtqId, mc.MachineId, null, at, c.N == 1 ? 200 : 50), ct);
                await spc.ApproveAsync(manager, draft.ControlLimitId, ct);
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE spc.ControlLimit SET CreatedAt = @at, ApprovedAt = DATEADD(HOUR, 2, @at), EffectiveFrom = DATEADD(HOUR, 2, @at),
                           Note = N'Initial limits after PPAP run-at-rate' WHERE ControlLimitId = @id
                    """, new { at = at.UtcDateTime, id = draft.ControlLimitId }, cancellationToken: ct));
                if (c.N == 1)
                {
                    // MES 중량은 15분 간격이라 자기상관이 크다 → MR 기반 σ는 과소. 장기 σ 기준으로 넓힌다 (현장 관행)
                    await conn.ExecuteAsync(new CommandDefinition("""
                        UPDATE spc.ControlLimit
                           SET UclX = CenterX + (UclX - CenterX) * 1.45, LclX = CenterX - (CenterX - LclX) * 1.45,
                               UclDispersion = UclDispersion * 1.4,
                               Note = N'Initial limits after PPAP run-at-rate (long-term σ basis for MES weight)'
                         WHERE ControlLimitId = @id
                        """, new { id = draft.ControlLimitId }, cancellationToken: ct));
                }
            }
        }
    }


    private async Task<Dictionary<(int, int), ControlLimitDto>> LoadLimitsAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var ids = await conn.QueryAsync<(int CtqId, int MachineId)>(new CommandDefinition(
            "SELECT CtqId, MachineId FROM spc.ControlLimit WHERE Status = 'APPROVED' AND EffectiveTo IS NULL AND MachineId IS NOT NULL", cancellationToken: ct));
        var result = new Dictionary<(int, int), ControlLimitDto>();
        foreach (var (ctqId, machineId) in ids)
            if (await SpcData.LoadCurrentLimitAsync(conn, ctqId, machineId, null, ct) is { } l)
                result[(ctqId, machineId)] = l;
        return result;
    }

    /// <summary>데이터 이전 9개월의 알람 이력 (12개월 추이용). 점점 줄어드는 추세, 모두 종결</summary>
    private async Task HistoricAlarmsAsync(Context ctx, DateTimeOffset dataStart, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var firstMonth = new DateOnly(dataStart.Year, dataStart.Month, 1).AddMonths(-10);
        var rows = new List<object>();
        var rules = new (string Rule, string Severity, double W)[] { ("OUT_OF_CONTROL", "CRITICAL", 5), ("OUT_OF_SPEC", "CRITICAL", 1.5), ("DEFECT_SURGE", "CRITICAL", 1.2), ("CPK_BELOW", "WARNING", 2), ("DEFECT_RATE", "WARNING", 0.8) };
        var running = Machines.Where(m => m.PartNo is not null).ToArray();
        for (var i = 0; i < 10; i++)
        {
            var month = firstMonth.AddMonths(i);
            var r = Rng($"hist|{month:yyyyMM}");
            // 데모 실데이터(하루 7~8건, 월 230건 안팎)로 이어지도록 340건 → 250건으로 줄어드는 추세
            var count = (int)(340 - i * 10 + r.Next(-22, 23));
            for (var k = 0; k < count; k++)
            {
                var day = month.AddDays(r.Next(DateTime.DaysInMonth(month.Year, month.Month)));
                if (Local(day, 0) >= dataStart)
                    continue;
                var at = Local(day, r.NextDouble() * 24);
                var m = running[r.Next(running.Length)];
                var mc = ctx.Machines[m.Code];
                var x = r.NextDouble() * rules.Sum(z => z.W);
                var (rule, sev, _) = rules.First(z => (x -= z.W) <= 0);
                var c = PartOf(m).Ctqs[r.Next(PartOf(m).Ctqs.Length)];
                var ctq = ctx.Ctqs[(mc.PartId, c.Code)];
                var sigma = Sigma(m, c);
                var ucl = c.Target + 3 * sigma / Math.Sqrt(c.N);
                var obs = ucl + sigma * (0.1 + r.NextDouble() * 0.5);
                var fmt = "0." + new string('0', c.Dec + 1);
                var code = DefectCodes[r.Next(DefectCodes.Length - 1)].Code;
                var msg = rule switch
                {
                    "OUT_OF_CONTROL" => $"{m.Code} / {m.PartNo} / {c.Code}: {(c.N == 1 ? "I" : "X̄")} = {obs.ToString(fmt)} is outside control limits [{(2 * c.Target - ucl).ToString(fmt)} – {ucl.ToString(fmt)}].",
                    "OUT_OF_SPEC" => $"{m.Code} / {m.PartNo} / {c.Code}: {(c.Target + c.Tol * 1.04).ToString(fmt)} {c.Unit} is outside spec [{(c.Target - c.Tol).ToString(fmt)} – {(c.Target + c.Tol).ToString(fmt)}] (1 value(s)).",
                    "DEFECT_SURGE" => $"{m.Code} / {m.PartNo}: defect {code} reached {9 + r.Next(5)} in 240 min (threshold 9).",
                    "CPK_BELOW" => $"{m.Code} / {m.PartNo} / {c.Code}: Cpk {0.72 + r.NextDouble() * 0.25:0.00} is below target 1.00 on {day:yyyy-MM-dd}.",
                    _ => $"{m.Code} / {m.PartNo}: defect rate {2.1 + r.NextDouble() * 1.4:0.00}% is over target 2.00% on {day:yyyy-MM-dd}.",
                };
                var ack = at.AddMinutes(10 + r.Next(40));
                var close = ack.AddMinutes(60 + r.Next(300));
                var (ackNote, closeNote) = AlarmNotes(rule, null, m.Code, Stable(msg));
                rows.Add(new
                {
                    key = $"HIST:{month:yyyyMM}:{k}", ctx.Plant, rule, sev, mc.LineId, mc.MachineId, mc.PartId,
                    ctqId = rule is "DEFECT_SURGE" or "DEFECT_RATE" ? (int?)null : ctq.CtqId,
                    defect = rule == "DEFECT_SURGE" ? code : null,
                    day = day.ToDateTime(TimeOnly.MinValue), msg, at = at.UtcDateTime, ack = ack.UtcDateTime, close = close.UtcDateTime,
                    eng = ctx.Users[EngineerFor(m.Line)], ackNote, closeNote,
                });
            }
        }
        await conn.ExecuteAsync(new CommandDefinition("""
            DECLARE @id BIGINT;
            INSERT alm.Alarm (DedupeKey, PlantCode, RuleCode, Severity, LineId, MachineId, PartId, CtqId, DefectCode, ProductionDate, Message, OccurredAt,
                              Status, AssigneeUserId, AckBy, AckAt, ClosedBy, ClosedAt, UpdatedBy)
            VALUES (@key, @Plant, @rule, @sev, @LineId, @MachineId, @PartId, @ctqId, @defect, @day, @msg, @at, 'CLOSED', @eng, @eng, @ack, @eng, @close, @eng);
            SET @id = SCOPE_IDENTITY();
            INSERT alm.AlarmNote (AlarmId, NoteText, CreatedBy, CreatedAt) VALUES (@id, @ackNote, @eng, @ack), (@id, @closeNote, @eng, @close);
            INSERT alm.Notification (AlarmId, Channel, Target, Status, Attempts, CreatedAt, NextAttemptAt, SentAt)
            VALUES (@id, 'TEAMS', 'Teams:QualityChannel', 'SENT', 1, @at, @at, DATEADD(SECOND, 12, @at));
            """, rows, cancellationToken: ct));
    }

    // ================================================================ 알람 처리 (확인·종결)

    /// <summary>
    /// 발생한 알람을 사람처럼 처리한다. 확인 = 발생 + 10~50분, 종결 = 확인 + 1~6시간 (Cpk·불량률은 1~2일).
    /// 시각이 지난 것만 바꾸므로 언제 보더라도 최근 알람은 미처리/확인 상태로 남아 있다.
    /// </summary>
    public async Task<int> SettleAsync(Context ctx, DateTimeOffset now, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var open = await conn.QueryAsync<OpenAlarm>(new CommandDefinition("""
            SELECT a.AlarmId, a.RuleCode, a.Status, a.OccurredAt, a.AckAt, m.MachineCode
            FROM alm.Alarm AS a LEFT JOIN mst.Machine AS m ON m.MachineId = a.MachineId
            WHERE a.PlantCode = @Plant AND a.Status <> 'CLOSED'
            """, new { ctx.Plant }, cancellationToken: ct));
        var changes = 0;
        foreach (var a in open)
        {
            var def = Machines.FirstOrDefault(m => m.Code == a.MachineCode);
            var line = def?.Line ?? "S1";
            var occurred = Db.FromUtc(a.OccurredAt);
            var h = Stable($"settle|{a.AlarmId}");
            var ackAt = occurred.AddMinutes(10 + h % 40);
            var daily = a.RuleCode is "CPK_BELOW" or "DEFECT_RATE";
            var closeAt = ackAt.AddMinutes(daily ? 24 * 60 + h % (24 * 60) : 60 + h % 300);
            var ep = def is null ? null : At(def, occurred).Episode;
            var (ackNote, closeNote) = AlarmNotes(a.RuleCode, ep, a.MachineCode ?? "", a.AlarmId);
            var eng = ctx.Users[daily ? "9001" : EngineerFor(line)];
            var engAck = ctx.Users[EngineerFor(line)];

            if (a.Status == "OPEN" && ackAt <= now)
            {
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE alm.Alarm SET Status = 'ACK', AckBy = @u, AckAt = @at, AssigneeUserId = @u, UpdatedBy = @u WHERE AlarmId = @id AND Status = 'OPEN';
                    INSERT alm.AlarmNote (AlarmId, NoteText, CreatedBy, CreatedAt) VALUES (@id, @note, @u, @at);
                    """, new { id = a.AlarmId, u = engAck, at = ackAt.UtcDateTime, note = ackNote }, cancellationToken: ct));
                changes++;
            }
            if (closeAt <= now)
            {
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE alm.Alarm SET Status = 'CLOSED', ClosedBy = @u, ClosedAt = @at, UpdatedBy = @u WHERE AlarmId = @id AND Status = 'ACK';
                    INSERT alm.AlarmNote (AlarmId, NoteText, CreatedBy, CreatedAt) VALUES (@id, @note, @u, @at);
                    """, new { id = a.AlarmId, u = eng, at = closeAt.UtcDateTime, note = closeNote }, cancellationToken: ct));
                changes++;
            }
        }
        // 발송: 메일·Teams 가 설정되지 않은 데모에서는 발생 12초 뒤 보낸 것으로 표시
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE n SET Status = 'SENT', Attempts = 1, SentAt = DATEADD(SECOND, 12, a.OccurredAt)
            FROM alm.Notification AS n JOIN alm.Alarm AS a ON a.AlarmId = n.AlarmId
            WHERE n.Status = 'PENDING' AND a.OccurredAt < DATEADD(SECOND, -12, @now)
            """, new { now = now.UtcDateTime }, cancellationToken: ct));
        return changes;
    }

    // ================================================================ 공용

    public sealed record MachineCtx(int MachineId, int LineId, int PartId, long? RunId, string? MoldCode);

    public sealed record CtqCtx(int CtqId, decimal Lsl, decimal Usl);

    public sealed record Context(string Plant, Dictionary<string, MachineCtx> Machines, Dictionary<(int PartId, string Code), CtqCtx> Ctqs, Dictionary<string, int> Users);

    public async Task<Context> ContextAsync(string plant, CancellationToken ct)
    {
        if (_ctx is { } c && c.Plant == plant)
            return c;
        await using var conn = await db.OpenAsync(ct);
        var machines = (await conn.QueryAsync<(string Code, int MachineId, int LineId, int? PartId, long? RunId, string? Mold)>(new CommandDefinition("""
            SELECT m.MachineCode, m.MachineId, m.LineId, r.PartId, r.RunId, r.MoldCode
            FROM mst.Machine AS m
            OUTER APPLY (SELECT TOP (1) x.PartId, x.RunId, x.MoldCode FROM mst.MachinePartRun AS x
                         JOIN mst.Part AS p ON p.PartId = x.PartId AND p.IsActive = 1
                         WHERE x.MachineId = m.MachineId AND x.EndedAt IS NULL ORDER BY x.StartedAt DESC) AS r
            WHERE m.PlantCode = @plant
            """, new { plant }, cancellationToken: ct)))
            .ToDictionary(x => x.Code, x => new MachineCtx(x.MachineId, x.LineId, x.PartId ?? 0, x.RunId, x.Mold));
        var ctqs = (await conn.QueryAsync<(int PartId, string Code, int CtqId, decimal Lsl, decimal Usl)>(new CommandDefinition(
            "SELECT PartId, CtqCode, CtqId, Lsl, Usl FROM mst.Ctq WHERE PlantCode = @plant AND Lsl IS NOT NULL AND Usl IS NOT NULL", new { plant }, cancellationToken: ct)))
            .ToDictionary(x => (x.PartId, x.Code), x => new CtqCtx(x.CtqId, x.Lsl, x.Usl));
        var users = (await conn.QueryAsync<(string No, int Id)>(new CommandDefinition(
            "SELECT EmployeeNo, UserId FROM sec.AppUser WHERE PlantCode = @plant", new { plant }, cancellationToken: ct))).ToDictionary(x => x.No, x => x.Id);
        _ctx = new Context(plant, machines, ctqs, users);
        return _ctx;
    }

    /// <summary>마지막으로 생성한 시각 = 생성기가 만든(세션 없는 MES·태블릿) 검사 중 가장 최근. 서버 재시작 시에만 쓴다</summary>
    private async Task<DateTimeOffset?> LastGeneratedAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var last = await conn.ExecuteScalarAsync<DateTime?>(new CommandDefinition(
            "SELECT MAX(InspectedAt) FROM spc.Inspection WHERE Source IN ('MES', 'TABLET') AND SessionId IS NULL", cancellationToken: ct));
        return last is null ? null : Db.FromUtc(last.Value);
    }

    private static DateTimeOffset Floor(DateTimeOffset t, TimeSpan step) => new(t.UtcTicks - t.UtcTicks % step.Ticks, TimeSpan.Zero);

    private static Guid DeterministicGuid(string s) => new(MD5.HashData(Encoding.UTF8.GetBytes(s)));

    private sealed class OpenAlarm
    {
        public long AlarmId { get; set; }
        public string RuleCode { get; set; } = "";
        public string Status { get; set; } = "";
        public DateTime OccurredAt { get; set; }
        public DateTime? AckAt { get; set; }
        public string? MachineCode { get; set; }
    }
}
