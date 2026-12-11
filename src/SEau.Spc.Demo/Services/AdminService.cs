using System.Net.Mail;
using System.Text.RegularExpressions;
using SEau.Spc.Contracts;
using SEau.Spc.Demo.Data;

namespace SEau.Spc.Demo.Services;

/// <summary>
/// 기준정보 관리 (W-08 설비·품번·생산 품번, W-09 CTQ·임계값, W-10 부적합 코드, W-11 사용자·수신자 그룹·기기).
/// Infrastructure/AdminService.cs 의 메모리판. SQL 의 고유 제약(대소문자 무시)은 저장 전에 직접 검사한다.
/// 삭제는 없다: 비활성(IsActive = 0)으로 바꾸면 태블릿 목록에서 빠지고 과거 데이터는 그대로 남는다.
/// </summary>
public sealed partial class AdminService(DemoDb db, PlantCalendar calendar, DemoClock clock)
{
    private static readonly HashSet<string> CtqTypes = ["WEIGHT", "DIMENSION", "OTHER"];
    private static readonly HashSet<string> ChartTypes = ["XBAR_R", "XBAR_S", "I_MR"];
    private static readonly HashSet<string> DataSources = ["TABLET", "MES", "BOTH"];
    private static readonly HashSet<string> Languages = ["en", "ko", "es"];

    // SQL Server 기본 정렬(CI)과 비슷하게: 대소문자 무시
    private static readonly StringComparer Ci = StringComparer.OrdinalIgnoreCase;

    // ================================================================ W-08 설비

    public Task<IReadOnlyList<MachineAdminDto>> ListMachinesAsync(Actor actor, CancellationToken ct)
    {
        if (!InPlant(actor))
            return Task.FromResult<IReadOnlyList<MachineAdminDto>>([]);
        var today = calendar.Resolve(clock.UtcNow).ProductionDate;
        // 설비별 마지막 검사·오늘 검사 수 (무효 제외)
        var last = new Dictionary<int, DateTimeOffset>();
        var todayCount = new Dictionary<int, int>();
        foreach (var i in db.Inspections)
        {
            if (i.IsVoided)
                continue;
            if (!last.TryGetValue(i.MachineId, out var t) || i.InspectedAt > t)
                last[i.MachineId] = i.InspectedAt;
            if (i.ProductionDate == today)
                todayCount[i.MachineId] = todayCount.GetValueOrDefault(i.MachineId) + 1;
        }
        var runs = LoadRuns(null, openOnly: true).ToLookup(r => r.MachineId);
        var result = (
            from m in db.Machines
            join l in db.Lines on m.LineId equals l.LineId
            select (m, l))
            .OrderBy(x => x.l.DisplayOrder).ThenBy(x => x.m.DisplayOrder).ThenBy(x => x.m.MachineCode, Ci)
            .Select(x => new MachineAdminDto(x.m.MachineId, x.m.LineId, x.l.LineCode, x.m.MachineCode, x.m.MachineName, x.m.QrCode, x.m.Tonnage,
                x.m.ExternalCode, x.m.DisplayOrder, x.m.IsSpcTarget, x.m.IsActive, runs[x.m.MachineId].ToList(),
                last.TryGetValue(x.m.MachineId, out var at) ? at : null, todayCount.GetValueOrDefault(x.m.MachineId)))
            .ToList();
        return Task.FromResult<IReadOnlyList<MachineAdminDto>>(result);
    }

    public Task<int> SaveMachineAsync(Actor actor, MachineSaveRequest r, CancellationToken ct)
    {
        var code = Required(r.MachineCode, nameof(r.MachineCode), 30).ToUpperInvariant();
        var name = Required(r.MachineName, nameof(r.MachineName), 100);
        if (!CodePattern().IsMatch(code))
            throw ApiException.Validation(nameof(r.MachineCode), "Machine code may use letters, digits and '-' only.");
        if (r.Tonnage is < 1 or > 10000)
            throw ApiException.Validation(nameof(r.Tonnage), "Tonnage must be between 1 and 10000.");

        EnsureLine(actor, r.LineId);
        var ext = Optional(r.ExternalCode, 50);
        const string duplicate = "A machine with this code or MES code already exists.";
        if (r.MachineId is null)
        {
            // UQ_Machine_Code, UQ_Machine_Qr, UX_Machine_External
            var qr = "SEAU:M:" + code;
            if (db.Machines.Any(m => Ci.Equals(m.MachineCode, code) || Ci.Equals(m.QrCode, qr) || (ext is not null && Ci.Equals(m.ExternalCode, ext))))
                throw ApiException.Conflict(duplicate);
            var row = new MachineRow
            {
                MachineId = db.NextMachineId(), LineId = r.LineId, MachineCode = code, MachineName = name, QrCode = qr, Tonnage = r.Tonnage,
                ExternalCode = ext, DisplayOrder = r.DisplayOrder, IsSpcTarget = r.IsSpcTarget, IsActive = r.IsActive, UpdatedBy = actor.UserId,
            };
            db.Machines.Add(row);
            return Task.FromResult(row.MachineId);
        }
        // QR 은 이미 설비에 붙어 있으므로 코드가 바뀌어도 유지한다
        var m0 = (InPlant(actor) ? db.Machine(r.MachineId) : null) ?? throw ApiException.NotFound("Machine");
        if (db.Machines.Any(m => m.MachineId != m0.MachineId && (Ci.Equals(m.MachineCode, code) || (ext is not null && Ci.Equals(m.ExternalCode, ext)))))
            throw ApiException.Conflict(duplicate);
        m0.LineId = r.LineId;
        m0.MachineCode = code;
        m0.MachineName = name;
        m0.Tonnage = r.Tonnage;
        m0.ExternalCode = ext;
        m0.DisplayOrder = r.DisplayOrder;
        m0.IsSpcTarget = r.IsSpcTarget;
        m0.IsActive = r.IsActive;
        m0.UpdatedBy = actor.UserId;
        return Task.FromResult(m0.MachineId);
    }

    // ================================================================ W-08 품번

    public Task<IReadOnlyList<PartAdminDto>> ListPartsAsync(Actor actor, CancellationToken ct)
    {
        if (!InPlant(actor))
            return Task.FromResult<IReadOnlyList<PartAdminDto>>([]);
        var ctqCount = db.Ctqs.Where(c => c.IsActive).GroupBy(c => c.PartId).ToDictionary(g => g.Key, g => g.Count());
        // 열린 생산 품번의 설비 코드 (STRING_AGG ... ORDER BY MachineCode)
        var runningOn = (
            from r in db.Runs
            where r.EndedAt is null
            join m in db.Machines on r.MachineId equals m.MachineId
            select (r.PartId, m.MachineCode))
            .GroupBy(x => x.PartId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(x => x.MachineCode).OrderBy(x => x, Ci).ToList());
        var result = db.Parts
            .OrderByDescending(p => p.IsActive).ThenByDescending(p => p.IsSpcTarget).ThenBy(p => p.CustomerCode, Ci).ThenBy(p => p.PartNo, Ci)
            .Select(p => new PartAdminDto(p.PartId, p.PartNo, p.PartName, p.CustomerCode, p.CarModel, p.ExternalCode, p.IsSpcTarget, p.IsActive,
                ctqCount.GetValueOrDefault(p.PartId), runningOn.TryGetValue(p.PartId, out var on) ? on : []))
            .ToList();
        return Task.FromResult<IReadOnlyList<PartAdminDto>>(result);
    }

    public Task<int> SavePartAsync(Actor actor, PartSaveRequest r, CancellationToken ct)
    {
        var partNo = Required(r.PartNo, nameof(r.PartNo), 40).ToUpperInvariant();
        var name = Required(r.PartName, nameof(r.PartName), 200);
        var customer = Optional(r.CustomerCode, 20)?.ToUpperInvariant();
        var car = Optional(r.CarModel, 50);
        var ext = Optional(r.ExternalCode, 50);
        const string duplicate = "A part with this number already exists.";
        if (r.PartId is null)
        {
            // UQ_Part_No
            if (db.Parts.Any(p => Ci.Equals(p.PartNo, partNo)))
                throw ApiException.Conflict(duplicate);
            var row = new PartRow
            {
                PartId = db.NextPartId(), PartNo = partNo, PartName = name, CustomerCode = customer, CarModel = car, ExternalCode = ext,
                IsSpcTarget = r.IsSpcTarget, IsActive = r.IsActive, UpdatedBy = actor.UserId,
            };
            db.Parts.Add(row);
            return Task.FromResult(row.PartId);
        }
        var p0 = (InPlant(actor) ? db.Part(r.PartId) : null) ?? throw ApiException.NotFound("Part");
        if (db.Parts.Any(p => p.PartId != p0.PartId && Ci.Equals(p.PartNo, partNo)))
            throw ApiException.Conflict(duplicate);
        p0.PartNo = partNo;
        p0.PartName = name;
        p0.CustomerCode = customer;
        p0.CarModel = car;
        p0.ExternalCode = ext;
        p0.IsSpcTarget = r.IsSpcTarget;
        p0.IsActive = r.IsActive;
        p0.UpdatedBy = actor.UserId;
        return Task.FromResult(p0.PartId);
    }

    // ================================================================ W-08 생산 품번 (설비 ↔ 품번)

    public Task<IReadOnlyList<RunAdminDto>> ListRunsAsync(Actor actor, int machineId, CancellationToken ct)
        => Task.FromResult(InPlant(actor) ? LoadRuns(machineId, openOnly: false) : (IReadOnlyList<RunAdminDto>)[]);

    /// <summary>수동 지정 (MES 작업지시가 안 들어올 때). 금형 교체면 기존 품번을 같이 종료한다</summary>
    public Task<long> StartRunAsync(Actor actor, StartRunRequest r, CancellationToken ct)
    {
        if (r.CavityCount is < 1 or > 64)
            throw ApiException.Validation(nameof(r.CavityCount), "Cavities must be between 1 and 64.");
        var ok = InPlant(actor) && db.Machine(r.MachineId) is { IsActive: true } && db.Part(r.PartId) is { IsActive: true };
        if (!ok)
            throw ApiException.Validation(nameof(r.PartId), "Pick an active machine and an active part.");

        var now = clock.UtcNow;
        // 트랜잭션: 충돌이면 종료 처리도 되돌린다 → 먼저 검사하고 나서 바꾼다
        var toEnd = r.EndOthers
            ? db.Runs.Where(x => x.MachineId == r.MachineId && x.EndedAt is null && x.StartedAt < now).ToList()
            : [];
        var open = db.Runs.Count(x => x.MachineId == r.MachineId && x.PartId == r.PartId && x.EndedAt is null && !toEnd.Contains(x));
        if (open > 0)
            throw ApiException.Conflict("This part is already running on this machine.");
        var mold = Optional(r.MoldCode, 40)?.ToUpperInvariant();
        foreach (var x in toEnd)
            x.EndedAt = now;
        var row = new MachinePartRunRow
        {
            RunId = db.NextRunId(), MachineId = r.MachineId, PartId = r.PartId, MoldCode = mold, CavityCount = (byte?)r.CavityCount,
            StartedAt = now, Source = "MANUAL", CreatedBy = actor.UserId, CreatedAt = now,
        };
        db.Runs.Add(row);
        return Task.FromResult(row.RunId);
    }

    public Task EndRunAsync(Actor actor, long runId, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var run = (InPlant(actor) ? db.Runs.FirstOrDefault(x => x.RunId == runId && x.EndedAt is null) : null)
                  ?? throw ApiException.NotFound("Running part");
        run.EndedAt = now > run.StartedAt ? now : run.StartedAt.AddMilliseconds(1);
        return Task.CompletedTask;
    }

    private List<RunAdminDto> LoadRuns(int? machineId, bool openOnly) => (
            from r in db.Runs
            where (machineId == null || r.MachineId == machineId) && (!openOnly || r.EndedAt == null)
            join m in db.Machines on r.MachineId equals m.MachineId
            join p in db.Parts on r.PartId equals p.PartId
            select (r, m, p))
        .OrderBy(x => x.r.EndedAt is null ? 0 : 1).ThenByDescending(x => x.r.StartedAt)
        .Take(500)
        .Select(x => new RunAdminDto(x.r.RunId, x.r.MachineId, x.m.MachineCode, x.r.PartId, x.p.PartNo, x.p.PartName, x.r.MoldCode, x.r.CavityCount,
            x.r.StartedAt, x.r.EndedAt, x.r.Source, x.r.SourceKey, db.UserName(x.r.CreatedBy)))
        .ToList();

    // ================================================================ W-09 CTQ

    public Task<IReadOnlyList<CtqAdminDto>> ListCtqsAsync(Actor actor, int? partId, CancellationToken ct)
    {
        if (!InPlant(actor))
            return Task.FromResult<IReadOnlyList<CtqAdminDto>>([]);
        var since = clock.UtcNow.AddDays(-30);
        // CTQ 별 최근 30일 부분군(검사) 수. 검사 목록은 시간 오름차순이라 뒤에서부터 훑는다
        var subgroups = new Dictionary<int, int>();
        for (var k = db.Inspections.Count - 1; k >= 0; k--)
        {
            var i = db.Inspections[k];
            if (i.InspectedAt < since)
                break;
            if (i.IsVoided)
                continue;
            foreach (var ctqId in i.Measurements.Select(m => m.CtqId).Distinct())
                subgroups[ctqId] = subgroups.GetValueOrDefault(ctqId) + 1;
        }
        var approved = db.ControlLimits.Where(l => l.Status == "APPROVED" && l.EffectiveTo is null).Select(l => l.CtqId).ToHashSet();
        var result = (
                from c in db.Ctqs
                where partId == null || c.PartId == partId
                join p in db.Parts on c.PartId equals p.PartId
                select (c, p))
            .OrderBy(x => x.p.PartNo, Ci).ThenByDescending(x => x.c.IsActive).ThenBy(x => x.c.DisplayOrder).ThenBy(x => x.c.CtqCode, Ci)
            .Select(x => new CtqAdminDto(x.c.CtqId, x.c.PartId, x.p.PartNo, x.c.CtqCode, x.c.CtqName, x.c.CtqNameLocal, x.c.CtqType, x.c.Unit,
                x.c.DecimalPlaces, x.c.TargetValue, x.c.Lsl, x.c.Usl, x.c.SubgroupSize, x.c.ChartType, x.c.SampleIntervalMin, x.c.DataSource,
                x.c.PerCavity, x.c.Gauge, x.c.DisplayOrder, x.c.IsActive, approved.Contains(x.c.CtqId), subgroups.GetValueOrDefault(x.c.CtqId)))
            .ToList();
        return Task.FromResult<IReadOnlyList<CtqAdminDto>>(result);
    }

    /// <summary>
    /// 규격 변경은 이후 측정부터 적용된다 (과거 측정은 저장 시점 규격 스냅샷으로 판정).
    /// 부분군 크기·관리도 종류를 바꾸면 기존 관리한계와 맞지 않으므로, 승인된 한계가 있으면 막는다 (새 CTQ 로 만들도록)
    /// </summary>
    public Task<int> SaveCtqAsync(Actor actor, CtqSaveRequest r, CancellationToken ct)
    {
        var code = Required(r.CtqCode, nameof(r.CtqCode), 20).ToUpperInvariant();
        var name = Required(r.CtqName, nameof(r.CtqName), 100);
        var unit = Required(r.Unit, nameof(r.Unit), 10);
        if (!CodePattern().IsMatch(code))
            throw ApiException.Validation(nameof(r.CtqCode), "CTQ code may use letters, digits and '-' only.");
        if (!CtqTypes.Contains(r.CtqType))
            throw ApiException.Validation(nameof(r.CtqType), "Unknown CTQ type.");
        if (!ChartTypes.Contains(r.ChartType))
            throw ApiException.Validation(nameof(r.ChartType), "Unknown chart type.");
        if (!DataSources.Contains(r.DataSource))
            throw ApiException.Validation(nameof(r.DataSource), "Unknown data source.");
        if (r.DecimalPlaces is < 0 or > 6)
            throw ApiException.Validation(nameof(r.DecimalPlaces), "Decimals must be 0 to 6.");
        if (r.ChartType == "I_MR" ? r.SubgroupSize != 1 : r.SubgroupSize is < 2 or > 25)
            throw ApiException.Validation(nameof(r.SubgroupSize), r.ChartType == "I_MR" ? "I-MR charts use n = 1." : "Xbar charts need n between 2 and 25.");
        if (r.Lsl is null && r.Usl is null)
            throw ApiException.Validation(nameof(r.Lsl), "Enter at least one spec limit.");
        if (r.Lsl is { } lo && r.Usl is { } hi && lo >= hi)
            throw ApiException.Validation(nameof(r.Usl), "USL must be greater than LSL.");
        if (r.TargetValue is { } t && ((r.Lsl is { } l && t < l) || (r.Usl is { } u && t > u)))
            throw ApiException.Validation(nameof(r.TargetValue), "Target must be inside the spec limits.");
        if (r.SampleIntervalMin is < 1 or > 1440)
            throw ApiException.Validation(nameof(r.SampleIntervalMin), "Interval must be 1 to 1440 minutes.");

        if (!InPlant(actor) || db.Part(r.PartId) is null)
            throw ApiException.Validation(nameof(r.PartId), "Part not found.");

        CtqRow? old = null;
        if (r.CtqId is { } id)
        {
            old = db.Ctq(id) ?? throw ApiException.NotFound("CTQ");
            if (old.PartId != r.PartId)
                throw ApiException.Validation(nameof(r.PartId), "A CTQ cannot move to another part.");
            if (old.SubgroupSize != r.SubgroupSize || old.ChartType != r.ChartType)
            {
                var limits = db.ControlLimits.Count(x => x.CtqId == id && x.Status == "APPROVED" && x.EffectiveTo is null);
                if (limits > 0)
                    throw ApiException.Conflict("This CTQ has approved control limits. Changing n or the chart type would break them — add a new CTQ instead.");
            }
        }

        var local = Optional(r.CtqNameLocal, 100);
        var gauge = Optional(r.Gauge, 100);
        // UQ_Ctq_Code (PartId, CtqCode)
        if (db.Ctqs.Any(c => c.PartId == r.PartId && c.CtqId != r.CtqId && Ci.Equals(c.CtqCode, code)))
            throw ApiException.Conflict("This part already has a CTQ with this code.");

        var row = old ?? new CtqRow { CtqId = db.NextCtqId(), PartId = r.PartId };
        row.CtqCode = code;
        row.CtqName = name;
        row.CtqNameLocal = local;
        row.CtqType = r.CtqType;
        row.Unit = unit;
        row.DecimalPlaces = (byte)r.DecimalPlaces;
        row.TargetValue = r.TargetValue;
        row.Lsl = r.Lsl;
        row.Usl = r.Usl;
        row.SubgroupSize = (byte)r.SubgroupSize;
        row.ChartType = r.ChartType;
        row.SampleIntervalMin = r.SampleIntervalMin;
        row.DataSource = r.DataSource;
        row.PerCavity = r.PerCavity;
        row.Gauge = gauge;
        row.DisplayOrder = r.DisplayOrder;
        row.IsActive = r.IsActive;
        row.UpdatedBy = actor.UserId;
        if (old is null)
            db.Ctqs.Add(row);
        return Task.FromResult(row.CtqId);
    }

    // ================================================================ W-09 임계값

    public Task<IReadOnlyList<ThresholdCodeDto>> ListThresholdCodesAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<ThresholdCodeDto>>(db.ThresholdCodes.OrderBy(c => c.ThresholdCode, Ci)
            .Select(c => new ThresholdCodeDto(c.ThresholdCode, c.Unit, c.Description)).ToList());

    public Task<IReadOnlyList<ThresholdDto>> ListThresholdsAsync(Actor actor, CancellationToken ct)
    {
        if (!InPlant(actor))
            return Task.FromResult<IReadOnlyList<ThresholdDto>>([]);
        var result = (
                from t in db.Thresholds
                join c in db.ThresholdCodes on t.ThresholdCode equals c.ThresholdCode
                select (t, c, l: db.Line(t.LineId), m: db.Machine(t.MachineId), p: db.Part(t.PartId)))
            .OrderBy(x => x.t.ThresholdCode, Ci)
            .ThenBy(x => (x.t.PartId is null ? 0 : 4) + (x.t.MachineId is null ? 0 : 2) + (x.t.LineId is null ? 0 : 1))
            .ThenBy(x => x.l?.LineCode, Ci).ThenBy(x => x.m?.MachineCode, Ci).ThenBy(x => x.p?.PartNo, Ci)
            .Select(x => new ThresholdDto(x.t.ThresholdId, x.t.ThresholdCode, x.c.Unit, x.c.Description, x.t.LineId, x.l?.LineCode,
                x.t.MachineId, x.m?.MachineCode, x.t.PartId, x.p?.PartNo, x.t.Value, x.t.Note))
            .ToList();
        return Task.FromResult<IReadOnlyList<ThresholdDto>>(result);
    }

    public Task<int> SaveThresholdAsync(Actor actor, ThresholdSaveRequest r, CancellationToken ct)
    {
        var unit = db.ThresholdCodes.FirstOrDefault(c => Ci.Equals(c.ThresholdCode, r.ThresholdCode))?.Unit
                   ?? throw ApiException.Validation(nameof(r.ThresholdCode), "Unknown threshold.");
        var (min, max) = unit switch { "ratio" => (0.1m, 3m), "pct" => (0.01m, 100m), "min" => (1m, 10080m), "sec" => (5m, 600m), _ => (1m, 100000m) };
        if (r.Value < min || r.Value > max)
            throw ApiException.Validation(nameof(r.Value), $"Value must be between {min} and {max} {unit}.");
        if (r.LineId is { } lineId)
            EnsureLine(actor, lineId);

        var note = Optional(r.Note, 200);
        var now = clock.UtcNow;
        if (r.ThresholdId is null)
        {
            // DB 에서는 FK 오류(500). 데모는 같은 자리에서 검증 오류로 알린다
            if (r.MachineId is not null && db.Machine(r.MachineId) is null)
                throw ApiException.Validation(nameof(r.MachineId), "Machine not found.");
            if (r.PartId is not null && db.Part(r.PartId) is null)
                throw ApiException.Validation(nameof(r.PartId), "Part not found.");
            // UX_Threshold_Scope: NULL 끼리도 같은 값으로 본다
            if (db.Thresholds.Any(t => Ci.Equals(t.ThresholdCode, r.ThresholdCode) && t.LineId == r.LineId && t.MachineId == r.MachineId && t.PartId == r.PartId))
                throw ApiException.Conflict("There is already a value for this scope. Edit that row instead.");
            var row = new ThresholdRow
            {
                ThresholdId = db.NextThresholdId(), ThresholdCode = r.ThresholdCode, LineId = r.LineId, MachineId = r.MachineId, PartId = r.PartId,
                Value = r.Value, Note = note, UpdatedBy = actor.UserId, ValidFrom = now,
            };
            db.Thresholds.Add(row);
            return Task.FromResult(row.ThresholdId);
        }
        var t0 = (InPlant(actor) ? db.Thresholds.FirstOrDefault(t => t.ThresholdId == r.ThresholdId) : null) ?? throw ApiException.NotFound("Threshold");
        t0.Value = r.Value;
        t0.Note = note;
        t0.UpdatedBy = actor.UserId;
        t0.ValidFrom = now;
        return Task.FromResult(t0.ThresholdId);
    }

    /// <summary>범위별 덮어쓰기 값만 지울 수 있다 (공장 기본값은 남긴다)</summary>
    public Task DeleteThresholdAsync(Actor actor, int thresholdId, CancellationToken ct)
    {
        var n = InPlant(actor)
            ? db.Thresholds.RemoveAll(t => t.ThresholdId == thresholdId && (t.LineId is not null || t.MachineId is not null || t.PartId is not null))
            : 0;
        if (n == 0)
            throw ApiException.Conflict("Only line, machine or part overrides can be removed. Edit the plant default instead.");
        return Task.CompletedTask;
    }

    // ================================================================ W-10 부적합 코드

    public Task<IReadOnlyList<DefectCodeAdminDto>> ListDefectCodesAsync(Actor actor, CancellationToken ct)
    {
        if (!InPlant(actor))
            return Task.FromResult<IReadOnlyList<DefectCodeAdminDto>>([]);
        var since = calendar.Resolve(clock.UtcNow).ProductionDate.AddDays(-29);
        // spc.vDefectDaily (무효 제외, Qty > 0) 를 코드별로 합산
        var qty = new Dictionary<string, int>(Ci);
        foreach (var i in db.Inspections)
        {
            if (i.IsVoided || i.ProductionDate < since)
                continue;
            foreach (var d in i.Defects)
                if (d.Qty > 0)
                    qty[d.DefectCode] = qty.GetValueOrDefault(d.DefectCode) + d.Qty;
        }
        var result = db.DefectCodes
            .OrderByDescending(c => c.IsActive).ThenBy(c => c.DisplayOrder).ThenBy(c => c.DefectCode, Ci)
            .Select(c => new DefectCodeAdminDto(c.DefectCode, c.NameEn, c.NameKo, c.DisplayOrder, c.ColorHex, c.RequiresReason, c.IntroducedRevision,
                c.PromotedFromReason, c.IsActive, qty.GetValueOrDefault(c.DefectCode)))
            .ToList();
        return Task.FromResult<IReadOnlyList<DefectCodeAdminDto>>(result);
    }

    public Task<IReadOnlyList<DefectRevisionDto>> ListDefectRevisionsAsync(Actor actor, CancellationToken ct)
    {
        if (!InPlant(actor))
            return Task.FromResult<IReadOnlyList<DefectRevisionDto>>([]);
        var result = db.DefectCodeRevisions
            .OrderByDescending(r => r.EffectiveDate).ThenByDescending(r => r.RevisionNo, Ci)
            .Select(r => new DefectRevisionDto(r.RevisionNo, r.EffectiveDate, r.Summary, db.UserName(r.ApprovedBy),
                db.DefectCodes.Count(c => Ci.Equals(c.IntroducedRevision, r.RevisionNo))))
            .ToList();
        return Task.FromResult<IReadOnlyList<DefectRevisionDto>>(result);
    }

    /// <summary>AA 사유 집계 (최근 90일). 반복되는 사유가 위로 온다</summary>
    public Task<IReadOnlyList<ReasonCandidateDto>> ListOtherReasonsAsync(Actor actor, CancellationToken ct)
    {
        if (!InPlant(actor))
            return Task.FromResult<IReadOnlyList<ReasonCandidateDto>>([]);
        var since = clock.UtcNow.AddDays(-90);
        var needsReason = db.DefectCodes.Where(c => c.RequiresReason).Select(c => c.DefectCode).ToHashSet(Ci);
        var entries = new List<(InspectionRow I, DefectEntryRow D)>();
        for (var k = db.Inspections.Count - 1; k >= 0; k--)
        {
            var i = db.Inspections[k];
            if (i.InspectedAt < since)
                break;
            if (i.IsVoided)
                continue;
            foreach (var d in i.Defects)
                if (d.Qty > 0 && d.Reason is not null && needsReason.Contains(d.DefectCode))
                    entries.Add((i, d));
        }
        // GROUP BY LOWER(LTRIM(RTRIM(Reason))): 대소문자·앞뒤 공백 무시
        var result = entries
            .GroupBy(x => x.D.Reason!.Trim(' ').ToLowerInvariant())
            .OrderByDescending(g => g.Count())
            .Take(30)
            .Select(g => new ReasonCandidateDto(
                g.Select(x => x.D.Reason!).OrderBy(x => x, Ci).ThenBy(x => x, StringComparer.Ordinal).First(),
                g.Count(), g.Sum(x => x.D.Qty), g.Max(x => x.I.InspectedAt), g.Select(x => x.I.MachineId).Distinct().Count()))
            .ToList();
        return Task.FromResult<IReadOnlyList<ReasonCandidateDto>>(result);
    }

    /// <summary>신규 코드는 개정 번호가 필요하다. 없는 개정이면 오늘 날짜로 만든다 (승인자 = 저장한 사람)</summary>
    public Task SaveDefectCodeAsync(Actor actor, DefectCodeSaveRequest r, CancellationToken ct)
    {
        var code = Required(r.DefectCode, nameof(r.DefectCode), 10).ToUpperInvariant();
        var en = Required(r.NameEn, nameof(r.NameEn), 100);
        if (!CodePattern().IsMatch(code))
            throw ApiException.Validation(nameof(r.DefectCode), "Code may use letters, digits and '-' only.");
        var color = Optional(r.ColorHex, 7);
        if (color is not null && !ColorPattern().IsMatch(color))
            throw ApiException.Validation(nameof(r.ColorHex), "Colour must look like #1A2B3C.");
        if (r.DisplayOrder is < 0 or > 9999)
            throw ApiException.Validation(nameof(r.DisplayOrder), "Order must be 0 to 9999.");

        if (!r.IsNew)
        {
            var ko0 = Optional(r.NameKo, 100);
            var c0 = (InPlant(actor) ? db.DefectCodes.FirstOrDefault(c => Ci.Equals(c.DefectCode, code)) : null)
                     ?? throw ApiException.NotFound("Defect code");
            c0.NameEn = en;
            c0.NameKo = ko0;
            c0.DisplayOrder = r.DisplayOrder;
            c0.ColorHex = color;
            c0.IsActive = r.IsActive;
            c0.UpdatedBy = actor.UserId;
            return Task.CompletedTask;
        }

        var rev = Required(r.RevisionNo, nameof(r.RevisionNo), 10);
        var now = clock.UtcNow;
        var today = calendar.Resolve(now).ProductionDate;
        // 트랜잭션: 코드 중복이면 개정도 만들지 않는다 → 검사를 먼저 끝낸다
        var summary = Optional(r.RevisionSummary, 400) ?? $"Added {code} ({en})";
        var ko = Optional(r.NameKo, 100);
        var promoted = Optional(r.PromotedFromReason, 200);
        if (db.DefectCodes.Any(c => Ci.Equals(c.DefectCode, code)))
            throw ApiException.Conflict("This defect code already exists.");
        if (!db.DefectCodeRevisions.Any(x => Ci.Equals(x.RevisionNo, rev)))
            db.DefectCodeRevisions.Add(new DefectCodeRevisionRow { RevisionNo = rev, EffectiveDate = today, Summary = summary, ApprovedBy = actor.UserId, CreatedAt = now });
        db.DefectCodes.Add(new DefectCodeRow
        {
            DefectCode = code, NameEn = en, NameKo = ko, DisplayOrder = r.DisplayOrder, ColorHex = color, RequiresReason = false,
            IntroducedRevision = rev, PromotedFromReason = promoted, IsActive = r.IsActive, UpdatedBy = actor.UserId,
        });
        return Task.CompletedTask;
    }

    // ================================================================ W-11 사용자

    public Task<IReadOnlyList<RoleDto>> ListRolesAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RoleDto>>(db.Roles.Select(r => new RoleDto(r.RoleCode, r.RoleName, r.Description))
            .OrderBy(r => Array.IndexOf(RoleOrder, r.RoleCode)).ToList());

    private static readonly string[] RoleOrder = [Roles.Inspector, Roles.QaManager, Roles.SysAdmin, Roles.Viewer, Roles.Kiosk];

    public Task<IReadOnlyList<UserAdminDto>> ListUsersAsync(Actor actor, CancellationToken ct)
    {
        if (!InPlant(actor))
            return Task.FromResult<IReadOnlyList<UserAdminDto>>([]);
        var now = clock.UtcNow;
        var pins = db.Credentials.Where(c => c.CredentialType == "PIN").GroupBy(c => c.UserId).ToDictionary(g => g.Key, g => g.First());
        var lastLogin = db.Sessions.GroupBy(s => s.UserId).ToDictionary(g => g.Key, g => g.Max(s => s.StartedAt));
        // 무효 검사도 포함 (원 SQL 과 같다)
        var lastInspection = new Dictionary<int, DateTimeOffset>();
        foreach (var i in db.Inspections)
            if (i.InspectorUserId is { } uid && (!lastInspection.TryGetValue(uid, out var t) || i.InspectedAt > t))
                lastInspection[uid] = i.InspectedAt;
        var roles = db.UserRoles.ToLookup(r => r.UserId, r => r.RoleCode);

        var result = db.Users
            .OrderByDescending(u => u.IsActive).ThenBy(u => u.EmployeeNo, Ci)
            .Select(u =>
            {
                var pin = pins.GetValueOrDefault(u.UserId);
                return new UserAdminDto(u.UserId, u.EmployeeNo, u.DisplayName, u.DisplayNameLocal, u.Email, u.PreferredLanguage, u.IsActive,
                    roles[u.UserId].OrderBy(x => Array.IndexOf(RoleOrder, x)).ToList(),
                    pin is not null, pin?.MustChange ?? false, pin?.LockedUntil > now,
                    0, // 지문 템플릿 표는 데모에 없다
                    lastLogin.TryGetValue(u.UserId, out var login) ? login : null,
                    lastInspection.TryGetValue(u.UserId, out var insp) ? insp : null);
            })
            .ToList();
        return Task.FromResult<IReadOnlyList<UserAdminDto>>(result);
    }

    /// <summary>
    /// 역할 변경·비활성화는 즉시 그 사용자의 열린 세션을 끝낸다 (다음 요청부터 새 권한).
    /// 자기 자신의 관리자 권한은 뺄 수 없다 (마지막 관리자가 잠기는 것 방지)
    /// </summary>
    public Task<int> SaveUserAsync(Actor actor, UserSaveRequest r, CancellationToken ct)
    {
        var no = Required(r.EmployeeNo, nameof(r.EmployeeNo), 20);
        var name = Required(r.DisplayName, nameof(r.DisplayName), 100);
        if (!EmployeeNoPattern().IsMatch(no))
            throw ApiException.Validation(nameof(r.EmployeeNo), "Employee number may use letters and digits only.");
        var email = Optional(r.Email, 256);
        if (email is not null && !MailAddress.TryCreate(email, out _))
            throw ApiException.Validation(nameof(r.Email), "Email address is not valid.");
        if (!Languages.Contains(r.PreferredLanguage))
            throw ApiException.Validation(nameof(r.PreferredLanguage), "Unknown language.");
        var roles = r.Roles.Distinct().ToList();
        if (roles.Count == 0)
            throw ApiException.Validation(nameof(r.Roles), "Pick at least one role.");
        if (roles.Any(x => !RoleOrder.Contains(x)))
            throw ApiException.Validation(nameof(r.Roles), "Unknown role.");
        if (r.UserId == actor.UserId && (!r.IsActive || !roles.Contains(Roles.SysAdmin)))
            throw ApiException.Validation(nameof(r.Roles), "You cannot remove your own admin role or deactivate yourself.");
        if (r.UserId is null && ValidatePin(r.InitialPin) is { } pinProblem)
            throw ApiException.Validation(nameof(r.InitialPin), pinProblem);

        var now = clock.UtcNow;
        var local = Optional(r.DisplayNameLocal, 100);
        const string duplicate = "This employee number is already used.";
        AppUserRow user;
        var rolesChanged = true;
        if (r.UserId is null)
        {
            // UQ_AppUser_PlantEmp
            if (db.Users.Any(u => Ci.Equals(u.EmployeeNo, no)))
                throw ApiException.Conflict(duplicate);
            user = new AppUserRow
            {
                UserId = db.NextUserId(), EmployeeNo = no, DisplayName = name, DisplayNameLocal = local, Email = email,
                PreferredLanguage = r.PreferredLanguage, IsActive = r.IsActive, CreatedAt = now, CreatedBy = actor.UserId,
            };
            db.Users.Add(user);
        }
        else
        {
            user = (InPlant(actor) ? db.User(r.UserId) : null) ?? throw ApiException.NotFound("User");
            if (db.Users.Any(u => u.UserId != user.UserId && Ci.Equals(u.EmployeeNo, no)))
                throw ApiException.Conflict(duplicate);
            user.EmployeeNo = no;
            user.DisplayName = name;
            user.DisplayNameLocal = local;
            user.Email = email;
            user.PreferredLanguage = r.PreferredLanguage;
            user.IsActive = r.IsActive;
            user.UpdatedAt = now;
            user.UpdatedBy = actor.UserId;
            rolesChanged = !db.RolesOf(user.UserId).ToHashSet().SetEquals(roles);
        }

        var id = user.UserId;
        if (rolesChanged)
        {
            db.UserRoles.RemoveAll(x => x.UserId == id && !roles.Contains(x.RoleCode));
            foreach (var code in roles.Where(code => !db.UserRoles.Any(x => x.UserId == id && x.RoleCode == code)).ToList())
                db.UserRoles.Add(new UserRoleRow { UserId = id, RoleCode = code, GrantedAt = now, GrantedBy = actor.UserId });
        }
        if (r.UserId is not null && (rolesChanged || !r.IsActive))
            foreach (var s in db.Sessions.Where(s => s.UserId == id && s.EndedAt is null))
            {
                s.EndedAt = now;
                s.EndReason = "FORCED";
            }

        if (r.UserId is null)
            UpsertPin(id, r.InitialPin!, mustChange: true, now);
        return Task.FromResult(id);
    }

    /// <summary>PIN 잠금 해제 (실패 횟수 초기화). PIN 자체는 그대로</summary>
    public Task UnlockPinAsync(Actor actor, int userId, CancellationToken ct)
    {
        var c = (InPlant(actor) && db.User(userId) is not null ? db.Credentials.FirstOrDefault(x => x.UserId == userId && x.CredentialType == "PIN") : null)
                ?? throw ApiException.NotFound("PIN");
        c.FailedCount = 0;
        c.LockedUntil = null;
        return Task.CompletedTask;
    }

    // ================================================================ W-11 알람 수신자 그룹

    public Task<IReadOnlyList<RecipientGroupDto>> ListGroupsAsync(Actor actor, CancellationToken ct)
    {
        if (!InPlant(actor))
            return Task.FromResult<IReadOnlyList<RecipientGroupDto>>([]);
        var since = clock.UtcNow.AddDays(-7);
        var routingGroup = db.AlarmRoutings.ToDictionary(r => r.RoutingId, r => r.GroupId);
        var sent = db.Notifications
            .Where(n => n.Status == "SENT" && n.CreatedAt >= since && n.RoutingId is { } rid && routingGroup.ContainsKey(rid))
            .GroupBy(n => routingGroup[n.RoutingId!.Value]).ToDictionary(g => g.Key, g => g.Count());
        var members = db.RecipientGroupMembers
            .Select(m => (m, u: db.User(m.UserId)))
            .Select(x => (x.m.GroupId, x.m.UserId, Name: x.u?.DisplayName ?? x.m.ExternalEmail ?? "", Email: x.u?.Email ?? x.m.ExternalEmail))
            .OrderBy(x => x.UserId is null ? 1 : 0).ThenBy(x => x.Name, Ci)
            .ToLookup(x => x.GroupId);
        var result = db.RecipientGroups
            .OrderByDescending(g => g.IsActive).ThenBy(g => g.GroupCode, Ci)
            .Select(g => new RecipientGroupDto(g.GroupId, g.GroupCode, g.GroupName, g.TeamsWebhookRef, g.IsActive,
                members[g.GroupId].Select(m => new RecipientMemberDto(m.UserId, m.Name, m.Email)).ToList(),
                db.AlarmRoutings.Where(r => r.GroupId == g.GroupId && r.IsActive).Select(r => r.RuleCode + ":" + r.Channel)
                    .Distinct(Ci).OrderBy(x => x, Ci).ToList(),
                sent.GetValueOrDefault(g.GroupId)))
            .ToList();
        return Task.FromResult<IReadOnlyList<RecipientGroupDto>>(result);
    }

    public Task<int> SaveGroupAsync(Actor actor, RecipientGroupSaveRequest r, CancellationToken ct)
    {
        var code = Required(r.GroupCode, nameof(r.GroupCode), 30).ToUpperInvariant().Replace(' ', '_');
        var name = Required(r.GroupName, nameof(r.GroupName), 100);
        var emails = r.ExternalEmails.Select(e => e.Trim()).Where(e => e.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (emails.FirstOrDefault(e => !MailAddress.TryCreate(e, out _)) is { } bad)
            throw ApiException.Validation(nameof(r.ExternalEmails), $"'{bad}' is not a valid email address.");
        var userIds = r.UserIds.Distinct().ToList();

        // 트랜잭션: 오류가 나면 아무것도 바뀌지 않도록 검사를 모두 끝낸 뒤 쓴다
        var hook = Optional(r.TeamsWebhookRef, 100);
        RecipientGroupRow? group = null;
        if (r.GroupId is not null)
            group = (InPlant(actor) ? db.RecipientGroups.FirstOrDefault(g => g.GroupId == r.GroupId) : null) ?? throw ApiException.NotFound("Recipient group");
        // UQ_RecipientGroup_Code
        if (db.RecipientGroups.Any(g => g.GroupId != r.GroupId && Ci.Equals(g.GroupCode, code)))
            throw ApiException.Conflict("A group with this code already exists.");
        var valid = InPlant(actor) ? db.Users.Count(u => userIds.Contains(u.UserId)) : 0;
        if (valid != userIds.Count)
            throw ApiException.Validation(nameof(r.UserIds), "Unknown user in members.");

        if (group is null)
        {
            group = new RecipientGroupRow { GroupId = db.NextGroupId() };
            db.RecipientGroups.Add(group);
        }
        group.GroupCode = code;
        group.GroupName = name;
        group.TeamsWebhookRef = hook;
        group.IsActive = r.IsActive;
        group.UpdatedBy = actor.UserId;

        var id = group.GroupId;
        var now = clock.UtcNow;
        db.RecipientGroupMembers.RemoveAll(m => m.GroupId == id
            && ((m.UserId is { } uid && !userIds.Contains(uid)) || (m.ExternalEmail is { } e && !emails.Contains(e, Ci))));
        foreach (var u in userIds)
            if (!db.RecipientGroupMembers.Any(m => m.GroupId == id && m.UserId == u))
                db.RecipientGroupMembers.Add(new RecipientGroupMemberRow { MemberId = db.NextMemberId(), GroupId = id, UserId = u, AddedBy = actor.UserId, AddedAt = now });
        foreach (var e in emails)
            if (!db.RecipientGroupMembers.Any(m => m.GroupId == id && Ci.Equals(m.ExternalEmail, e)))
                db.RecipientGroupMembers.Add(new RecipientGroupMemberRow { MemberId = db.NextMemberId(), GroupId = id, ExternalEmail = e, AddedBy = actor.UserId, AddedAt = now });
        return Task.FromResult(id);
    }

    // ================================================================ W-11 기기

    public Task<IReadOnlyList<DeviceAdminDto>> ListDevicesAsync(Actor actor, CancellationToken ct)
    {
        if (!InPlant(actor))
            return Task.FromResult<IReadOnlyList<DeviceAdminDto>>([]);
        // 기기별 마지막 로그인 사용자
        var lastUser = db.Sessions
            .Where(s => s.DeviceId is not null && db.User(s.UserId) is not null)
            .GroupBy(s => s.DeviceId!.Value)
            .ToDictionary(g => g.Key, g => db.UserName(g.MaxBy(s => s.StartedAt)!.UserId));
        var result = db.Devices
            .OrderBy(d => d.IsBlocked).ThenBy(d => d.DeviceType switch { "TABLET" => 1, "PDA" => 2, "TV" => 3, _ => 4 }).ThenBy(d => d.DeviceName, Ci)
            .Select(d => new DeviceAdminDto(d.DeviceId, d.DeviceType, d.DeviceName, d.Model, d.SerialNo, d.AppVersion, d.IsBlocked,
                d.BlockedAt, d.BlockedReason, d.RegisteredAt, db.UserName(d.RegisteredBy), d.LastSeenAt, d.LastTemplateSyncAt,
                !d.IsBlocked, // 데모에는 DeviceKeyHash 가 없다: 차단(키 회수)된 기기만 키 없음으로 본다
                lastUser.GetValueOrDefault(d.DeviceId)))
            .ToList();
        return Task.FromResult<IReadOnlyList<DeviceAdminDto>>(result);
    }

    // ================================================================ 공통

    /// <summary>데모 DB 는 공장 하나뿐: 다른 공장 호출자에게는 아무 행도 없는 것과 같다</summary>
    private bool InPlant(Actor actor) => actor.PlantCode == db.Plant.PlantCode;

    private void EnsureLine(Actor actor, int lineId)
    {
        if (!InPlant(actor) || db.Line(lineId) is null)
            throw ApiException.Validation("LineId", "Line not found.");
    }

    /// <summary>AuthService.UpsertPinAsync 의 MERGE (데모는 PIN 원문 저장)</summary>
    private void UpsertPin(int userId, string pin, bool mustChange, DateTimeOffset now)
    {
        var c = db.Credentials.FirstOrDefault(x => x.UserId == userId && x.CredentialType == "PIN");
        if (c is null)
        {
            db.Credentials.Add(new UserCredentialRow { UserId = userId, CredentialType = "PIN", Pin = pin, UpdatedAt = now, MustChange = mustChange });
            return;
        }
        c.Pin = pin;
        c.UpdatedAt = now;
        c.MustChange = mustChange;
        c.FailedCount = 0;
        c.LockedUntil = null;
    }

    /// <summary>PinHasher.Validate: 숫자 4~8자리, 같은 숫자 반복·연속 숫자 금지</summary>
    private static string? ValidatePin(string? pin)
    {
        if (string.IsNullOrEmpty(pin) || pin.Length is < 4 or > 8 || !pin.All(char.IsAsciiDigit))
            return "PIN must be 4 to 8 digits.";
        if (pin.Distinct().Count() == 1)
            return "PIN cannot repeat a single digit.";
        var ascending = true;
        var descending = true;
        for (var i = 1; i < pin.Length; i++)
        {
            ascending &= pin[i] - pin[i - 1] == 1;
            descending &= pin[i] - pin[i - 1] == -1;
        }
        return ascending || descending ? "PIN cannot be a simple sequence." : null;
    }

    private static string Required(string? value, string field, int max)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v))
            throw ApiException.Validation(field, $"{Label(field)} is required.");
        if (v.Length > max)
            throw ApiException.Validation(field, $"{Label(field)} is too long (max {max}).");
        return v;
    }

    private static string? Optional(string? value, int max)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v))
            return null;
        return v.Length > max ? throw ApiException.Validation("value", $"'{v[..Math.Min(20, v.Length)]}…' is too long (max {max}).") : v;
    }

    private static string Label(string field) => SplitWords().Replace(field, " $1").Trim() is var s ? char.ToUpperInvariant(s[0]) + s[1..].ToLowerInvariant() : field;

    [GeneratedRegex("^[A-Z0-9][A-Z0-9-]*$")]
    private static partial Regex CodePattern();

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex ColorPattern();

    [GeneratedRegex("^[A-Za-z0-9]+$")]
    private static partial Regex EmployeeNoPattern();

    [GeneratedRegex("(?<!^)([A-Z])")]
    private static partial Regex SplitWords();
}
