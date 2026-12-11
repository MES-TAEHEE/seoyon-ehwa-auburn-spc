using System.Runtime.CompilerServices;
using SEau.Spc.Contracts;
using SEau.Spc.Demo.Data;

namespace SEau.Spc.Demo.Services;

/// <summary>
/// 검사 저장·조회·무효·정정 (FR-TB-02~09, FR-AU-03). Infrastructure/InspectionService.cs 의 메모리판.
/// 서버가 다시 확인하는 것: 설비·품번·CTQ 관계, 샘플 번호 범위, 규격 이탈 재확인, AA 사유, 입력 시각 범위.
/// DB 트리거(030) 중 동작에 영향을 주는 규칙(무효 복구 금지, 수정 시각 변경 필수)도 여기서 확인한다.
/// 알람 평가는 하지 않는다 (호출자가 한다).
/// </summary>
public sealed class InspectionService(DemoDb db, PlantCalendar calendar, SpcOptions options, DemoClock clock)
{
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(5);

    public Task<InspectionSubmitResponse> SubmitAsync(Actor actor, InspectionSubmitRequest request, CancellationToken ct)
    {
        if (request.ClientGuid == Guid.Empty)
            throw ApiException.Validation(nameof(request.ClientGuid), "ClientGuid is required.");

        // 1) 오프라인 재전송: 이미 저장된 ClientGuid 면 그대로 돌려준다
        if (FindByClientGuid(request.ClientGuid) is { } existing)
            return Task.FromResult(existing with { WasDuplicate = true });

        var measurements = request.Measurements ?? [];
        var defects = request.Defects ?? [];
        if (measurements.Count == 0 && defects.Count(d => d.Qty > 0) == 0)
            throw ApiException.Validation("Measurements", "Enter at least one measurement or defect.");

        var now = clock.UtcNow;
        if (request.InspectedAt > now + FutureTolerance)
            throw ApiException.Validation(nameof(request.InspectedAt), "Inspection time is in the future. Check the device clock.");
        if (request.InspectedAt < now - options.OfflineMaxAge)
            throw ApiException.Validation(nameof(request.InspectedAt), "Inspection is too old to upload. Contact a QA manager.");

        // 2) 기준정보 확인 (데모는 공장 1개: 행의 PlantCode = db.Plant.PlantCode)
        var machine = db.Machines.FirstOrDefault(m => m.MachineId == request.MachineId && m.IsActive);
        if (machine is null || !InPlant(actor.PlantCode))
            throw ApiException.Validation(nameof(request.MachineId), "Unknown machine.");

        if (!db.Parts.Any(p => p.PartId == request.PartId && p.IsActive) || !InPlant(actor.PlantCode))
            throw ApiException.Validation(nameof(request.PartId), "Unknown part.");

        // SQL 비교는 대소문자 무시. 저장은 코드 표의 표기로 한다 (메모리 비교는 대소문자 구분이라)
        var productionType = db.ProductionTypes.FirstOrDefault(t => string.Equals(t.ProductionType, request.ProductionType, StringComparison.OrdinalIgnoreCase))
            ?? throw ApiException.Validation(nameof(request.ProductionType), "Unknown production type.");

        var ctqs = db.Ctqs.Where(c => c.PartId == request.PartId && c.IsActive).ToDictionary(c => c.CtqId);

        var errors = new Dictionary<string, string[]>();
        var seen = new HashSet<(int, int?, int)>();
        var outOfSpec = 0;
        for (var i = 0; i < measurements.Count; i++)
        {
            var m = measurements[i];
            var key = $"Measurements[{i}]";
            if (!ctqs.TryGetValue(m.CtqId, out var ctq))
            {
                errors[key] = ["This CTQ does not belong to the part."];
                continue;
            }
            if (m.SampleNo < 1 || m.SampleNo > ctq.SubgroupSize)
                errors[key] = [$"Sample number must be 1-{ctq.SubgroupSize} for {ctq.CtqCode}."];
            else if (m.CavityNo is < 1 or > 64)
                errors[key] = ["Cavity number must be 1-64."];
            else if (!seen.Add((m.CtqId, m.CavityNo, m.SampleNo)))
                errors[key] = ["Duplicate sample."];
            else if ((ctq.Lsl is { } lsl && m.Value < lsl) || (ctq.Usl is { } usl && m.Value > usl))
            {
                outOfSpec++;
                if (!m.OutOfSpecConfirmed)
                    errors[key] = [$"{ctq.CtqCode} value {m.Value} is out of specification. Confirm the value to save."];
            }
        }

        var codes = (InPlant(actor.PlantCode) ? db.DefectCodes.Where(c => c.IsActive) : [])
            .ToDictionary(c => c.DefectCode, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < defects.Count; i++)
        {
            var d = defects[i];
            var key = $"Defects[{i}]";
            if (!codes.TryGetValue(d.DefectCode ?? "", out var code))
                errors[key] = ["Unknown defect code."];
            else if (d.Qty is < 0 or > 100_000)
                errors[key] = ["Quantity is out of range."];
            else if (code.RequiresReason && d.Qty > 0 && (d.Reason?.Trim().Length ?? 0) < 3)
                errors[key] = [$"Defect {code.DefectCode} needs a detailed reason."];
            else if (d.CavityNo is < 1 or > 64)
                errors[key] = ["Cavity number must be 1-64."];
        }

        if (errors.Count > 0)
        {
            var onlyOutOfSpec = errors.Values.All(v => v[0].Contains("out of specification", StringComparison.Ordinal));
            throw new ApiException(422, onlyOutOfSpec ? ApiErrorCodes.OutOfSpecNotConfirmed : ApiErrorCodes.Validation,
                onlyOutOfSpec ? "Some values are out of specification. Confirm them to save." : "Some inputs are invalid.", errors);
        }

        // 3) 교대·생산일자, 검사 시각에 열려 있던 생산 품번 이력
        var shift = calendar.Resolve(request.InspectedAt);
        var run = db.Runs
            .Where(r => r.MachineId == request.MachineId && r.PartId == request.PartId && r.StartedAt <= request.InspectedAt
                        && (r.EndedAt is null || r.EndedAt > request.InspectedAt))
            .OrderByDescending(r => r.StartedAt)
            .FirstOrDefault();

        // 4) 저장 (검증을 모두 마친 뒤 한 번에 붙이므로 중간 실패가 없다)
        var inspection = new InspectionRow
        {
            InspectionId = db.NextInspectionId(),
            ClientGuid = request.ClientGuid,
            LineId = machine.LineId,
            MachineId = request.MachineId,
            PartId = request.PartId,
            RunId = run?.RunId,
            MoldCode = string.IsNullOrWhiteSpace(request.MoldCode) ? run?.MoldCode : request.MoldCode.Trim(),
            ShiftCode = shift.ShiftCode,
            ProductionDate = shift.ProductionDate,
            InspectedAt = request.InspectedAt.ToUniversalTime(),
            ReceivedAt = now,
            Source = actor.DeviceId is null ? "WEB" : "TABLET",
            ProductionType = productionType.ProductionType,
            InspectorUserId = actor.UserId,
            SessionId = actor.SessionId,
            DeviceId = actor.DeviceId,
            IsOfflineCaptured = request.IsOfflineCaptured,
            Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
        };

        foreach (var m in measurements)
        {
            inspection.Measurements.Add(new MeasurementRow
            {
                MeasurementId = db.NextMeasurementId(),
                InspectionId = inspection.InspectionId,
                CtqId = m.CtqId,
                SampleNo = (byte)m.SampleNo,
                CavityNo = (byte?)m.CavityNo,
                Value = ToDecimal18_6(m.Value),
                LslSnapshot = ctqs[m.CtqId].Lsl,
                UslSnapshot = ctqs[m.CtqId].Usl,
                OutOfSpecConfirmed = m.OutOfSpecConfirmed,
            });
        }

        foreach (var d in defects.Where(d => d.Qty > 0))
        {
            inspection.Defects.Add(new DefectEntryRow
            {
                DefectEntryId = db.NextDefectEntryId(),
                InspectionId = inspection.InspectionId,
                DefectCode = codes[d.DefectCode].DefectCode,
                Qty = d.Qty,
                CavityNo = (byte?)d.CavityNo,
                Reason = string.IsNullOrWhiteSpace(d.Reason) ? null : d.Reason.Trim(),
            });
        }

        db.AddInspection(inspection);
        return Task.FromResult(new InspectionSubmitResponse(inspection.InspectionId, request.ClientGuid, false, shift.ShiftCode, shift.ProductionDate, outOfSpec));
    }

    public Task<InspectionDto> GetAsync(Actor actor, long inspectionId, CancellationToken ct)
        => Task.FromResult(Get(actor, inspectionId));

    /// <summary>최근 입력 목록 (태블릿 "내 입력" 화면, 관리자는 설비별)</summary>
    public Task<IReadOnlyList<InspectionSummaryDto>> ListRecentAsync(Actor actor, int? machineId, bool mineOnly, int take, CancellationToken ct, DateOnly? productionDate = null)
    {
        take = Math.Clamp(take, 1, 200);
        if (!InPlant(actor.PlantCode))
            return Task.FromResult<IReadOnlyList<InspectionSummaryDto>>([]);

        // 검사 목록은 InspectedAt 오름차순: 뒤에서부터 훑고, take 개를 채운 뒤 시각이 더 이른 행이 나오면 멈춘다 (동시각 동률 보존)
        var picked = new List<(InspectionRow I, MachineRow M, PartRow P)>();
        for (var k = db.Inspections.Count - 1; k >= 0; k--)
        {
            var i = db.Inspections[k];
            if (picked.Count >= take && i.InspectedAt < picked[^1].I.InspectedAt)
                break;
            if ((machineId is { } mid && i.MachineId != mid)
                || (mineOnly && i.InspectorUserId != actor.UserId)
                || (productionDate is { } day && i.ProductionDate != day))
                continue;
            if (db.Machine(i.MachineId) is not { } m || db.Part(i.PartId) is not { } p)
                continue;
            picked.Add((i, m, p));
        }

        IReadOnlyList<InspectionSummaryDto> rows = picked
            .OrderByDescending(x => x.I.InspectedAt).ThenByDescending(x => x.I.InspectionId)
            .Take(take)
            .Select(x => new InspectionSummaryDto(x.I.InspectionId, x.M.MachineCode, x.P.PartNo, x.I.InspectedAt, x.I.ProductionType,
                x.I.Measurements.Count, x.I.Measurements.Count(m => m.IsOutOfSpec), x.I.Defects.Sum(d => d.Qty),
                x.I.IsVoided, x.I.Source, db.UserName(x.I.InspectorUserId)))
            .ToList();
        return Task.FromResult(rows);
    }

    /// <summary>무효 처리. 관리자는 언제나, 검사원은 본인 입력을 저장 후 일정 시간 안에만</summary>
    public Task VoidAsync(Actor actor, long inspectionId, VoidInspectionRequest request, CancellationToken ct)
    {
        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length < 3)
            throw new ApiException(400, ApiErrorCodes.ReasonRequired, "Enter a reason (at least 3 characters).");

        var row = FindInspection(actor, inspectionId) ?? throw ApiException.NotFound("Inspection");
        if (row.IsVoided)
            throw ApiException.Conflict("Inspection is already voided.");
        var now = clock.UtcNow;
        var isOwnRecent = row.InspectorUserId == actor.UserId && now - row.ReceivedAt <= options.SelfVoidWindow;
        if (!actor.IsManager && !isOwnRecent)
            throw ApiException.Forbidden("Only a QA manager can void this inspection.");

        // TR_Inspection_Update: UpdatedAt 이 바뀌어야 한다
        if (row.UpdatedAt == now)
            throw new ApiException(409, ApiErrorCodes.AuditRule, "spc.Inspection updates need UpdatedAt, UpdatedBy and ChangeReason (or VoidReason).");

        row.IsVoided = true;
        row.VoidReason = reason;
        row.UpdatedAt = now;
        row.UpdatedBy = actor.UserId;
        return Task.CompletedTask;
    }

    /// <summary>측정값 정정 (관리자). 데모에는 temporal 이력이 없어 원값은 남지 않는다</summary>
    public Task<MeasurementDto> CorrectMeasurementAsync(Actor actor, long inspectionId, long measurementId, CorrectMeasurementRequest request, CancellationToken ct)
    {
        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length < 3)
            throw new ApiException(400, ApiErrorCodes.ReasonRequired, "Enter a reason (at least 3 characters).");

        var inspection = FindInspection(actor, inspectionId);
        var measurement = inspection?.Measurements.FirstOrDefault(m => m.MeasurementId == measurementId);
        if (inspection is null || measurement is null)
            throw ApiException.NotFound("Measurement");
        if (inspection.IsVoided)
            throw ApiException.Conflict("Voided inspections cannot be corrected.");

        // TR_Measurement_Update: UpdatedAt 이 바뀌어야 한다
        var now = clock.UtcNow;
        var audit = MeasurementAudit.Of(measurement);
        if (audit?.UpdatedAt == now)
            throw new ApiException(409, ApiErrorCodes.AuditRule, "spc.Measurement updates need UpdatedAt, UpdatedBy and ChangeReason.");

        measurement.Value = ToDecimal18_6(request.Value);
        measurement.OutOfSpecConfirmed = true;
        MeasurementAudit.Set(measurement, now, actor.UserId, reason);

        var dto = Get(actor, inspectionId);
        return Task.FromResult(dto.Measurements.Single(m => m.MeasurementId == measurementId));
    }

    // ---------------------------------------------------------------- 내부

    private bool InPlant(string plantCode) => string.Equals(plantCode, db.Plant.PlantCode, StringComparison.OrdinalIgnoreCase);

    private InspectionRow? FindInspection(Actor actor, long inspectionId)
        => InPlant(actor.PlantCode) && db.InspectionById.TryGetValue(inspectionId, out var i) ? i : null;

    private InspectionDto Get(Actor actor, long inspectionId)
    {
        var h = FindInspection(actor, inspectionId);
        var machine = db.Machine(h?.MachineId);
        var part = db.Part(h?.PartId);
        if (h is null || machine is null || part is null)
            throw ApiException.NotFound("Inspection");

        var ms = h.Measurements
            .Select(x => (M: x, C: db.Ctq(x.CtqId)))
            .Where(x => x.C is not null)
            .OrderBy(x => x.C!.DisplayOrder).ThenBy(x => x.M.CavityNo).ThenBy(x => x.M.SampleNo)
            .Select(x => new MeasurementDto(x.M.MeasurementId, x.M.CtqId, x.C!.CtqCode, x.M.SampleNo, x.M.CavityNo, x.M.Value,
                x.M.LslSnapshot, x.M.UslSnapshot, x.M.IsOutOfSpec, x.M.OutOfSpecConfirmed, MeasurementAudit.Of(x.M)?.ChangeReason))
            .ToList();
        var ds = h.Defects.OrderBy(x => x.DefectEntryId)
            .Select(x => new DefectEntryDto(x.DefectEntryId, x.DefectCode, x.Qty, x.CavityNo, x.Reason))
            .ToList();

        return new InspectionDto(
            h.InspectionId, h.ClientGuid, h.MachineId, machine.MachineCode, h.PartId, part.PartNo, h.ShiftCode,
            h.ProductionDate, h.InspectedAt, h.Source, h.ProductionType,
            h.InspectorUserId, db.UserName(h.InspectorUserId), h.MoldCode, h.Note, h.IsVoided, h.VoidReason, ms, ds);
    }

    private InspectionSubmitResponse? FindByClientGuid(Guid clientGuid)
    {
        // UQ_Inspection_ClientGuid: 공장과 무관하게 전체에서 하나 (최근 입력일 가능성이 높아 뒤에서부터 찾는다)
        for (var k = db.Inspections.Count - 1; k >= 0; k--)
        {
            var i = db.Inspections[k];
            if (i.ClientGuid == clientGuid)
                return new InspectionSubmitResponse(i.InspectionId, clientGuid, false, i.ShiftCode, i.ProductionDate, i.Measurements.Count(m => m.IsOutOfSpec));
        }
        return null;
    }

    /// <summary>DECIMAL(18, 6) 컬럼에 넣을 때처럼 소수 6자리로 반올림</summary>
    private static decimal ToDecimal18_6(decimal v) => Math.Round(v, 6, MidpointRounding.AwayFromZero);
}

/// <summary>
/// spc.Measurement 의 UpdatedAt·UpdatedBy·ChangeReason (DemoDb.MeasurementRow 에 컬럼이 없어 따로 둔다).
/// 메모리에만 있고 스냅샷 저장·복원에는 포함되지 않는다.
/// </summary>
internal static class MeasurementAudit
{
    internal sealed record Entry(DateTimeOffset UpdatedAt, int UpdatedBy, string ChangeReason);

    private static readonly ConditionalWeakTable<MeasurementRow, Entry> Table = new();

    public static Entry? Of(MeasurementRow m) => Table.TryGetValue(m, out var e) ? e : null;

    public static void Set(MeasurementRow m, DateTimeOffset updatedAt, int updatedBy, string changeReason)
        => Table.AddOrUpdate(m, new Entry(updatedAt, updatedBy, changeReason));
}
