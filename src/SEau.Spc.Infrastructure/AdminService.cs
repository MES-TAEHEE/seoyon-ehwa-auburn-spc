using System.Net.Mail;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;
using SEau.Spc.Contracts;

namespace SEau.Spc.Infrastructure;

/// <summary>
/// 기준정보 관리 (W-08 설비·품번·생산 품번, W-09 CTQ·임계값, W-10 부적합 코드, W-11 사용자·수신자 그룹·기기).
/// 변경 이력은 temporal 테이블이 남기고, 여기서는 UpdatedBy 만 채운다 (FR-AU-02).
/// 삭제는 없다: 비활성(IsActive = 0)으로 바꾸면 태블릿 목록에서 빠지고 과거 데이터는 그대로 남는다.
/// </summary>
public sealed partial class AdminService(SqlConnectionFactory db, PlantCalendar calendar, TimeProvider clock)
{
    private static readonly HashSet<string> CtqTypes = ["WEIGHT", "DIMENSION", "OTHER"];
    private static readonly HashSet<string> ChartTypes = ["XBAR_R", "XBAR_S", "I_MR"];
    private static readonly HashSet<string> DataSources = ["TABLET", "MES", "BOTH"];
    private static readonly HashSet<string> Languages = ["en", "ko", "es"];

    // ================================================================ W-08 설비

    public async Task<IReadOnlyList<MachineAdminDto>> ListMachinesAsync(Actor actor, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var today = (await calendar.ResolveAsync(actor.PlantCode, clock.GetUtcNow(), ct)).ProductionDate;
        var rows = await conn.QueryAsync<MachineRow>(new CommandDefinition("""
            SELECT m.MachineId, m.LineId, l.LineCode, m.MachineCode, m.MachineName, m.QrCode, m.Tonnage, m.ExternalCode,
                   m.DisplayOrder, m.IsSpcTarget, m.IsActive,
                   (SELECT MAX(i.InspectedAt) FROM spc.Inspection AS i WHERE i.MachineId = m.MachineId AND i.IsVoided = 0) AS LastInspectionAt,
                   (SELECT COUNT(*) FROM spc.Inspection AS i WHERE i.MachineId = m.MachineId AND i.IsVoided = 0 AND i.ProductionDate = @today
                      AND i.PlantCode = m.PlantCode) AS InspectionsToday
            FROM mst.Machine AS m JOIN mst.Line AS l ON l.LineId = m.LineId
            WHERE m.PlantCode = @plant
            ORDER BY l.DisplayOrder, m.DisplayOrder, m.MachineCode
            """, new { plant = actor.PlantCode, today = today.ToDateTime(TimeOnly.MinValue) }, cancellationToken: ct));
        var runs = (await LoadRunsAsync(conn, actor.PlantCode, null, openOnly: true, ct)).ToLookup(r => r.MachineId);
        return rows.Select(r => new MachineAdminDto(r.MachineId, r.LineId, r.LineCode, r.MachineCode, r.MachineName, r.QrCode, r.Tonnage,
            r.ExternalCode, r.DisplayOrder, r.IsSpcTarget, r.IsActive, runs[r.MachineId].ToList(), Db.FromUtc(r.LastInspectionAt), r.InspectionsToday)).ToList();
    }

    public async Task<int> SaveMachineAsync(Actor actor, MachineSaveRequest r, CancellationToken ct)
    {
        var code = Required(r.MachineCode, nameof(r.MachineCode), 30).ToUpperInvariant();
        var name = Required(r.MachineName, nameof(r.MachineName), 100);
        if (!CodePattern().IsMatch(code))
            throw ApiException.Validation(nameof(r.MachineCode), "Machine code may use letters, digits and '-' only.");
        if (r.Tonnage is < 1 or > 10000)
            throw ApiException.Validation(nameof(r.Tonnage), "Tonnage must be between 1 and 10000.");

        await using var conn = await db.OpenAsync(ct);
        await EnsureLineAsync(conn, actor.PlantCode, r.LineId, ct);
        var p = new { plant = actor.PlantCode, r.MachineId, r.LineId, code, name, r.Tonnage, ext = Optional(r.ExternalCode, 50), r.DisplayOrder, r.IsSpcTarget, r.IsActive, user = actor.UserId };
        return await UniqueAsync(async () =>
        {
            if (r.MachineId is null)
                return await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
                    INSERT mst.Machine (PlantCode, LineId, MachineCode, MachineName, QrCode, Tonnage, ExternalCode, DisplayOrder, IsSpcTarget, IsActive, UpdatedBy)
                    OUTPUT INSERTED.MachineId
                    VALUES (@plant, @LineId, @code, @name, 'SEAU:M:' + @code, @Tonnage, @ext, @DisplayOrder, @IsSpcTarget, @IsActive, @user);
                    """, p, cancellationToken: ct));
            // QR 은 이미 설비에 붙어 있으므로 코드가 바뀌어도 유지한다
            var n = await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE mst.Machine SET LineId = @LineId, MachineCode = @code, MachineName = @name, Tonnage = @Tonnage, ExternalCode = @ext,
                       DisplayOrder = @DisplayOrder, IsSpcTarget = @IsSpcTarget, IsActive = @IsActive, UpdatedBy = @user
                WHERE MachineId = @MachineId AND PlantCode = @plant
                """, p, cancellationToken: ct));
            return n == 0 ? throw ApiException.NotFound("Machine") : r.MachineId.Value;
        }, "A machine with this code or MES code already exists.");
    }

    // ================================================================ W-08 품번

    public async Task<IReadOnlyList<PartAdminDto>> ListPartsAsync(Actor actor, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var rows = await conn.QueryAsync<PartRow>(new CommandDefinition("""
            SELECT p.PartId, p.PartNo, p.PartName, p.CustomerCode, p.CarModel, p.ExternalCode, p.IsSpcTarget, p.IsActive,
                   (SELECT COUNT(*) FROM mst.Ctq AS c WHERE c.PartId = p.PartId AND c.IsActive = 1) AS CtqCount,
                   (SELECT STRING_AGG(m.MachineCode, ',') WITHIN GROUP (ORDER BY m.MachineCode)
                      FROM mst.MachinePartRun AS r JOIN mst.Machine AS m ON m.MachineId = r.MachineId
                     WHERE r.PartId = p.PartId AND r.EndedAt IS NULL) AS RunningOn
            FROM mst.Part AS p
            WHERE p.PlantCode = @plant
            ORDER BY p.IsActive DESC, p.IsSpcTarget DESC, p.CustomerCode, p.PartNo
            """, new { plant = actor.PlantCode }, cancellationToken: ct));
        return rows.Select(r => new PartAdminDto(r.PartId, r.PartNo, r.PartName, r.CustomerCode, r.CarModel, r.ExternalCode, r.IsSpcTarget, r.IsActive,
            r.CtqCount, string.IsNullOrEmpty(r.RunningOn) ? [] : r.RunningOn.Split(','))).ToList();
    }

    public async Task<int> SavePartAsync(Actor actor, PartSaveRequest r, CancellationToken ct)
    {
        var partNo = Required(r.PartNo, nameof(r.PartNo), 40).ToUpperInvariant();
        var name = Required(r.PartName, nameof(r.PartName), 200);
        await using var conn = await db.OpenAsync(ct);
        var p = new
        {
            plant = actor.PlantCode, r.PartId, partNo, name, customer = Optional(r.CustomerCode, 20)?.ToUpperInvariant(), car = Optional(r.CarModel, 50),
            ext = Optional(r.ExternalCode, 50), r.IsSpcTarget, r.IsActive, user = actor.UserId,
        };
        return await UniqueAsync(async () =>
        {
            if (r.PartId is null)
                return await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
                    INSERT mst.Part (PlantCode, PartNo, PartName, CustomerCode, CarModel, ExternalCode, IsSpcTarget, IsActive, UpdatedBy)
                    OUTPUT INSERTED.PartId
                    VALUES (@plant, @partNo, @name, @customer, @car, @ext, @IsSpcTarget, @IsActive, @user);
                    """, p, cancellationToken: ct));
            var n = await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE mst.Part SET PartNo = @partNo, PartName = @name, CustomerCode = @customer, CarModel = @car, ExternalCode = @ext,
                       IsSpcTarget = @IsSpcTarget, IsActive = @IsActive, UpdatedBy = @user
                WHERE PartId = @PartId AND PlantCode = @plant
                """, p, cancellationToken: ct));
            return n == 0 ? throw ApiException.NotFound("Part") : r.PartId.Value;
        }, "A part with this number already exists.");
    }

    // ================================================================ W-08 생산 품번 (설비 ↔ 품번)

    public async Task<IReadOnlyList<RunAdminDto>> ListRunsAsync(Actor actor, int machineId, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        return await LoadRunsAsync(conn, actor.PlantCode, machineId, openOnly: false, ct);
    }

    /// <summary>수동 지정 (MES 작업지시가 안 들어올 때). 금형 교체면 기존 품번을 같이 종료한다</summary>
    public async Task<long> StartRunAsync(Actor actor, StartRunRequest r, CancellationToken ct)
    {
        if (r.CavityCount is < 1 or > 64)
            throw ApiException.Validation(nameof(r.CavityCount), "Cavities must be between 1 and 64.");
        await using var conn = await db.OpenAsync(ct);
        var ok = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT CASE WHEN EXISTS (SELECT 1 FROM mst.Machine WHERE MachineId = @MachineId AND PlantCode = @plant AND IsActive = 1)
                         AND EXISTS (SELECT 1 FROM mst.Part WHERE PartId = @PartId AND PlantCode = @plant AND IsActive = 1) THEN 1 ELSE 0 END
            """, new { r.MachineId, r.PartId, plant = actor.PlantCode }, cancellationToken: ct));
        if (ok == 0)
            throw ApiException.Validation(nameof(r.PartId), "Pick an active machine and an active part.");

        var now = Db.Utc(clock.GetUtcNow());
        return await Db.InTransactionAsync(conn, async tx =>
        {
            if (r.EndOthers)
                await conn.ExecuteAsync(new CommandDefinition(
                    "UPDATE mst.MachinePartRun SET EndedAt = @now WHERE MachineId = @MachineId AND EndedAt IS NULL AND StartedAt < @now",
                    new { r.MachineId, now }, tx, cancellationToken: ct));
            var open = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM mst.MachinePartRun WHERE MachineId = @MachineId AND PartId = @PartId AND EndedAt IS NULL",
                new { r.MachineId, r.PartId }, tx, cancellationToken: ct));
            if (open > 0)
                throw ApiException.Conflict("This part is already running on this machine.");
            return await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                INSERT mst.MachinePartRun (PlantCode, MachineId, PartId, MoldCode, CavityCount, StartedAt, Source, CreatedBy)
                OUTPUT INSERTED.RunId
                VALUES (@plant, @MachineId, @PartId, @mold, @CavityCount, @now, 'MANUAL', @user)
                """, new { plant = actor.PlantCode, r.MachineId, r.PartId, mold = Optional(r.MoldCode, 40)?.ToUpperInvariant(), r.CavityCount, now, user = actor.UserId },
                tx, cancellationToken: ct));
        });
    }

    public async Task EndRunAsync(Actor actor, long runId, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var n = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE mst.MachinePartRun SET EndedAt = CASE WHEN @now > StartedAt THEN @now ELSE DATEADD(MILLISECOND, 1, StartedAt) END
            WHERE RunId = @runId AND PlantCode = @plant AND EndedAt IS NULL
            """, new { runId, plant = actor.PlantCode, now = Db.Utc(clock.GetUtcNow()) }, cancellationToken: ct));
        if (n == 0)
            throw ApiException.NotFound("Running part");
    }

    private static async Task<IReadOnlyList<RunAdminDto>> LoadRunsAsync(SqlConnection conn, string plant, int? machineId, bool openOnly, CancellationToken ct)
    {
        var rows = await conn.QueryAsync<RunRow>(new CommandDefinition("""
            SELECT TOP (500) r.RunId, r.MachineId, m.MachineCode, r.PartId, p.PartNo, p.PartName, r.MoldCode, r.CavityCount, r.StartedAt, r.EndedAt,
                   r.Source, r.SourceKey, u.DisplayName AS CreatedByName
            FROM mst.MachinePartRun AS r
            JOIN mst.Machine AS m ON m.MachineId = r.MachineId
            JOIN mst.Part AS p ON p.PartId = r.PartId
            LEFT JOIN sec.AppUser AS u ON u.UserId = r.CreatedBy
            WHERE r.PlantCode = @plant AND (@machineId IS NULL OR r.MachineId = @machineId) AND (@openOnly = 0 OR r.EndedAt IS NULL)
            ORDER BY CASE WHEN r.EndedAt IS NULL THEN 0 ELSE 1 END, r.StartedAt DESC
            """, new { plant, machineId, openOnly }, cancellationToken: ct));
        return rows.Select(r => new RunAdminDto(r.RunId, r.MachineId, r.MachineCode, r.PartId, r.PartNo, r.PartName, r.MoldCode, r.CavityCount,
            Db.FromUtc(r.StartedAt), Db.FromUtc(r.EndedAt), r.Source, r.SourceKey, r.CreatedByName)).ToList();
    }

    // ================================================================ W-09 CTQ

    public async Task<IReadOnlyList<CtqAdminDto>> ListCtqsAsync(Actor actor, int? partId, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var since = Db.Utc(clock.GetUtcNow().AddDays(-30));
        var rows = await conn.QueryAsync<CtqRow>(new CommandDefinition("""
            SELECT c.CtqId, c.PartId, p.PartNo, c.CtqCode, c.CtqName, c.CtqNameLocal, c.CtqType, c.Unit, c.DecimalPlaces, c.TargetValue, c.Lsl, c.Usl,
                   c.SubgroupSize, c.ChartType, c.SampleIntervalMin, c.DataSource, c.PerCavity, c.Gauge, c.DisplayOrder, c.IsActive,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM spc.ControlLimit AS l WHERE l.CtqId = c.CtqId AND l.Status = 'APPROVED' AND l.EffectiveTo IS NULL)
                        THEN 1 ELSE 0 END AS BIT) AS HasApprovedLimit,
                   (SELECT COUNT(DISTINCT m.InspectionId) FROM spc.Measurement AS m JOIN spc.Inspection AS i ON i.InspectionId = m.InspectionId
                     WHERE m.CtqId = c.CtqId AND i.IsVoided = 0 AND i.InspectedAt >= @since) AS SubgroupsLast30d
            FROM mst.Ctq AS c JOIN mst.Part AS p ON p.PartId = c.PartId
            WHERE c.PlantCode = @plant AND (@partId IS NULL OR c.PartId = @partId)
            ORDER BY p.PartNo, c.IsActive DESC, c.DisplayOrder, c.CtqCode
            """, new { plant = actor.PlantCode, partId, since }, cancellationToken: ct));
        return rows.Select(r => new CtqAdminDto(r.CtqId, r.PartId, r.PartNo, r.CtqCode, r.CtqName, r.CtqNameLocal, r.CtqType, r.Unit, r.DecimalPlaces,
            r.TargetValue, r.Lsl, r.Usl, r.SubgroupSize, r.ChartType, r.SampleIntervalMin, r.DataSource, r.PerCavity, r.Gauge, r.DisplayOrder, r.IsActive,
            r.HasApprovedLimit, r.SubgroupsLast30d)).ToList();
    }

    /// <summary>
    /// 규격 변경은 이후 측정부터 적용된다 (과거 측정은 저장 시점 규격 스냅샷으로 판정).
    /// 부분군 크기·관리도 종류를 바꾸면 기존 관리한계와 맞지 않으므로, 승인된 한계가 있으면 막는다 (새 CTQ 로 만들도록)
    /// </summary>
    public async Task<int> SaveCtqAsync(Actor actor, CtqSaveRequest r, CancellationToken ct)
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

        await using var conn = await db.OpenAsync(ct);
        var part = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM mst.Part WHERE PartId = @PartId AND PlantCode = @plant", new { r.PartId, plant = actor.PlantCode }, cancellationToken: ct));
        if (part == 0)
            throw ApiException.Validation(nameof(r.PartId), "Part not found.");

        if (r.CtqId is { } id)
        {
            var old = await conn.QuerySingleOrDefaultAsync<(byte SubgroupSize, string ChartType, int PartId)>(new CommandDefinition(
                "SELECT SubgroupSize, ChartType, PartId FROM mst.Ctq WHERE CtqId = @id AND PlantCode = @plant", new { id, plant = actor.PlantCode }, cancellationToken: ct));
            if (old.ChartType is null)
                throw ApiException.NotFound("CTQ");
            if (old.PartId != r.PartId)
                throw ApiException.Validation(nameof(r.PartId), "A CTQ cannot move to another part.");
            if (old.SubgroupSize != r.SubgroupSize || old.ChartType != r.ChartType)
            {
                var limits = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COUNT(*) FROM spc.ControlLimit WHERE CtqId = @id AND Status = 'APPROVED' AND EffectiveTo IS NULL", new { id }, cancellationToken: ct));
                if (limits > 0)
                    throw ApiException.Conflict("This CTQ has approved control limits. Changing n or the chart type would break them — add a new CTQ instead.");
            }
        }

        var p = new
        {
            plant = actor.PlantCode, r.CtqId, r.PartId, code, name, local = Optional(r.CtqNameLocal, 100), r.CtqType, unit, dec = (byte)r.DecimalPlaces,
            r.TargetValue, r.Lsl, r.Usl, n = (byte)r.SubgroupSize, r.ChartType, r.SampleIntervalMin, r.DataSource, r.PerCavity, gauge = Optional(r.Gauge, 100),
            r.DisplayOrder, r.IsActive, user = actor.UserId,
        };
        return await UniqueAsync(async () =>
        {
            if (r.CtqId is null)
                return await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
                    INSERT mst.Ctq (PlantCode, PartId, CtqCode, CtqName, CtqNameLocal, CtqType, Unit, DecimalPlaces, TargetValue, Lsl, Usl, SubgroupSize, ChartType,
                                    SampleIntervalMin, DataSource, PerCavity, Gauge, DisplayOrder, IsActive, UpdatedBy)
                    OUTPUT INSERTED.CtqId
                    VALUES (@plant, @PartId, @code, @name, @local, @CtqType, @unit, @dec, @TargetValue, @Lsl, @Usl, @n, @ChartType,
                            @SampleIntervalMin, @DataSource, @PerCavity, @gauge, @DisplayOrder, @IsActive, @user);
                    """, p, cancellationToken: ct));
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE mst.Ctq SET CtqCode = @code, CtqName = @name, CtqNameLocal = @local, CtqType = @CtqType, Unit = @unit, DecimalPlaces = @dec,
                       TargetValue = @TargetValue, Lsl = @Lsl, Usl = @Usl, SubgroupSize = @n, ChartType = @ChartType, SampleIntervalMin = @SampleIntervalMin,
                       DataSource = @DataSource, PerCavity = @PerCavity, Gauge = @gauge, DisplayOrder = @DisplayOrder, IsActive = @IsActive, UpdatedBy = @user
                WHERE CtqId = @CtqId AND PlantCode = @plant
                """, p, cancellationToken: ct));
            return r.CtqId.Value;
        }, "This part already has a CTQ with this code.");
    }

    // ================================================================ W-09 임계값

    public async Task<IReadOnlyList<ThresholdCodeDto>> ListThresholdCodesAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        return (await conn.QueryAsync<ThresholdCodeDto>(new CommandDefinition(
            "SELECT ThresholdCode, Unit, Description FROM mst.ThresholdCode ORDER BY ThresholdCode", cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<ThresholdDto>> ListThresholdsAsync(Actor actor, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        return (await conn.QueryAsync<ThresholdDto>(new CommandDefinition("""
            SELECT t.ThresholdId, t.ThresholdCode, c.Unit, c.Description, t.LineId, l.LineCode, t.MachineId, m.MachineCode, t.PartId, p.PartNo, t.Value, t.Note
            FROM mst.Threshold AS t
            JOIN mst.ThresholdCode AS c ON c.ThresholdCode = t.ThresholdCode
            LEFT JOIN mst.Line AS l ON l.LineId = t.LineId
            LEFT JOIN mst.Machine AS m ON m.MachineId = t.MachineId
            LEFT JOIN mst.Part AS p ON p.PartId = t.PartId
            WHERE t.PlantCode = @plant
            ORDER BY t.ThresholdCode,
                     CASE WHEN t.PartId IS NOT NULL THEN 4 ELSE 0 END + CASE WHEN t.MachineId IS NOT NULL THEN 2 ELSE 0 END + CASE WHEN t.LineId IS NOT NULL THEN 1 ELSE 0 END,
                     l.LineCode, m.MachineCode, p.PartNo
            """, new { plant = actor.PlantCode }, cancellationToken: ct))).ToList();
    }

    public async Task<int> SaveThresholdAsync(Actor actor, ThresholdSaveRequest r, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var unit = await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT Unit FROM mst.ThresholdCode WHERE ThresholdCode = @ThresholdCode", new { r.ThresholdCode }, cancellationToken: ct))
            ?? throw ApiException.Validation(nameof(r.ThresholdCode), "Unknown threshold.");
        var (min, max) = unit switch { "ratio" => (0.1m, 3m), "pct" => (0.01m, 100m), "min" => (1m, 10080m), "sec" => (5m, 600m), _ => (1m, 100000m) };
        if (r.Value < min || r.Value > max)
            throw ApiException.Validation(nameof(r.Value), $"Value must be between {min} and {max} {unit}.");
        if (r.LineId is { } lineId)
            await EnsureLineAsync(conn, actor.PlantCode, lineId, ct);

        var p = new { plant = actor.PlantCode, r.ThresholdId, r.ThresholdCode, r.LineId, r.MachineId, r.PartId, r.Value, note = Optional(r.Note, 200), user = actor.UserId };
        return await UniqueAsync(async () =>
        {
            if (r.ThresholdId is null)
                return await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
                    INSERT mst.Threshold (PlantCode, ThresholdCode, LineId, MachineId, PartId, Value, Note, UpdatedBy)
                    OUTPUT INSERTED.ThresholdId
                    VALUES (@plant, @ThresholdCode, @LineId, @MachineId, @PartId, @Value, @note, @user)
                    """, p, cancellationToken: ct));
            var n = await conn.ExecuteAsync(new CommandDefinition(
                "UPDATE mst.Threshold SET Value = @Value, Note = @note, UpdatedBy = @user WHERE ThresholdId = @ThresholdId AND PlantCode = @plant",
                p, cancellationToken: ct));
            return n == 0 ? throw ApiException.NotFound("Threshold") : r.ThresholdId.Value;
        }, "There is already a value for this scope. Edit that row instead.");
    }

    /// <summary>범위별 덮어쓰기 값만 지울 수 있다 (공장 기본값은 남긴다)</summary>
    public async Task DeleteThresholdAsync(Actor actor, int thresholdId, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var n = await conn.ExecuteAsync(new CommandDefinition("""
            DELETE FROM mst.Threshold
            WHERE ThresholdId = @thresholdId AND PlantCode = @plant AND (LineId IS NOT NULL OR MachineId IS NOT NULL OR PartId IS NOT NULL)
            """, new { thresholdId, plant = actor.PlantCode }, cancellationToken: ct));
        if (n == 0)
            throw ApiException.Conflict("Only line, machine or part overrides can be removed. Edit the plant default instead.");
    }

    // ================================================================ W-10 부적합 코드

    public async Task<IReadOnlyList<DefectCodeAdminDto>> ListDefectCodesAsync(Actor actor, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var since = (await calendar.ResolveAsync(actor.PlantCode, clock.GetUtcNow(), ct)).ProductionDate.AddDays(-29);
        return (await conn.QueryAsync<DefectCodeAdminDto>(new CommandDefinition("""
            SELECT c.DefectCode, c.NameEn, c.NameKo, c.DisplayOrder, CAST(c.ColorHex AS VARCHAR(7)) AS ColorHex, c.RequiresReason, c.IntroducedRevision,
                   c.PromotedFromReason, c.IsActive,
                   CAST(ISNULL((SELECT SUM(v.DefectQty) FROM spc.vDefectDaily AS v
                                 WHERE v.PlantCode = c.PlantCode AND v.DefectCode = c.DefectCode AND v.ProductionDate >= @since), 0) AS INT) AS Last30Days
            FROM mst.DefectCode AS c
            WHERE c.PlantCode = @plant
            ORDER BY c.IsActive DESC, c.DisplayOrder, c.DefectCode
            """, new { plant = actor.PlantCode, since = since.ToDateTime(TimeOnly.MinValue) }, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<DefectRevisionDto>> ListDefectRevisionsAsync(Actor actor, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var rows = await conn.QueryAsync<RevisionRow>(new CommandDefinition("""
            SELECT r.RevisionNo, r.EffectiveDate, r.Summary, u.DisplayName AS ApprovedByName,
                   (SELECT COUNT(*) FROM mst.DefectCode AS c WHERE c.PlantCode = r.PlantCode AND c.IntroducedRevision = r.RevisionNo) AS CodeCount
            FROM mst.DefectCodeRevision AS r LEFT JOIN sec.AppUser AS u ON u.UserId = r.ApprovedBy
            WHERE r.PlantCode = @plant
            ORDER BY r.EffectiveDate DESC, r.RevisionNo DESC
            """, new { plant = actor.PlantCode }, cancellationToken: ct));
        return rows.Select(r => new DefectRevisionDto(r.RevisionNo, DateOnly.FromDateTime(r.EffectiveDate), r.Summary, r.ApprovedByName, r.CodeCount)).ToList();
    }

    /// <summary>AA 사유 집계 (최근 90일). 반복되는 사유가 위로 온다</summary>
    public async Task<IReadOnlyList<ReasonCandidateDto>> ListOtherReasonsAsync(Actor actor, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var since = Db.Utc(clock.GetUtcNow().AddDays(-90));
        var rows = await conn.QueryAsync<ReasonRow>(new CommandDefinition("""
            SELECT TOP (30) MIN(d.Reason) AS Reason, COUNT(*) AS Entries, SUM(d.Qty) AS Quantity, MAX(i.InspectedAt) AS LastSeenAt,
                   COUNT(DISTINCT i.MachineId) AS Machines
            FROM spc.DefectEntry AS d
            JOIN spc.Inspection AS i ON i.InspectionId = d.InspectionId
            JOIN mst.DefectCode AS c ON c.PlantCode = d.PlantCode AND c.DefectCode = d.DefectCode
            WHERE d.PlantCode = @plant AND c.RequiresReason = 1 AND i.IsVoided = 0 AND d.Qty > 0 AND i.InspectedAt >= @since AND d.Reason IS NOT NULL
            GROUP BY LOWER(LTRIM(RTRIM(d.Reason)))
            ORDER BY COUNT(*) DESC
            """, new { plant = actor.PlantCode, since }, cancellationToken: ct));
        return rows.Select(r => new ReasonCandidateDto(r.Reason, r.Entries, r.Quantity, Db.FromUtc(r.LastSeenAt), r.Machines)).ToList();
    }

    /// <summary>신규 코드는 개정 번호가 필요하다. 없는 개정이면 오늘 날짜로 만든다 (승인자 = 저장한 사람)</summary>
    public async Task SaveDefectCodeAsync(Actor actor, DefectCodeSaveRequest r, CancellationToken ct)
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

        await using var conn = await db.OpenAsync(ct);
        var plant = actor.PlantCode;
        if (!r.IsNew)
        {
            var n = await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE mst.DefectCode SET NameEn = @en, NameKo = @ko, DisplayOrder = @DisplayOrder, ColorHex = @color, IsActive = @IsActive, UpdatedBy = @user
                WHERE PlantCode = @plant AND DefectCode = @code
                """, new { plant, code, en, ko = Optional(r.NameKo, 100), r.DisplayOrder, color, r.IsActive, user = actor.UserId }, cancellationToken: ct));
            if (n == 0)
                throw ApiException.NotFound("Defect code");
            return;
        }

        var rev = Required(r.RevisionNo, nameof(r.RevisionNo), 10);
        var today = (await calendar.ResolveAsync(plant, clock.GetUtcNow(), ct)).ProductionDate;
        await UniqueAsync(() => Db.InTransactionAsync(conn, async tx =>
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                IF NOT EXISTS (SELECT 1 FROM mst.DefectCodeRevision WHERE PlantCode = @plant AND RevisionNo = @rev)
                    INSERT mst.DefectCodeRevision (PlantCode, RevisionNo, EffectiveDate, Summary, ApprovedBy) VALUES (@plant, @rev, @today, @summary, @user);
                """, new { plant, rev, today = today.ToDateTime(TimeOnly.MinValue), summary = Optional(r.RevisionSummary, 400) ?? $"Added {code} ({en})", user = actor.UserId },
                tx, cancellationToken: ct));
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT mst.DefectCode (PlantCode, DefectCode, NameEn, NameKo, DisplayOrder, ColorHex, RequiresReason, IntroducedRevision, PromotedFromReason, IsActive, UpdatedBy)
                VALUES (@plant, @code, @en, @ko, @DisplayOrder, @color, 0, @rev, @promoted, @IsActive, @user)
                """, new { plant, code, en, ko = Optional(r.NameKo, 100), r.DisplayOrder, color, rev, promoted = Optional(r.PromotedFromReason, 200), r.IsActive, user = actor.UserId },
                tx, cancellationToken: ct));
            return true;
        }), "This defect code already exists.");
    }

    // ================================================================ W-11 사용자

    public async Task<IReadOnlyList<RoleDto>> ListRolesAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        return (await conn.QueryAsync<RoleDto>(new CommandDefinition("SELECT RoleCode, RoleName, Description FROM sec.Role", cancellationToken: ct)))
            .OrderBy(r => Array.IndexOf(RoleOrder, r.RoleCode)).ToList();
    }

    private static readonly string[] RoleOrder = [Roles.Inspector, Roles.QaManager, Roles.SysAdmin, Roles.Viewer, Roles.Kiosk];

    public async Task<IReadOnlyList<UserAdminDto>> ListUsersAsync(Actor actor, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var now = Db.Utc(clock.GetUtcNow());
        var rows = await conn.QueryAsync<UserRow>(new CommandDefinition("""
            SELECT u.UserId, u.EmployeeNo, u.DisplayName, u.DisplayNameLocal, u.Email, u.PreferredLanguage, u.IsActive,
                   (SELECT STRING_AGG(r.RoleCode, ',') FROM sec.UserRole AS r WHERE r.UserId = u.UserId) AS Roles,
                   CAST(CASE WHEN c.UserId IS NULL THEN 0 ELSE 1 END AS BIT) AS HasPin,
                   ISNULL(c.MustChange, 0) AS PinMustChange,
                   CAST(CASE WHEN c.LockedUntil > @now THEN 1 ELSE 0 END AS BIT) AS PinLocked,
                   (SELECT COUNT(*) FROM sec.FingerprintTemplate AS f WHERE f.UserId = u.UserId AND f.RevokedAt IS NULL) AS Fingerprints,
                   (SELECT MAX(s.StartedAt) FROM sec.LoginSession AS s WHERE s.UserId = u.UserId) AS LastLoginAt,
                   (SELECT MAX(i.InspectedAt) FROM spc.Inspection AS i WHERE i.InspectorUserId = u.UserId) AS LastInspectionAt
            FROM sec.AppUser AS u
            LEFT JOIN sec.UserCredential AS c ON c.UserId = u.UserId AND c.CredentialType = 'PIN'
            WHERE u.PlantCode = @plant
            ORDER BY u.IsActive DESC, u.EmployeeNo
            """, new { plant = actor.PlantCode, now }, cancellationToken: ct));
        return rows.Select(r => new UserAdminDto(r.UserId, r.EmployeeNo, r.DisplayName, r.DisplayNameLocal, r.Email, r.PreferredLanguage, r.IsActive,
            string.IsNullOrEmpty(r.Roles) ? [] : r.Roles.Split(',').OrderBy(x => Array.IndexOf(RoleOrder, x)).ToList(),
            r.HasPin, r.PinMustChange, r.PinLocked, r.Fingerprints, Db.FromUtc(r.LastLoginAt), Db.FromUtc(r.LastInspectionAt))).ToList();
    }

    /// <summary>
    /// 역할 변경·비활성화는 즉시 그 사용자의 열린 세션을 끝낸다 (다음 요청부터 새 권한).
    /// 자기 자신의 관리자 권한은 뺄 수 없다 (마지막 관리자가 잠기는 것 방지)
    /// </summary>
    public async Task<int> SaveUserAsync(Actor actor, UserSaveRequest r, CancellationToken ct)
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
        if (r.UserId is null && PinHasher.Validate(r.InitialPin) is { } pinProblem)
            throw ApiException.Validation(nameof(r.InitialPin), pinProblem);

        await using var conn = await db.OpenAsync(ct);
        var now = Db.Utc(clock.GetUtcNow());
        var userId = await UniqueAsync(() => Db.InTransactionAsync(conn, async tx =>
        {
            var p = new { plant = actor.PlantCode, r.UserId, no, name, local = Optional(r.DisplayNameLocal, 100), email, r.PreferredLanguage, r.IsActive, user = actor.UserId, now };
            int id;
            var rolesChanged = true;
            if (r.UserId is null)
            {
                id = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
                    INSERT sec.AppUser (PlantCode, EmployeeNo, DisplayName, DisplayNameLocal, Email, PreferredLanguage, IsActive, CreatedBy)
                    OUTPUT INSERTED.UserId
                    VALUES (@plant, @no, @name, @local, @email, @PreferredLanguage, @IsActive, @user)
                    """, p, tx, cancellationToken: ct));
            }
            else
            {
                id = r.UserId.Value;
                var n = await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE sec.AppUser SET EmployeeNo = @no, DisplayName = @name, DisplayNameLocal = @local, Email = @email, PreferredLanguage = @PreferredLanguage,
                           IsActive = @IsActive, UpdatedAt = @now, UpdatedBy = @user
                    WHERE UserId = @UserId AND PlantCode = @plant
                    """, p, tx, cancellationToken: ct));
                if (n == 0)
                    throw ApiException.NotFound("User");
                var current = (await conn.QueryAsync<string>(new CommandDefinition(
                    "SELECT RoleCode FROM sec.UserRole WHERE UserId = @id", new { id }, tx, cancellationToken: ct))).ToHashSet();
                rolesChanged = !current.SetEquals(roles);
            }

            if (rolesChanged)
            {
                await conn.ExecuteAsync(new CommandDefinition(
                    "DELETE FROM sec.UserRole WHERE UserId = @id AND RoleCode NOT IN @roles", new { id, roles }, tx, cancellationToken: ct));
                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT sec.UserRole (UserId, RoleCode, GrantedBy)
                    SELECT @id, v.RoleCode, @user FROM (SELECT value AS RoleCode FROM STRING_SPLIT(@list, ',')) AS v
                    WHERE NOT EXISTS (SELECT 1 FROM sec.UserRole AS x WHERE x.UserId = @id AND x.RoleCode = v.RoleCode)
                    """, new { id, user = actor.UserId, list = string.Join(',', roles) }, tx, cancellationToken: ct));
            }
            if (r.UserId is not null && (rolesChanged || !r.IsActive))
                await conn.ExecuteAsync(new CommandDefinition(
                    "UPDATE sec.LoginSession SET EndedAt = @now, EndReason = 'FORCED' WHERE UserId = @id AND EndedAt IS NULL",
                    new { id, now }, tx, cancellationToken: ct));
            return id;
        }), "This employee number is already used.");

        if (r.UserId is null)
            await AuthService.UpsertPinAsync(conn, userId, r.InitialPin!, mustChange: true, ct);
        return userId;
    }

    /// <summary>PIN 잠금 해제 (실패 횟수 초기화). PIN 자체는 그대로</summary>
    public async Task UnlockPinAsync(Actor actor, int userId, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var n = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE c SET FailedCount = 0, LockedUntil = NULL
            FROM sec.UserCredential AS c JOIN sec.AppUser AS u ON u.UserId = c.UserId
            WHERE c.UserId = @userId AND c.CredentialType = 'PIN' AND u.PlantCode = @plant
            """, new { userId, plant = actor.PlantCode }, cancellationToken: ct));
        if (n == 0)
            throw ApiException.NotFound("PIN");
    }

    // ================================================================ W-11 알람 수신자 그룹

    public async Task<IReadOnlyList<RecipientGroupDto>> ListGroupsAsync(Actor actor, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var since = Db.Utc(clock.GetUtcNow().AddDays(-7));
        var groups = await conn.QueryAsync<GroupRow>(new CommandDefinition("""
            SELECT g.GroupId, g.GroupCode, g.GroupName, g.TeamsWebhookRef, g.IsActive,
                   (SELECT STRING_AGG(x.Label, ',') WITHIN GROUP (ORDER BY x.Label)
                      FROM (SELECT DISTINCT r.RuleCode + ':' + r.Channel AS Label FROM alm.AlarmRouting AS r WHERE r.GroupId = g.GroupId AND r.IsActive = 1) AS x) AS Rules,
                   (SELECT COUNT(*) FROM alm.Notification AS n JOIN alm.AlarmRouting AS r ON r.RoutingId = n.RoutingId
                     WHERE r.GroupId = g.GroupId AND n.Status = 'SENT' AND n.CreatedAt >= @since) AS SentLast7Days
            FROM alm.RecipientGroup AS g
            WHERE g.PlantCode = @plant
            ORDER BY g.IsActive DESC, g.GroupCode
            """, new { plant = actor.PlantCode, since }, cancellationToken: ct));
        var members = (await conn.QueryAsync<MemberRow>(new CommandDefinition("""
            SELECT m.GroupId, m.UserId, COALESCE(u.DisplayName, m.ExternalEmail) AS Name, COALESCE(u.Email, m.ExternalEmail) AS Email
            FROM alm.RecipientGroupMember AS m
            JOIN alm.RecipientGroup AS g ON g.GroupId = m.GroupId
            LEFT JOIN sec.AppUser AS u ON u.UserId = m.UserId
            WHERE g.PlantCode = @plant
            ORDER BY CASE WHEN m.UserId IS NULL THEN 1 ELSE 0 END, Name
            """, new { plant = actor.PlantCode }, cancellationToken: ct))).ToLookup(m => m.GroupId);
        return groups.Select(g => new RecipientGroupDto(g.GroupId, g.GroupCode, g.GroupName, g.TeamsWebhookRef, g.IsActive,
            members[g.GroupId].Select(m => new RecipientMemberDto(m.UserId, m.Name, m.Email)).ToList(),
            string.IsNullOrEmpty(g.Rules) ? [] : g.Rules.Split(','), g.SentLast7Days)).ToList();
    }

    public async Task<int> SaveGroupAsync(Actor actor, RecipientGroupSaveRequest r, CancellationToken ct)
    {
        var code = Required(r.GroupCode, nameof(r.GroupCode), 30).ToUpperInvariant().Replace(' ', '_');
        var name = Required(r.GroupName, nameof(r.GroupName), 100);
        var emails = r.ExternalEmails.Select(e => e.Trim()).Where(e => e.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (emails.FirstOrDefault(e => !MailAddress.TryCreate(e, out _)) is { } bad)
            throw ApiException.Validation(nameof(r.ExternalEmails), $"'{bad}' is not a valid email address.");
        var userIds = r.UserIds.Distinct().ToList();

        await using var conn = await db.OpenAsync(ct);
        return await UniqueAsync(() => Db.InTransactionAsync(conn, async tx =>
        {
            var p = new { plant = actor.PlantCode, r.GroupId, code, name, hook = Optional(r.TeamsWebhookRef, 100), r.IsActive, user = actor.UserId };
            int id;
            if (r.GroupId is null)
                id = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
                    INSERT alm.RecipientGroup (PlantCode, GroupCode, GroupName, TeamsWebhookRef, IsActive, UpdatedBy)
                    OUTPUT INSERTED.GroupId VALUES (@plant, @code, @name, @hook, @IsActive, @user)
                    """, p, tx, cancellationToken: ct));
            else
            {
                id = r.GroupId.Value;
                var n = await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE alm.RecipientGroup SET GroupCode = @code, GroupName = @name, TeamsWebhookRef = @hook, IsActive = @IsActive, UpdatedBy = @user
                    WHERE GroupId = @GroupId AND PlantCode = @plant
                    """, p, tx, cancellationToken: ct));
                if (n == 0)
                    throw ApiException.NotFound("Recipient group");
            }

            var valid = (await conn.QueryAsync<int>(new CommandDefinition(
                "SELECT UserId FROM sec.AppUser WHERE PlantCode = @plant AND UserId IN @userIds", new { plant = actor.PlantCode, userIds }, tx, cancellationToken: ct))).ToList();
            if (valid.Count != userIds.Count)
                throw ApiException.Validation(nameof(r.UserIds), "Unknown user in members.");
            await conn.ExecuteAsync(new CommandDefinition("""
                DELETE FROM alm.RecipientGroupMember
                WHERE GroupId = @id AND ((UserId IS NOT NULL AND UserId NOT IN @userIds) OR (ExternalEmail IS NOT NULL AND ExternalEmail NOT IN @emails))
                """, new { id, userIds = userIds.Count == 0 ? [-1] : userIds, emails = emails.Count == 0 ? [""] : emails }, tx, cancellationToken: ct));
            foreach (var u in userIds)
                await conn.ExecuteAsync(new CommandDefinition("""
                    IF NOT EXISTS (SELECT 1 FROM alm.RecipientGroupMember WHERE GroupId = @id AND UserId = @u)
                        INSERT alm.RecipientGroupMember (GroupId, UserId, AddedBy) VALUES (@id, @u, @user)
                    """, new { id, u, user = actor.UserId }, tx, cancellationToken: ct));
            foreach (var e in emails)
                await conn.ExecuteAsync(new CommandDefinition("""
                    IF NOT EXISTS (SELECT 1 FROM alm.RecipientGroupMember WHERE GroupId = @id AND ExternalEmail = @e)
                        INSERT alm.RecipientGroupMember (GroupId, ExternalEmail, AddedBy) VALUES (@id, @e, @user)
                    """, new { id, e, user = actor.UserId }, tx, cancellationToken: ct));
            return id;
        }), "A group with this code already exists.");
    }

    // ================================================================ W-11 기기

    public async Task<IReadOnlyList<DeviceAdminDto>> ListDevicesAsync(Actor actor, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var rows = await conn.QueryAsync<DeviceRow>(new CommandDefinition("""
            SELECT d.DeviceId, d.DeviceType, d.DeviceName, d.Model, d.SerialNo, d.AppVersion, d.IsBlocked, d.BlockedAt, d.BlockedReason,
                   d.RegisteredAt, u.DisplayName AS RegisteredByName, d.LastSeenAt, d.LastTemplateSyncAt,
                   CAST(CASE WHEN d.DeviceKeyHash IS NULL THEN 0 ELSE 1 END AS BIT) AS HasKey,
                   (SELECT TOP (1) lu.DisplayName FROM sec.LoginSession AS s JOIN sec.AppUser AS lu ON lu.UserId = s.UserId
                     WHERE s.DeviceId = d.DeviceId ORDER BY s.StartedAt DESC) AS LastUserName
            FROM sec.Device AS d LEFT JOIN sec.AppUser AS u ON u.UserId = d.RegisteredBy
            WHERE d.PlantCode = @plant
            ORDER BY d.IsBlocked, CASE d.DeviceType WHEN 'TABLET' THEN 1 WHEN 'PDA' THEN 2 WHEN 'TV' THEN 3 ELSE 4 END, d.DeviceName
            """, new { plant = actor.PlantCode }, cancellationToken: ct));
        return rows.Select(r => new DeviceAdminDto(r.DeviceId, r.DeviceType, r.DeviceName, r.Model, r.SerialNo, r.AppVersion, r.IsBlocked,
            Db.FromUtc(r.BlockedAt), r.BlockedReason, Db.FromUtc(r.RegisteredAt), r.RegisteredByName, Db.FromUtc(r.LastSeenAt),
            Db.FromUtc(r.LastTemplateSyncAt), r.HasKey, r.LastUserName)).ToList();
    }

    // ================================================================ 공통

    private static async Task EnsureLineAsync(SqlConnection conn, string plant, int lineId, CancellationToken ct)
    {
        var n = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM mst.Line WHERE LineId = @lineId AND PlantCode = @plant", new { lineId, plant }, cancellationToken: ct));
        if (n == 0)
            throw ApiException.Validation("LineId", "Line not found.");
    }

    private static async Task<T> UniqueAsync<T>(Func<Task<T>> work, string message)
    {
        try
        {
            return await work();
        }
        catch (SqlException ex) when (Db.IsUniqueViolation(ex))
        {
            throw ApiException.Conflict(message);
        }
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

    // ---------------------------------------------------------------- 조회 행

    private sealed class MachineRow
    {
        public int MachineId { get; set; }
        public int LineId { get; set; }
        public string LineCode { get; set; } = "";
        public string MachineCode { get; set; } = "";
        public string MachineName { get; set; } = "";
        public string QrCode { get; set; } = "";
        public int? Tonnage { get; set; }
        public string? ExternalCode { get; set; }
        public int DisplayOrder { get; set; }
        public bool IsSpcTarget { get; set; }
        public bool IsActive { get; set; }
        public DateTime? LastInspectionAt { get; set; }
        public int InspectionsToday { get; set; }
    }

    private sealed class PartRow
    {
        public int PartId { get; set; }
        public string PartNo { get; set; } = "";
        public string PartName { get; set; } = "";
        public string? CustomerCode { get; set; }
        public string? CarModel { get; set; }
        public string? ExternalCode { get; set; }
        public bool IsSpcTarget { get; set; }
        public bool IsActive { get; set; }
        public int CtqCount { get; set; }
        public string? RunningOn { get; set; }
    }

    private sealed class RunRow
    {
        public long RunId { get; set; }
        public int MachineId { get; set; }
        public string MachineCode { get; set; } = "";
        public int PartId { get; set; }
        public string PartNo { get; set; } = "";
        public string PartName { get; set; } = "";
        public string? MoldCode { get; set; }
        public byte? CavityCount { get; set; }
        public DateTime StartedAt { get; set; }
        public DateTime? EndedAt { get; set; }
        public string Source { get; set; } = "";
        public string? SourceKey { get; set; }
        public string? CreatedByName { get; set; }
    }

    private sealed class CtqRow
    {
        public int CtqId { get; set; }
        public int PartId { get; set; }
        public string PartNo { get; set; } = "";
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
        public bool IsActive { get; set; }
        public bool HasApprovedLimit { get; set; }
        public int SubgroupsLast30d { get; set; }
    }

    private sealed class RevisionRow
    {
        public string RevisionNo { get; set; } = "";
        public DateTime EffectiveDate { get; set; }
        public string? Summary { get; set; }
        public string? ApprovedByName { get; set; }
        public int CodeCount { get; set; }
    }

    private sealed class ReasonRow
    {
        public string Reason { get; set; } = "";
        public int Entries { get; set; }
        public int Quantity { get; set; }
        public DateTime LastSeenAt { get; set; }
        public int Machines { get; set; }
    }

    private sealed class UserRow
    {
        public int UserId { get; set; }
        public string EmployeeNo { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string? DisplayNameLocal { get; set; }
        public string? Email { get; set; }
        public string PreferredLanguage { get; set; } = "en";
        public bool IsActive { get; set; }
        public string? Roles { get; set; }
        public bool HasPin { get; set; }
        public bool PinMustChange { get; set; }
        public bool PinLocked { get; set; }
        public int Fingerprints { get; set; }
        public DateTime? LastLoginAt { get; set; }
        public DateTime? LastInspectionAt { get; set; }
    }

    private sealed class GroupRow
    {
        public int GroupId { get; set; }
        public string GroupCode { get; set; } = "";
        public string GroupName { get; set; } = "";
        public string? TeamsWebhookRef { get; set; }
        public bool IsActive { get; set; }
        public string? Rules { get; set; }
        public int SentLast7Days { get; set; }
    }

    private sealed class MemberRow
    {
        public int GroupId { get; set; }
        public int? UserId { get; set; }
        public string Name { get; set; } = "";
        public string? Email { get; set; }
    }

    private sealed class DeviceRow
    {
        public Guid DeviceId { get; set; }
        public string DeviceType { get; set; } = "";
        public string DeviceName { get; set; } = "";
        public string? Model { get; set; }
        public string? SerialNo { get; set; }
        public string? AppVersion { get; set; }
        public bool IsBlocked { get; set; }
        public DateTime? BlockedAt { get; set; }
        public string? BlockedReason { get; set; }
        public DateTime RegisteredAt { get; set; }
        public string? RegisteredByName { get; set; }
        public DateTime? LastSeenAt { get; set; }
        public DateTime? LastTemplateSyncAt { get; set; }
        public bool HasKey { get; set; }
        public string? LastUserName { get; set; }
    }
}
