using Dapper;
using Microsoft.Data.SqlClient;
using SEau.Spc.Contracts;
using SEau.Spc.Engine;

namespace SEau.Spc.Infrastructure;

/// <summary>관리도 스트림 데이터 읽기 (SPC 서비스·알람 평가 공용)</summary>
internal static class SpcData
{
    internal sealed record CtqInfo(CtqDto Ctq, int PartId, string PartNo, string PlantCode)
    {
        public ChartType ChartType => ChartTypes.Parse(Ctq.ChartType);
    }

    internal sealed record StreamSubgroup(long InspectionId, DateTimeOffset InspectedAt, DateOnly ProductionDate, string ShiftCode,
        int MachineId, int? CavityNo, Subgroup Subgroup, bool AnyOutOfSpec);

    public static async Task<CtqInfo> LoadCtqAsync(SqlConnection conn, string plantCode, int ctqId, CancellationToken ct)
    {
        var r = await conn.QuerySingleOrDefaultAsync<CtqRow>(new CommandDefinition("""
            SELECT c.CtqId, c.CtqCode, c.CtqName, c.CtqNameLocal, c.CtqType, c.Unit, c.DecimalPlaces, c.TargetValue, c.Lsl, c.Usl,
                   c.SubgroupSize, c.ChartType, c.DataSource, c.PerCavity, c.DisplayOrder, c.PartId, p.PartNo, c.PlantCode
            FROM mst.Ctq AS c JOIN mst.Part AS p ON p.PartId = c.PartId
            WHERE c.CtqId = @ctqId AND c.PlantCode = @plantCode
            """, new { ctqId, plantCode }, cancellationToken: ct)) ?? throw ApiException.NotFound("CTQ");
        return new CtqInfo(new CtqDto(r.CtqId, r.CtqCode, r.CtqName, r.CtqNameLocal, r.CtqType, r.Unit, r.DecimalPlaces, r.TargetValue,
            r.Lsl, r.Usl, r.SubgroupSize, r.ChartType, r.DataSource, r.PerCavity, r.DisplayOrder), r.PartId, r.PartNo, r.PlantCode);
    }

    /// <summary>
    /// 양산·유효 검사의 부분군. 시간 오름차순.
    /// takeLast 가 있으면 upTo 이전 최근 N 개 검사, 없으면 [from, to] 구간 전체.
    /// </summary>
    public static async Task<List<StreamSubgroup>> LoadSubgroupsAsync(SqlConnection conn, int ctqId, int? machineId, int? cavityNo,
        DateTimeOffset? from, DateTimeOffset? to, int? takeLast, CancellationToken ct, SqlTransaction? tx = null)
    {
        var rows = await conn.QueryAsync<ValueRow>(new CommandDefinition("""
            WITH sel AS
            (
                SELECT TOP (@take) i.InspectionId
                FROM spc.Inspection AS i
                JOIN spc.ProductionTypeCode AS p ON p.ProductionType = i.ProductionType AND p.IsMass = 1
                WHERE i.IsVoided = 0
                  AND (@machineId IS NULL OR i.MachineId = @machineId)
                  AND (@from IS NULL OR i.InspectedAt >= @from)
                  AND (@to IS NULL OR i.InspectedAt <= @to)
                  AND EXISTS (SELECT 1 FROM spc.Measurement AS m WHERE m.InspectionId = i.InspectionId AND m.CtqId = @ctqId
                              AND (@cavityNo IS NULL OR m.CavityNo = @cavityNo))
                ORDER BY i.InspectedAt DESC, i.InspectionId DESC
            )
            SELECT i.InspectionId, i.InspectedAt, i.ProductionDate, i.ShiftCode, i.MachineId, m.CavityNo, m.Value, m.IsOutOfSpec
            FROM sel
            JOIN spc.Inspection AS i ON i.InspectionId = sel.InspectionId
            JOIN spc.Measurement AS m ON m.InspectionId = i.InspectionId AND m.CtqId = @ctqId
            WHERE (@cavityNo IS NULL OR m.CavityNo = @cavityNo)
            """, new
        {
            take = takeLast ?? 100_000,
            ctqId,
            machineId,
            cavityNo,
            from = from is null ? (DateTime?)null : Db.Utc(from.Value),
            to = to is null ? (DateTime?)null : Db.Utc(to.Value),
        }, tx, cancellationToken: ct));

        return rows
            .GroupBy(r => (r.InspectionId, r.CavityNo))
            .Select(g =>
            {
                var f = g.First();
                return new StreamSubgroup(f.InspectionId, Db.FromUtc(f.InspectedAt), DateOnly.FromDateTime(f.ProductionDate), f.ShiftCode,
                    f.MachineId, f.CavityNo, new Subgroup(g.Select(x => (double)x.Value).ToList()), g.Any(x => x.IsOutOfSpec));
            })
            .OrderBy(s => s.InspectedAt).ThenBy(s => s.InspectionId).ThenBy(s => s.CavityNo)
            .ToList();
    }

    /// <summary>현재 적용 관리한계 (설비·캐비티 전용 > 공통)</summary>
    public static async Task<ControlLimitDto?> LoadCurrentLimitAsync(SqlConnection conn, int ctqId, int? machineId, int? cavityNo, CancellationToken ct, SqlTransaction? tx = null)
    {
        var row = await conn.QuerySingleOrDefaultAsync<LimitRow>(new CommandDefinition(LimitSelect + """
             WHERE cl.ControlLimitId = (SELECT ControlLimitId FROM spc.fnCurrentControlLimit(@ctqId, @machineId, @cavityNo))
            """, new { ctqId, machineId, cavityNo }, tx, cancellationToken: ct));
        return row?.ToDto();
    }

    public static async Task<ControlLimitDto?> LoadLimitAsync(SqlConnection conn, int controlLimitId, CancellationToken ct)
    {
        var row = await conn.QuerySingleOrDefaultAsync<LimitRow>(new CommandDefinition(LimitSelect + " WHERE cl.ControlLimitId = @controlLimitId",
            new { controlLimitId }, cancellationToken: ct));
        return row?.ToDto();
    }

    public static async Task<IReadOnlyList<ControlLimitDto>> LoadLimitsAsync(SqlConnection conn, int ctqId, CancellationToken ct)
        => (await conn.QueryAsync<LimitRow>(new CommandDefinition(LimitSelect + " WHERE cl.CtqId = @ctqId ORDER BY cl.CreatedAt DESC, cl.ControlLimitId DESC",
            new { ctqId }, cancellationToken: ct))).Select(r => r.ToDto()).ToList();

    public static ControlLimits ToEngine(this ControlLimitDto l) => new(
        ChartTypes.Parse(l.ChartType), l.SubgroupSize,
        (double)l.CenterX, (double)l.UclX, (double)l.LclX,
        (double)l.CenterDispersion, (double)l.UclDispersion, (double)l.LclDispersion,
        (double)(l.SigmaWithin ?? 0), l.BasisSubgroups ?? 0);

    /// <summary>관리도 점 + 판정. I-MR 은 이동범위를 산포로 쓴다</summary>
    public static (List<ChartPoint> Points, RuleViolation[] Violations) Evaluate(ChartType type, IReadOnlyList<StreamSubgroup> stream, ControlLimits? limits, bool runRules)
    {
        List<ChartPoint> points;
        if (type == ChartType.IMR)
        {
            var x = stream.Select(s => s.Subgroup.Mean).ToList();
            var mr = ControlLimitCalculator.MovingRanges(x);
            points = x.Select((v, i) => new ChartPoint(v, mr[i])).ToList();
        }
        else
        {
            points = stream.Select(s => new ChartPoint(s.Subgroup.Mean, ControlLimitCalculator.Dispersion(type, s.Subgroup))).ToList();
        }
        var violations = limits is null
            ? new RuleViolation[points.Count]
            : RuleEvaluator.Evaluate(points, limits, new RuleOptions { EnableRunRules = runRules });
        return (points, violations);
    }

    public static async Task<decimal?> ThresholdAsync(SqlConnection conn, string plantCode, string code, int? lineId, int? machineId, int? partId, CancellationToken ct, SqlTransaction? tx = null)
        => await conn.ExecuteScalarAsync<decimal?>(new CommandDefinition(
            "SELECT Value FROM mst.fnThreshold(@plantCode, @code, @lineId, @machineId, @partId)",
            new { plantCode, code, lineId, machineId, partId }, tx, cancellationToken: ct));

    public static decimal? Dec(double? v) => v is null || double.IsNaN(v.Value) || double.IsInfinity(v.Value) ? null : Math.Round((decimal)v.Value, 6);

    public static decimal Dec(double v) => Dec((double?)v) ?? 0m;

    private const string LimitSelect = """
        SELECT cl.ControlLimitId, cl.CtqId, cl.MachineId, cl.CavityNo, cl.ChartType, cl.SubgroupSize, cl.CenterX, cl.UclX, cl.LclX,
               cl.CenterDispersion, cl.UclDispersion, cl.LclDispersion, cl.SigmaWithin, cl.Method, cl.Status, cl.BasisSubgroups,
               cl.BasisFrom, cl.BasisTo, cl.EffectiveFrom, cl.EffectiveTo, u.DisplayName AS ApprovedByName, cl.ApprovedAt, cl.Note
        FROM spc.ControlLimit AS cl
        LEFT JOIN sec.AppUser AS u ON u.UserId = cl.ApprovedBy
        """;

    private sealed class ValueRow
    {
        public long InspectionId { get; set; }
        public DateTime InspectedAt { get; set; }
        public DateTime ProductionDate { get; set; }
        public string ShiftCode { get; set; } = "";
        public int MachineId { get; set; }
        public byte? CavityNo { get; set; }
        public decimal Value { get; set; }
        public bool IsOutOfSpec { get; set; }
    }

    private sealed class CtqRow
    {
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
        public int PartId { get; set; }
        public string PartNo { get; set; } = "";
        public string PlantCode { get; set; } = "";
    }

    private sealed class LimitRow
    {
        public int ControlLimitId { get; set; }
        public int CtqId { get; set; }
        public int? MachineId { get; set; }
        public byte? CavityNo { get; set; }
        public string ChartType { get; set; } = "";
        public byte SubgroupSize { get; set; }
        public decimal CenterX { get; set; }
        public decimal UclX { get; set; }
        public decimal LclX { get; set; }
        public decimal CenterDispersion { get; set; }
        public decimal UclDispersion { get; set; }
        public decimal LclDispersion { get; set; }
        public decimal? SigmaWithin { get; set; }
        public string Method { get; set; } = "";
        public string Status { get; set; } = "";
        public int? BasisSubgroups { get; set; }
        public DateTime? BasisFrom { get; set; }
        public DateTime? BasisTo { get; set; }
        public DateTime EffectiveFrom { get; set; }
        public DateTime? EffectiveTo { get; set; }
        public string? ApprovedByName { get; set; }
        public DateTime? ApprovedAt { get; set; }
        public string? Note { get; set; }

        public ControlLimitDto ToDto() => new(ControlLimitId, CtqId, MachineId, CavityNo, ChartType, SubgroupSize, CenterX, UclX, LclX,
            CenterDispersion, UclDispersion, LclDispersion, SigmaWithin, Method, Status, BasisSubgroups,
            Db.FromUtc(BasisFrom), Db.FromUtc(BasisTo), Db.FromUtc(EffectiveFrom), Db.FromUtc(EffectiveTo), ApprovedByName, Db.FromUtc(ApprovedAt), Note);
    }
}
