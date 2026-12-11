using Dapper;
using Microsoft.Data.SqlClient;
using SEau.Spc.Contracts;

namespace SEau.Spc.Infrastructure;

/// <summary>
/// 검사 저장·조회·무효·정정 (FR-TB-02~09, FR-AU-03).
/// 서버가 다시 확인하는 것: 설비·품번·CTQ 관계, 샘플 번호 범위, 규격 이탈 재확인, AA 사유, 입력 시각 범위.
/// DB 트리거가 마지막 방어선이고, 여기서는 사용자에게 보여 줄 메시지를 먼저 만든다.
/// </summary>
public sealed class InspectionService(SqlConnectionFactory db, PlantCalendar calendar, SpcOptions options, TimeProvider clock)
{
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(5);

    public async Task<InspectionSubmitResponse> SubmitAsync(Actor actor, InspectionSubmitRequest request, CancellationToken ct)
    {
        if (request.ClientGuid == Guid.Empty)
            throw ApiException.Validation(nameof(request.ClientGuid), "ClientGuid is required.");

        await using var conn = await db.OpenAsync(ct);

        // 1) 오프라인 재전송: 이미 저장된 ClientGuid 면 그대로 돌려준다
        if (await FindByClientGuidAsync(conn, request.ClientGuid, ct) is { } existing)
            return existing with { WasDuplicate = true };

        var measurements = request.Measurements ?? [];
        var defects = request.Defects ?? [];
        if (measurements.Count == 0 && defects.Count(d => d.Qty > 0) == 0)
            throw ApiException.Validation("Measurements", "Enter at least one measurement or defect.");

        var now = clock.GetUtcNow();
        if (request.InspectedAt > now + FutureTolerance)
            throw ApiException.Validation(nameof(request.InspectedAt), "Inspection time is in the future. Check the device clock.");
        if (request.InspectedAt < now - options.OfflineMaxAge)
            throw ApiException.Validation(nameof(request.InspectedAt), "Inspection is too old to upload. Contact a QA manager.");

        // 2) 기준정보 확인
        var machine = await conn.QuerySingleOrDefaultAsync<MachineRow>(new CommandDefinition(
            "SELECT MachineId, LineId, PlantCode FROM mst.Machine WHERE MachineId = @MachineId AND IsActive = 1",
            new { request.MachineId }, cancellationToken: ct));
        if (machine is null || machine.PlantCode != actor.PlantCode)
            throw ApiException.Validation(nameof(request.MachineId), "Unknown machine.");

        var partOk = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM mst.Part WHERE PartId = @PartId AND PlantCode = @plant AND IsActive = 1",
            new { request.PartId, plant = actor.PlantCode }, cancellationToken: ct));
        if (partOk == 0)
            throw ApiException.Validation(nameof(request.PartId), "Unknown part.");

        var typeOk = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM spc.ProductionTypeCode WHERE ProductionType = @ProductionType",
            new { request.ProductionType }, cancellationToken: ct));
        if (typeOk == 0)
            throw ApiException.Validation(nameof(request.ProductionType), "Unknown production type.");

        var ctqs = (await conn.QueryAsync<CtqRow>(new CommandDefinition(
            "SELECT CtqId, CtqCode, Lsl, Usl, SubgroupSize, PerCavity FROM mst.Ctq WHERE PartId = @PartId AND IsActive = 1",
            new { request.PartId }, cancellationToken: ct))).ToDictionary(c => c.CtqId);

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

        var codes = (await conn.QueryAsync<DefectCodeRow>(new CommandDefinition(
            "SELECT DefectCode, RequiresReason FROM mst.DefectCode WHERE PlantCode = @plant AND IsActive = 1",
            new { plant = actor.PlantCode }, cancellationToken: ct))).ToDictionary(c => c.DefectCode, StringComparer.OrdinalIgnoreCase);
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

        // 3) 교대·생산일자, 현재 생산 품번 이력
        var shift = await calendar.ResolveAsync(actor.PlantCode, request.InspectedAt, ct);
        var run = await conn.QuerySingleOrDefaultAsync<RunRow>(new CommandDefinition("""
            SELECT TOP (1) RunId, MoldCode FROM mst.MachinePartRun
            WHERE MachineId = @MachineId AND PartId = @PartId AND StartedAt <= @at AND (EndedAt IS NULL OR EndedAt > @at)
            ORDER BY StartedAt DESC
            """, new { request.MachineId, request.PartId, at = Db.Utc(request.InspectedAt) }, cancellationToken: ct));

        // 4) 저장 (한 트랜잭션)
        try
        {
            var id = await Db.InTransactionAsync(conn, async tx =>
            {
                var inspectionId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT spc.Inspection (ClientGuid, PlantCode, LineId, MachineId, PartId, RunId, MoldCode, ShiftCode, ProductionDate,
                                           InspectedAt, Source, ProductionType, InspectorUserId, SessionId, DeviceId, IsOfflineCaptured, Note)
                    OUTPUT inserted.InspectionId
                    VALUES (@ClientGuid, @plant, @lineId, @MachineId, @PartId, @runId, @mold, @shift, @productionDate,
                            @inspectedAt, @source, @ProductionType, @userId, @sessionId, @deviceId, @IsOfflineCaptured, @Note)
                    """, new
                {
                    request.ClientGuid,
                    plant = actor.PlantCode,
                    lineId = machine.LineId,
                    request.MachineId,
                    request.PartId,
                    runId = run?.RunId,
                    mold = string.IsNullOrWhiteSpace(request.MoldCode) ? run?.MoldCode : request.MoldCode.Trim(),
                    shift = shift.ShiftCode,
                    productionDate = shift.ProductionDate.ToDateTime(TimeOnly.MinValue),
                    inspectedAt = Db.Utc(request.InspectedAt),
                    source = actor.DeviceId is null ? "WEB" : "TABLET",
                    request.ProductionType,
                    userId = actor.UserId,
                    sessionId = actor.SessionId,
                    deviceId = actor.DeviceId,
                    request.IsOfflineCaptured,
                    Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
                }, tx, cancellationToken: ct));

                if (measurements.Count > 0)
                {
                    await conn.ExecuteAsync(new CommandDefinition("""
                        INSERT spc.Measurement (InspectionId, CtqId, SampleNo, CavityNo, Value, LslSnapshot, UslSnapshot, OutOfSpecConfirmed)
                        VALUES (@inspectionId, @CtqId, @SampleNo, @CavityNo, @Value, @Lsl, @Usl, @OutOfSpecConfirmed)
                        """, measurements.Select(m => new
                    {
                        inspectionId,
                        m.CtqId,
                        m.SampleNo,
                        m.CavityNo,
                        m.Value,
                        ctqs[m.CtqId].Lsl,
                        ctqs[m.CtqId].Usl,
                        m.OutOfSpecConfirmed,
                    }), tx, cancellationToken: ct));
                }

                var defectRows = defects.Where(d => d.Qty > 0).ToList();
                if (defectRows.Count > 0)
                {
                    await conn.ExecuteAsync(new CommandDefinition("""
                        INSERT spc.DefectEntry (InspectionId, PlantCode, DefectCode, Qty, CavityNo, Reason)
                        VALUES (@inspectionId, @plant, @code, @Qty, @CavityNo, @reason)
                        """, defectRows.Select(d => new
                    {
                        inspectionId,
                        plant = actor.PlantCode,
                        code = codes[d.DefectCode].DefectCode,
                        d.Qty,
                        d.CavityNo,
                        reason = string.IsNullOrWhiteSpace(d.Reason) ? null : d.Reason.Trim(),
                    }), tx, cancellationToken: ct));
                }
                return inspectionId;
            });

            return new InspectionSubmitResponse(id, request.ClientGuid, false, shift.ShiftCode, shift.ProductionDate, outOfSpec);
        }
        catch (SqlException ex) when (Db.IsUniqueViolation(ex) && ex.Message.Contains("UQ_Inspection_ClientGuid", StringComparison.Ordinal))
        {
            // 같은 ClientGuid 가 동시에 두 번 들어온 경우
            return (await FindByClientGuidAsync(conn, request.ClientGuid, ct))! with { WasDuplicate = true };
        }
    }

    public async Task<InspectionDto> GetAsync(Actor actor, long inspectionId, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var h = await conn.QuerySingleOrDefaultAsync<HeaderRow>(new CommandDefinition("""
            SELECT i.InspectionId, i.ClientGuid, i.MachineId, m.MachineCode, i.PartId, p.PartNo, i.ShiftCode, i.ProductionDate,
                   i.InspectedAt, i.Source, i.ProductionType, i.InspectorUserId, u.DisplayName AS InspectorName,
                   i.MoldCode, i.Note, i.IsVoided, i.VoidReason
            FROM spc.Inspection AS i
            JOIN mst.Machine AS m ON m.MachineId = i.MachineId
            JOIN mst.Part AS p ON p.PartId = i.PartId
            LEFT JOIN sec.AppUser AS u ON u.UserId = i.InspectorUserId
            WHERE i.InspectionId = @inspectionId AND i.PlantCode = @plant
            """, new { inspectionId, plant = actor.PlantCode }, cancellationToken: ct)) ?? throw ApiException.NotFound("Inspection");

        var ms = await conn.QueryAsync<MeasurementRow>(new CommandDefinition("""
            SELECT x.MeasurementId, x.CtqId, c.CtqCode, x.SampleNo, x.CavityNo, x.Value, x.LslSnapshot, x.UslSnapshot,
                   x.IsOutOfSpec, x.OutOfSpecConfirmed, x.ChangeReason
            FROM spc.Measurement AS x JOIN mst.Ctq AS c ON c.CtqId = x.CtqId
            WHERE x.InspectionId = @inspectionId
            ORDER BY c.DisplayOrder, x.CavityNo, x.SampleNo
            """, new { inspectionId }, cancellationToken: ct));
        var ds = await conn.QueryAsync<DefectEntryRow>(new CommandDefinition(
            "SELECT DefectEntryId, DefectCode, Qty, CavityNo, Reason FROM spc.DefectEntry WHERE InspectionId = @inspectionId ORDER BY DefectEntryId",
            new { inspectionId }, cancellationToken: ct));

        return new InspectionDto(
            h.InspectionId, h.ClientGuid, h.MachineId, h.MachineCode, h.PartId, h.PartNo, h.ShiftCode,
            DateOnly.FromDateTime(h.ProductionDate), Db.FromUtc(h.InspectedAt), h.Source, h.ProductionType,
            h.InspectorUserId, h.InspectorName, h.MoldCode, h.Note, h.IsVoided, h.VoidReason,
            ms.Select(x => new MeasurementDto(x.MeasurementId, x.CtqId, x.CtqCode, x.SampleNo, x.CavityNo, x.Value,
                x.LslSnapshot, x.UslSnapshot, x.IsOutOfSpec, x.OutOfSpecConfirmed, x.ChangeReason)).ToList(),
            ds.Select(x => new DefectEntryDto(x.DefectEntryId, x.DefectCode, x.Qty, x.CavityNo, x.Reason)).ToList());
    }

    /// <summary>최근 입력 목록 (태블릿 "내 입력" 화면, 관리자는 설비별)</summary>
    public async Task<IReadOnlyList<InspectionSummaryDto>> ListRecentAsync(Actor actor, int? machineId, bool mineOnly, int take, CancellationToken ct, DateOnly? productionDate = null)
    {
        take = Math.Clamp(take, 1, 200);
        await using var conn = await db.OpenAsync(ct);
        var rows = await conn.QueryAsync<SummaryRow>(new CommandDefinition("""
            SELECT TOP (@take) i.InspectionId, m.MachineCode, p.PartNo, i.InspectedAt, i.ProductionType, i.IsVoided, i.Source, u.DisplayName AS InspectorName,
                   (SELECT COUNT(*) FROM spc.Measurement x WHERE x.InspectionId = i.InspectionId) AS MeasurementCount,
                   (SELECT COUNT(*) FROM spc.Measurement x WHERE x.InspectionId = i.InspectionId AND x.IsOutOfSpec = 1) AS OutOfSpecCount,
                   (SELECT ISNULL(SUM(d.Qty), 0) FROM spc.DefectEntry d WHERE d.InspectionId = i.InspectionId) AS DefectQty
            FROM spc.Inspection AS i
            JOIN mst.Machine AS m ON m.MachineId = i.MachineId
            JOIN mst.Part AS p ON p.PartId = i.PartId
            LEFT JOIN sec.AppUser AS u ON u.UserId = i.InspectorUserId
            WHERE i.PlantCode = @plant
              AND (@machineId IS NULL OR i.MachineId = @machineId)
              AND (@mine = 0 OR i.InspectorUserId = @userId)
              AND (@day IS NULL OR i.ProductionDate = @day)
            ORDER BY i.InspectedAt DESC, i.InspectionId DESC
            """, new { take, plant = actor.PlantCode, machineId, mine = mineOnly, userId = actor.UserId, day = productionDate?.ToDateTime(TimeOnly.MinValue) }, cancellationToken: ct));
        return rows.Select(r => new InspectionSummaryDto(r.InspectionId, r.MachineCode, r.PartNo, Db.FromUtc(r.InspectedAt),
            r.ProductionType, r.MeasurementCount, r.OutOfSpecCount, r.DefectQty, r.IsVoided, r.Source, r.InspectorName)).ToList();
    }

    /// <summary>무효 처리. 관리자는 언제나, 검사원은 본인 입력을 저장 후 일정 시간 안에만</summary>
    public async Task VoidAsync(Actor actor, long inspectionId, VoidInspectionRequest request, CancellationToken ct)
    {
        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length < 3)
            throw new ApiException(400, ApiErrorCodes.ReasonRequired, "Enter a reason (at least 3 characters).");

        await using var conn = await db.OpenAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<VoidCheckRow>(new CommandDefinition(
            "SELECT InspectorUserId, ReceivedAt, IsVoided FROM spc.Inspection WHERE InspectionId = @inspectionId AND PlantCode = @plant",
            new { inspectionId, plant = actor.PlantCode }, cancellationToken: ct)) ?? throw ApiException.NotFound("Inspection");
        if (row.IsVoided)
            throw ApiException.Conflict("Inspection is already voided.");
        var isOwnRecent = row.InspectorUserId == actor.UserId && clock.GetUtcNow() - Db.FromUtc(row.ReceivedAt) <= options.SelfVoidWindow;
        if (!actor.IsManager && !isOwnRecent)
            throw ApiException.Forbidden("Only a QA manager can void this inspection.");

        await ExecuteAuditedAsync(() => conn.ExecuteAsync(new CommandDefinition("""
            UPDATE spc.Inspection
            SET IsVoided = 1, VoidReason = @reason, UpdatedAt = @now, UpdatedBy = @userId
            WHERE InspectionId = @inspectionId
            """, new { inspectionId, reason, userId = actor.UserId, now = Db.Utc(clock.GetUtcNow()) }, cancellationToken: ct)));
    }

    /// <summary>측정값 정정 (관리자). 원값은 temporal 이력에 남는다</summary>
    public async Task<MeasurementDto> CorrectMeasurementAsync(Actor actor, long inspectionId, long measurementId, CorrectMeasurementRequest request, CancellationToken ct)
    {
        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length < 3)
            throw new ApiException(400, ApiErrorCodes.ReasonRequired, "Enter a reason (at least 3 characters).");

        await using var conn = await db.OpenAsync(ct);
        var voided = await conn.ExecuteScalarAsync<bool?>(new CommandDefinition("""
            SELECT i.IsVoided FROM spc.Inspection AS i
            JOIN spc.Measurement AS m ON m.InspectionId = i.InspectionId
            WHERE i.InspectionId = @inspectionId AND m.MeasurementId = @measurementId AND i.PlantCode = @plant
            """, new { inspectionId, measurementId, plant = actor.PlantCode }, cancellationToken: ct));
        if (voided is null)
            throw ApiException.NotFound("Measurement");
        if (voided.Value)
            throw ApiException.Conflict("Voided inspections cannot be corrected.");

        await ExecuteAuditedAsync(() => conn.ExecuteAsync(new CommandDefinition("""
            UPDATE spc.Measurement
            SET Value = @value, UpdatedAt = @now, UpdatedBy = @userId, ChangeReason = @reason, OutOfSpecConfirmed = 1
            WHERE MeasurementId = @measurementId
            """, new { measurementId, value = request.Value, reason, userId = actor.UserId, now = Db.Utc(clock.GetUtcNow()) }, cancellationToken: ct)));

        var dto = await GetAsync(actor, inspectionId, ct);
        return dto.Measurements.Single(m => m.MeasurementId == measurementId);
    }

    private static async Task ExecuteAuditedAsync(Func<Task<int>> action)
    {
        try { await action(); }
        catch (SqlException ex) when (Db.IsAuditRule(ex))
        {
            throw new ApiException(409, ApiErrorCodes.AuditRule, ex.Message);
        }
    }

    private static async Task<InspectionSubmitResponse?> FindByClientGuidAsync(SqlConnection conn, Guid clientGuid, CancellationToken ct)
    {
        var row = await conn.QuerySingleOrDefaultAsync<ExistingRow>(new CommandDefinition("""
            SELECT i.InspectionId, i.ShiftCode, i.ProductionDate,
                   (SELECT COUNT(*) FROM spc.Measurement x WHERE x.InspectionId = i.InspectionId AND x.IsOutOfSpec = 1) AS OutOfSpecCount
            FROM spc.Inspection AS i WHERE i.ClientGuid = @clientGuid
            """, new { clientGuid }, cancellationToken: ct));
        return row is null
            ? null
            : new InspectionSubmitResponse(row.InspectionId, clientGuid, false, row.ShiftCode, DateOnly.FromDateTime(row.ProductionDate), row.OutOfSpecCount);
    }

    private sealed class MachineRow { public int MachineId { get; set; } public int LineId { get; set; } public string PlantCode { get; set; } = ""; }
    private sealed class RunRow { public long RunId { get; set; } public string? MoldCode { get; set; } }
    private sealed class DefectCodeRow { public string DefectCode { get; set; } = ""; public bool RequiresReason { get; set; } }
    private sealed class VoidCheckRow { public int? InspectorUserId { get; set; } public DateTime ReceivedAt { get; set; } public bool IsVoided { get; set; } }
    private sealed class ExistingRow { public long InspectionId { get; set; } public string ShiftCode { get; set; } = ""; public DateTime ProductionDate { get; set; } public int OutOfSpecCount { get; set; } }

    private sealed class CtqRow
    {
        public int CtqId { get; set; }
        public string CtqCode { get; set; } = "";
        public decimal? Lsl { get; set; }
        public decimal? Usl { get; set; }
        public byte SubgroupSize { get; set; }
        public bool PerCavity { get; set; }
    }

    private sealed class HeaderRow
    {
        public long InspectionId { get; set; }
        public Guid ClientGuid { get; set; }
        public int MachineId { get; set; }
        public string MachineCode { get; set; } = "";
        public int PartId { get; set; }
        public string PartNo { get; set; } = "";
        public string ShiftCode { get; set; } = "";
        public DateTime ProductionDate { get; set; }
        public DateTime InspectedAt { get; set; }
        public string Source { get; set; } = "";
        public string ProductionType { get; set; } = "";
        public int? InspectorUserId { get; set; }
        public string? InspectorName { get; set; }
        public string? MoldCode { get; set; }
        public string? Note { get; set; }
        public bool IsVoided { get; set; }
        public string? VoidReason { get; set; }
    }

    private sealed class MeasurementRow
    {
        public long MeasurementId { get; set; }
        public int CtqId { get; set; }
        public string CtqCode { get; set; } = "";
        public byte SampleNo { get; set; }
        public byte? CavityNo { get; set; }
        public decimal Value { get; set; }
        public decimal? LslSnapshot { get; set; }
        public decimal? UslSnapshot { get; set; }
        public bool IsOutOfSpec { get; set; }
        public bool OutOfSpecConfirmed { get; set; }
        public string? ChangeReason { get; set; }
    }

    private sealed class DefectEntryRow
    {
        public long DefectEntryId { get; set; }
        public string DefectCode { get; set; } = "";
        public int Qty { get; set; }
        public byte? CavityNo { get; set; }
        public string? Reason { get; set; }
    }

    private sealed class SummaryRow
    {
        public long InspectionId { get; set; }
        public string MachineCode { get; set; } = "";
        public string PartNo { get; set; } = "";
        public DateTime InspectedAt { get; set; }
        public string ProductionType { get; set; } = "";
        public bool IsVoided { get; set; }
        public int MeasurementCount { get; set; }
        public int OutOfSpecCount { get; set; }
        public int DefectQty { get; set; }
        public string Source { get; set; } = "";
        public string? InspectorName { get; set; }
    }
}
