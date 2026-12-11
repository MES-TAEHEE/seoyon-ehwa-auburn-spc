using Dapper;
using SEau.Spc.Contracts;
using SEau.Spc.Engine;

namespace SEau.Spc.Infrastructure;

/// <summary>
/// 관리한계 산출·승인, 관리도·공정능력 조회 (FR-MD-03, FR-SPC-01~03, W-03·W-04)
/// 관리한계 흐름: AUTO 산출 또는 MANUAL 입력 → DRAFT → 품질팀 승인(APPROVED, 이전 한계는 RETIRED)
/// </summary>
public sealed class SpcService(SqlConnectionFactory db, TimeProvider clock)
{
    private const int MaxChartPoints = 500;

    public async Task<ControlLimitDto> CalculateDraftAsync(Actor actor, CalculateLimitRequest request, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var ctq = await SpcData.LoadCtqAsync(conn, actor.PlantCode, request.CtqId, ct);
        var minimum = (int)(await SpcData.ThresholdAsync(conn, actor.PlantCode, "MIN_SUBGROUPS_LIMIT", null, request.MachineId, ctq.PartId, ct) ?? 25);
        var want = Math.Clamp(request.Subgroups ?? minimum, 2, 200);

        var stream = await SpcData.LoadSubgroupsAsync(conn, ctq.Ctq.CtqId, request.MachineId, request.CavityNo, null, request.UpTo, want, ct);
        var usable = ctq.ChartType == ChartType.IMR ? stream : stream.Where(s => s.Subgroup.Count == ctq.Ctq.SubgroupSize).ToList();
        if (usable.Count < Math.Min(want, minimum))
            throw ApiException.Conflict($"Need {Math.Min(want, minimum)} complete mass-production subgroups; only {usable.Count} available.");

        var limits = ControlLimitCalculator.Calculate(ctq.ChartType, ctq.Ctq.SubgroupSize, usable.Select(s => s.Subgroup).ToList());
        var id = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
            INSERT spc.ControlLimit (PlantCode, PartId, CtqId, MachineId, CavityNo, ChartType, SubgroupSize, CenterX, UclX, LclX,
                                     CenterDispersion, UclDispersion, LclDispersion, SigmaWithin, Method, BasisFrom, BasisTo, BasisSubgroups,
                                     EffectiveFrom, Status, CreatedBy, Note)
            OUTPUT inserted.ControlLimitId
            VALUES (@plant, @partId, @ctqId, @machineId, @cavityNo, @chartType, @n, @cx, @ux, @lx, @cd, @ud, @ld, @sigma, 'AUTO',
                    @basisFrom, @basisTo, @basisCount, @now, 'DRAFT', @userId, @note)
            """, new
        {
            plant = actor.PlantCode,
            partId = ctq.PartId,
            ctqId = ctq.Ctq.CtqId,
            machineId = request.MachineId,
            cavityNo = request.CavityNo,
            chartType = ctq.Ctq.ChartType,
            n = ctq.Ctq.SubgroupSize,
            cx = SpcData.Dec(limits.CenterX),
            ux = SpcData.Dec(limits.UclX),
            lx = SpcData.Dec(limits.LclX),
            cd = SpcData.Dec(limits.CenterDispersion),
            ud = SpcData.Dec(limits.UclDispersion),
            ld = SpcData.Dec(limits.LclDispersion),
            sigma = SpcData.Dec(limits.SigmaWithin),
            basisFrom = Db.Utc(usable[0].InspectedAt),
            basisTo = Db.Utc(usable[^1].InspectedAt),
            basisCount = limits.SubgroupsUsed,
            now = Db.Utc(clock.GetUtcNow()),
            userId = actor.UserId,
            note = $"Auto: {limits.SubgroupsUsed} subgroups",
        }, cancellationToken: ct));
        return (await SpcData.LoadLimitAsync(conn, id, ct))!;
    }

    public async Task<ControlLimitDto> CreateManualDraftAsync(Actor actor, ManualLimitRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Note))
            throw new ApiException(400, ApiErrorCodes.ReasonRequired, "Enter the basis for manual limits (e.g. customer PPAP).");
        if (!(request.LclX <= request.CenterX && request.CenterX <= request.UclX)
            || !(0 <= request.LclDispersion && request.LclDispersion <= request.CenterDispersion && request.CenterDispersion <= request.UclDispersion))
            throw ApiException.Validation("Limits", "Limits must satisfy LCL ≤ CL ≤ UCL (dispersion LCL ≥ 0).");

        await using var conn = await db.OpenAsync(ct);
        var ctq = await SpcData.LoadCtqAsync(conn, actor.PlantCode, request.CtqId, ct);
        var id = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
            INSERT spc.ControlLimit (PlantCode, PartId, CtqId, MachineId, CavityNo, ChartType, SubgroupSize, CenterX, UclX, LclX,
                                     CenterDispersion, UclDispersion, LclDispersion, SigmaWithin, Method, EffectiveFrom, Status, CreatedBy, Note)
            OUTPUT inserted.ControlLimitId
            VALUES (@plant, @partId, @CtqId, @MachineId, @CavityNo, @chartType, @n, @CenterX, @UclX, @LclX,
                    @CenterDispersion, @UclDispersion, @LclDispersion, @SigmaWithin, 'MANUAL', @now, 'DRAFT', @userId, @Note)
            """, new
        {
            plant = actor.PlantCode,
            partId = ctq.PartId,
            request.CtqId,
            request.MachineId,
            request.CavityNo,
            chartType = ctq.Ctq.ChartType,
            n = ctq.Ctq.SubgroupSize,
            request.CenterX,
            request.UclX,
            request.LclX,
            request.CenterDispersion,
            request.UclDispersion,
            request.LclDispersion,
            request.SigmaWithin,
            now = Db.Utc(clock.GetUtcNow()),
            userId = actor.UserId,
            Note = request.Note.Trim(),
        }, cancellationToken: ct));
        return (await SpcData.LoadLimitAsync(conn, id, ct))!;
    }

    /// <summary>승인: 같은 스트림의 현재 한계를 종료(RETIRED)하고 이 한계를 적용</summary>
    public async Task<ControlLimitDto> ApproveAsync(Actor actor, int controlLimitId, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var draft = await SpcData.LoadLimitAsync(conn, controlLimitId, ct) ?? throw ApiException.NotFound("Control limit");
        if (draft.Status != "DRAFT")
            throw ApiException.Conflict("Only draft limits can be approved.");
        var plantOk = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM spc.ControlLimit WHERE ControlLimitId = @controlLimitId AND PlantCode = @plant",
            new { controlLimitId, plant = actor.PlantCode }, cancellationToken: ct));
        if (plantOk == 0)
            throw ApiException.NotFound("Control limit");

        var now = Db.Utc(clock.GetUtcNow());
        await Db.InTransactionAsync(conn, async tx =>
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE spc.ControlLimit SET Status = 'RETIRED', EffectiveTo = @now
                WHERE CtqId = @CtqId AND Status = 'APPROVED' AND EffectiveTo IS NULL
                  AND ((MachineId IS NULL AND @MachineId IS NULL) OR MachineId = @MachineId)
                  AND ((CavityNo IS NULL AND @CavityNo IS NULL) OR CavityNo = @CavityNo)
                """, new { draft.CtqId, draft.MachineId, draft.CavityNo, now }, tx, cancellationToken: ct));
            return await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE spc.ControlLimit SET Status = 'APPROVED', ApprovedBy = @userId, ApprovedAt = @now, EffectiveFrom = @now
                WHERE ControlLimitId = @controlLimitId
                """, new { controlLimitId, userId = actor.UserId, now }, tx, cancellationToken: ct));
        });
        return (await SpcData.LoadLimitAsync(conn, controlLimitId, ct))!;
    }

    public async Task<IReadOnlyList<ControlLimitDto>> ListLimitsAsync(Actor actor, int ctqId, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await SpcData.LoadCtqAsync(conn, actor.PlantCode, ctqId, ct);
        return await SpcData.LoadLimitsAsync(conn, ctqId, ct);
    }

    /// <summary>관리도 데이터. 기간 미지정 시 최근 7일. 4M 이벤트 마커 포함 (FR-SPC-06)</summary>
    public async Task<ChartResponse> GetChartAsync(Actor actor, int ctqId, int? machineId, int? cavityNo, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        var end = to ?? clock.GetUtcNow();
        var start = from ?? end.AddDays(-7);
        await using var conn = await db.OpenAsync(ct);
        var ctq = await SpcData.LoadCtqAsync(conn, actor.PlantCode, ctqId, ct);
        var stream = await SpcData.LoadSubgroupsAsync(conn, ctqId, machineId, cavityNo, start, end, null, ct);
        if (stream.Count > MaxChartPoints)
            stream = stream.Skip(stream.Count - MaxChartPoints).ToList();

        var limit = await SpcData.LoadCurrentLimitAsync(conn, ctqId, machineId, cavityNo, ct);
        var runRules = await conn.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT IsEnabled FROM alm.AlarmRule WHERE RuleCode = @code", new { code = AlarmRules.RunRule }, cancellationToken: ct));
        var (points, violations) = SpcData.Evaluate(ctq.ChartType, stream, limit?.ToEngine(), runRules);

        var events = (await conn.QueryAsync<EventRow>(new CommandDefinition("""
            SELECT EventId, OccurredAt, Category, EventType, Description FROM spc.Event4M
            WHERE (@machineId IS NULL OR MachineId = @machineId) AND (PartId IS NULL OR PartId = @partId)
              AND OccurredAt BETWEEN @start AND @end
            ORDER BY OccurredAt
            """, new { machineId, partId = ctq.PartId, start = Db.Utc(start), end = Db.Utc(end) }, cancellationToken: ct)))
            .Select(e => new Event4MDto(e.EventId, Db.FromUtc(e.OccurredAt), e.Category, e.EventType, e.Description)).ToList();

        var dtoPoints = stream.Select((s, i) => new ChartPointDto(
            s.InspectionId, s.InspectedAt, s.ProductionDate, s.ShiftCode, s.Subgroup.Count,
            SpcData.Dec(points[i].X), SpcData.Dec(points[i].Dispersion), s.AnyOutOfSpec,
            violations[i].Split().Select(v => v.ToString()).ToList())).ToList();

        return new ChartResponse(ctq.Ctq, ctq.PartNo, machineId, cavityNo, limit, dtoPoints, events);
    }

    /// <summary>공정능력. σw 는 승인된 관리한계가 있으면 그 값, 없으면 기간 데이터로 추정</summary>
    public async Task<CapabilityResponse> GetCapabilityAsync(Actor actor, int ctqId, int? machineId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        var end = to ?? clock.GetUtcNow();
        var start = from ?? end.AddDays(-30);
        await using var conn = await db.OpenAsync(ct);
        var ctq = await SpcData.LoadCtqAsync(conn, actor.PlantCode, ctqId, ct);
        return await CapabilityAsync(conn, ctq, machineId, start, end, ct);
    }

    internal static async Task<CapabilityResponse> CapabilityAsync(Microsoft.Data.SqlClient.SqlConnection conn, SpcData.CtqInfo ctq, int? machineId,
        DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var stream = await SpcData.LoadSubgroupsAsync(conn, ctq.Ctq.CtqId, machineId, null, start, end, null, ct);
        var subgroups = stream.Select(s => s.Subgroup).ToList();
        var limit = await SpcData.LoadCurrentLimitAsync(conn, ctq.Ctq.CtqId, machineId, null, ct);

        double? sigmaWithin = limit?.SigmaWithin is > 0 ? (double)limit.SigmaWithin.Value : null;
        var source = "CONTROL_LIMIT";
        if (sigmaWithin is null)
        {
            sigmaWithin = CapabilityCalculator.EstimateSigmaWithin(ctq.ChartType, ctq.Ctq.SubgroupSize, subgroups);
            source = sigmaWithin is null ? "NONE" : "ESTIMATED";
        }

        var lineId = machineId is null ? null : await conn.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT LineId FROM mst.Machine WHERE MachineId = @machineId", new { machineId }, cancellationToken: ct));
        var target = await SpcData.ThresholdAsync(conn, ctq.PlantCode, "CPK_TARGET", lineId, machineId, ctq.PartId, ct) ?? 1.00m;
        var warn = await SpcData.ThresholdAsync(conn, ctq.PlantCode, "CPK_WARN", lineId, machineId, ctq.PartId, ct) ?? target;

        var c = CapabilityCalculator.Calculate(subgroups, (double?)ctq.Ctq.Lsl, (double?)ctq.Ctq.Usl, sigmaWithin);
        var status = CapabilityCalculator.Classify(c.Cpk, (double)target, (double)warn);
        var histogram = CapabilityCalculator.Histogram(subgroups.SelectMany(s => s.Values).ToList())
            .Select(b => new HistogramBinDto(SpcData.Dec(b.From), SpcData.Dec(b.To), b.Count)).ToList();

        return new CapabilityResponse(ctq.Ctq.CtqId, machineId, start, end, c.SampleCount, c.SubgroupCount,
            c.SampleCount == 0 ? null : SpcData.Dec(c.Mean), SpcData.Dec(c.SigmaWithin), SpcData.Dec(c.SigmaOverall),
            SpcData.Dec(c.Cp), SpcData.Dec(c.Cpk), SpcData.Dec(c.Pp), SpcData.Dec(c.Ppk), ctq.Ctq.Lsl, ctq.Ctq.Usl,
            target, warn, status.ToString().ToUpperInvariant(), source, histogram, ctq.Ctq);
    }

    private sealed class EventRow
    {
        public long EventId { get; set; }
        public DateTime OccurredAt { get; set; }
        public string Category { get; set; } = "";
        public string EventType { get; set; } = "";
        public string? Description { get; set; }
    }
}
