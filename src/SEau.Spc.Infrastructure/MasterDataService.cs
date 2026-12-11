using Dapper;
using Microsoft.Data.SqlClient;
using SEau.Spc.Contracts;

namespace SEau.Spc.Infrastructure;

/// <summary>태블릿 입력에 필요한 기준정보 조회 (QR 스캔, 오프라인 스냅샷, 품번 검색)</summary>
public sealed class MasterDataService(SqlConnectionFactory db, PlantCalendar calendar, TimeProvider clock)
{
    private const string MachineSql = """
        SELECT m.MachineId, m.MachineCode, m.MachineName, m.QrCode, m.LineId, l.LineCode
        FROM mst.Machine AS m JOIN mst.Line AS l ON l.LineId = m.LineId
        """;

    /// <summary>QR 스캔 → 설비 + 현재 생산 품번(들) + CTQ + 현재 교대 (FR-TB-02)</summary>
    public async Task<ScanResponse> ScanAsync(string plantCode, string qrCode, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var machine = await conn.QuerySingleOrDefaultAsync<MachineDto>(new CommandDefinition(
            MachineSql + " WHERE m.QrCode = @qrCode AND m.PlantCode = @plantCode AND m.IsActive = 1",
            new { qrCode = qrCode.Trim(), plantCode }, cancellationToken: ct))
            ?? throw ApiException.NotFound("Machine for this QR code");

        var runs = await LoadRunsAsync(conn, plantCode, machine.MachineId, ct);
        var shift = await calendar.ResolveAsync(plantCode, clock.GetUtcNow(), ct);
        return new ScanResponse(machine, runs.GetValueOrDefault(machine.MachineId, []), shift);
    }

    /// <summary>오프라인 캐시용 전체 묶음. 태블릿은 로그인·주기적으로 받아 둔다</summary>
    public async Task<MasterSnapshot> GetSnapshotAsync(string plantCode, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var machines = (await conn.QueryAsync<MachineDto>(new CommandDefinition(
            MachineSql + " WHERE m.PlantCode = @plantCode AND m.IsActive = 1 AND m.IsSpcTarget = 1 ORDER BY l.DisplayOrder, m.DisplayOrder",
            new { plantCode }, cancellationToken: ct))).ToList();
        var runs = await LoadRunsAsync(conn, plantCode, null, ct);
        return new MasterSnapshot(
            clock.GetUtcNow(),
            machines,
            runs.Select(kv => new MachineRunsDto(kv.Key, kv.Value)).ToList(),
            await GetDefectCodesAsync(conn, plantCode, ct),
            await GetProductionTypesAsync(conn, ct));
    }

    /// <summary>생산 품번이 자동으로 안 잡힐 때 검사원이 검색 (FR-MD-02 대안)</summary>
    public async Task<IReadOnlyList<PartDto>> SearchPartsAsync(string plantCode, string? query, int take, CancellationToken ct)
    {
        take = Math.Clamp(take, 1, 50);
        var q = (query ?? "").Trim();
        await using var conn = await db.OpenAsync(ct);
        return (await conn.QueryAsync<PartDto>(new CommandDefinition("""
            SELECT TOP (@take) PartId, PartNo, PartName, CustomerCode, IsSpcTarget
            FROM mst.Part
            WHERE PlantCode = @plantCode AND IsActive = 1
              AND (@q = '' OR PartNo LIKE @like OR PartName LIKE @like)
            ORDER BY IsSpcTarget DESC, PartNo
            """, new { take, plantCode, q, like = "%" + EscapeLike(q) + "%" }, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<CtqDto>> GetCtqsAsync(string plantCode, int partId, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var ctqs = await LoadCtqsAsync(conn, plantCode, [partId], ct);
        return ctqs.GetValueOrDefault(partId, []);
    }

    public async Task<IReadOnlyList<DefectCodeDto>> GetDefectCodesAsync(string plantCode, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        return await GetDefectCodesAsync(conn, plantCode, ct);
    }

    private static async Task<IReadOnlyList<DefectCodeDto>> GetDefectCodesAsync(SqlConnection conn, string plantCode, CancellationToken ct)
        => (await conn.QueryAsync<DefectCodeDto>(new CommandDefinition("""
            SELECT DefectCode, NameEn, NameKo, DisplayOrder, ColorHex, RequiresReason
            FROM mst.DefectCode WHERE PlantCode = @plantCode AND IsActive = 1 ORDER BY DisplayOrder, DefectCode
            """, new { plantCode }, cancellationToken: ct))).ToList();

    private static async Task<IReadOnlyList<ProductionTypeDto>> GetProductionTypesAsync(SqlConnection conn, CancellationToken ct)
        => (await conn.QueryAsync<ProductionTypeDto>(new CommandDefinition(
            "SELECT ProductionType, NameEn, NameKo, IsMass, DisplayOrder FROM spc.ProductionTypeCode ORDER BY DisplayOrder",
            cancellationToken: ct))).ToList();

    private static async Task<Dictionary<int, IReadOnlyList<RunningPartDto>>> LoadRunsAsync(SqlConnection conn, string plantCode, int? machineId, CancellationToken ct)
    {
        var runs = (await conn.QueryAsync<RunRow>(new CommandDefinition("""
            SELECT r.RunId, r.MachineId, r.MoldCode, r.CavityCount, p.PartId, p.PartNo, p.PartName, p.CustomerCode, p.IsSpcTarget
            FROM mst.MachinePartRun AS r
            JOIN mst.Part AS p ON p.PartId = r.PartId AND p.IsActive = 1
            WHERE r.PlantCode = @plantCode AND r.EndedAt IS NULL AND (@machineId IS NULL OR r.MachineId = @machineId)
            ORDER BY r.MachineId, r.StartedAt
            """, new { plantCode, machineId }, cancellationToken: ct))).ToList();

        var ctqs = await LoadCtqsAsync(conn, plantCode, runs.Select(r => r.PartId).Distinct().ToArray(), ct);
        return runs
            .GroupBy(r => r.MachineId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<RunningPartDto>)g.Select(r => new RunningPartDto(
                r.RunId,
                new PartDto(r.PartId, r.PartNo, r.PartName, r.CustomerCode, r.IsSpcTarget),
                r.MoldCode,
                r.CavityCount,
                ctqs.GetValueOrDefault(r.PartId, []))).ToList());
    }

    private static async Task<Dictionary<int, IReadOnlyList<CtqDto>>> LoadCtqsAsync(SqlConnection conn, string plantCode, int[] partIds, CancellationToken ct)
    {
        if (partIds.Length == 0)
            return [];
        var rows = await conn.QueryAsync<CtqRow>(new CommandDefinition("""
            SELECT PartId, CtqId, CtqCode, CtqName, CtqNameLocal, CtqType, Unit, DecimalPlaces, TargetValue, Lsl, Usl,
                   SubgroupSize, ChartType, DataSource, PerCavity, DisplayOrder, SampleIntervalMin
            FROM mst.Ctq
            WHERE PlantCode = @plantCode AND IsActive = 1 AND PartId IN @partIds
            ORDER BY PartId, DisplayOrder, CtqCode
            """, new { plantCode, partIds }, cancellationToken: ct));
        return rows.GroupBy(r => r.PartId).ToDictionary(g => g.Key, g => (IReadOnlyList<CtqDto>)g.Select(r => new CtqDto(
            r.CtqId, r.CtqCode, r.CtqName, r.CtqNameLocal, r.CtqType, r.Unit, r.DecimalPlaces, r.TargetValue, r.Lsl, r.Usl,
            r.SubgroupSize, r.ChartType, r.DataSource, r.PerCavity, r.DisplayOrder, r.SampleIntervalMin)).ToList());
    }

    private static string EscapeLike(string s) => s.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");

    private sealed class RunRow
    {
        public long RunId { get; set; }
        public int MachineId { get; set; }
        public string? MoldCode { get; set; }
        public byte? CavityCount { get; set; }
        public int PartId { get; set; }
        public string PartNo { get; set; } = "";
        public string PartName { get; set; } = "";
        public string? CustomerCode { get; set; }
        public bool IsSpcTarget { get; set; }
    }

    private sealed class CtqRow
    {
        public int PartId { get; set; }
        public int CtqId { get; set; }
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
        public string DataSource { get; set; } = "";
        public bool PerCavity { get; set; }
        public int DisplayOrder { get; set; }
        public int? SampleIntervalMin { get; set; }
    }
}
