using Dapper;
using Microsoft.Data.SqlClient;
using SEau.Spc.Contracts;

namespace SEau.Spc.Infrastructure;

/// <summary>대시보드·화면 공용 조회 (W-01 5-Panel, 스트림 목록)</summary>
public sealed class DashboardService(SqlConnectionFactory db, PlantCalendar calendar, TimeProvider clock)
{
    /// <summary>Cpk 패널 기간: 생산일자 기준 최근 30일</summary>
    public const int CpkWindowDays = 30;

    public async Task<IReadOnlyList<LineDto>> GetLinesAsync(string plantCode, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        return (await conn.QueryAsync<LineDto>(new CommandDefinition("""
            SELECT LineId, LineCode, LineName FROM mst.Line WHERE PlantCode = @plantCode AND IsActive = 1 ORDER BY DisplayOrder, LineCode
            """, new { plantCode }, cancellationToken: ct))).ToList();
    }

    /// <summary>최근 N일 안에 양산 측정이 있는 스트림 (CTQ × 설비). 최근 검사 순</summary>
    public async Task<IReadOnlyList<StreamDto>> GetStreamsAsync(string plantCode, int? lineId, int? machineId, int days, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        return await LoadStreamsAsync(conn, plantCode, lineId, machineId, clock.GetUtcNow().AddDays(-Math.Clamp(days, 1, 400)), ct);
    }

    public async Task<DailyDashboardDto> GetDailyAsync(string plantCode, DateOnly? date, int? lineId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var day = date ?? (await calendar.ResolveAsync(plantCode, now, ct)).ProductionDate;
        var dayValue = day.ToDateTime(TimeOnly.MinValue);
        await using var conn = await db.OpenAsync(ct);

        var kpi = await conn.QuerySingleAsync<KpiRow>(new CommandDefinition("""
            SELECT
                (SELECT ISNULL(SUM(d.Qty), 0) FROM spc.Inspection AS i JOIN spc.DefectEntry AS d ON d.InspectionId = i.InspectionId
                  WHERE i.PlantCode = @plantCode AND i.ProductionDate = @day AND i.IsVoided = 0 AND (@lineId IS NULL OR i.LineId = @lineId)) AS DefectQty,
                (SELECT COUNT(*) FROM spc.Inspection AS i
                  WHERE i.PlantCode = @plantCode AND i.ProductionDate = @day AND i.IsVoided = 0 AND (@lineId IS NULL OR i.LineId = @lineId)) AS InspectionCount,
                (SELECT COUNT(DISTINCT i.MachineId) FROM spc.Inspection AS i
                  WHERE i.PlantCode = @plantCode AND i.ProductionDate = @day AND i.IsVoided = 0 AND (@lineId IS NULL OR i.LineId = @lineId)) AS ActiveMachines,
                (SELECT COUNT(*) FROM alm.Alarm AS a
                  WHERE a.PlantCode = @plantCode AND a.RuleCode = 'OUT_OF_CONTROL' AND a.ProductionDate = @day AND (@lineId IS NULL OR a.LineId = @lineId)) AS OutOfControlAlarms,
                (SELECT COUNT(*) FROM alm.Alarm AS a
                  WHERE a.PlantCode = @plantCode AND a.Status <> 'CLOSED' AND (@lineId IS NULL OR a.LineId = @lineId)) AS OpenAlarms,
                (SELECT COUNT(*) FROM alm.Alarm AS a
                  WHERE a.PlantCode = @plantCode AND a.Status <> 'CLOSED' AND a.Severity = 'CRITICAL' AND (@lineId IS NULL OR a.LineId = @lineId)) AS CriticalOpenAlarms
            """, new { plantCode, day = dayValue, lineId }, cancellationToken: ct));

        var byCode = await conn.QueryAsync<(string Key, string Label, int Qty)>(new CommandDefinition("""
            SELECT v.DefectCode, ISNULL(c.NameEn, v.DefectCode), SUM(v.DefectQty)
            FROM spc.vDefectDaily AS v
            LEFT JOIN mst.DefectCode AS c ON c.PlantCode = v.PlantCode AND c.DefectCode = v.DefectCode
            WHERE v.PlantCode = @plantCode AND v.ProductionDate = @day AND (@lineId IS NULL OR v.LineId = @lineId)
            GROUP BY v.DefectCode, c.NameEn
            """, new { plantCode, day = dayValue, lineId }, cancellationToken: ct));

        var byMachine = await conn.QueryAsync<(string Key, string Label, int Qty)>(new CommandDefinition("""
            SELECT CONVERT(VARCHAR(20), v.MachineId), m.MachineCode, SUM(v.DefectQty)
            FROM spc.vDefectDaily AS v JOIN mst.Machine AS m ON m.MachineId = v.MachineId
            WHERE v.PlantCode = @plantCode AND v.ProductionDate = @day AND (@lineId IS NULL OR v.LineId = @lineId)
            GROUP BY v.MachineId, m.MachineCode
            """, new { plantCode, day = dayValue, lineId }, cancellationToken: ct));

        var alarms = await conn.QueryAsync<long>(new CommandDefinition("""
            SELECT TOP (15) AlarmId FROM alm.Alarm
            WHERE PlantCode = @plantCode AND (@lineId IS NULL OR LineId = @lineId)
            ORDER BY CASE WHEN Status = 'CLOSED' THEN 1 ELSE 0 END, OccurredAt DESC, AlarmId DESC
            """, new { plantCode, lineId }, cancellationToken: ct));
        var alarmList = new List<AlarmSummaryDto>();
        foreach (var id in alarms)
            alarmList.Add((await AlarmService.LoadSummaryAsync(conn, id, ct))!);

        // Cpk 패널: 최근 30일 스트림. 계산 기준은 공정능력 화면(W-04)과 같다
        // 지난 날짜를 보면 그날 끝(UTC 기준 다음날 0시, 교대 오차 수 시간 허용)까지의 30일
        var cpkTo = date is null || day >= DateOnly.FromDateTime(now.UtcDateTime) ? now : new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var cpkFrom = cpkTo.AddDays(-CpkWindowDays);
        var streams = await LoadStreamsAsync(conn, plantCode, lineId, null, cpkFrom, ct);
        var cpk = new List<CpkRowDto>();
        foreach (var s in streams)
        {
            var ctq = await SpcData.LoadCtqAsync(conn, plantCode, s.CtqId, ct);
            var cap = await SpcService.CapabilityAsync(conn, ctq, s.MachineId, cpkFrom, cpkTo, ct);
            cpk.Add(new CpkRowDto(s.CtqId, s.CtqCode, s.PartNo, s.MachineId, s.MachineCode, cap.SubgroupCount, cap.Cpk, cap.Status));
        }

        var rotate = await SpcData.ThresholdAsync(conn, plantCode, "TV_ROTATE_SEC", lineId, null, null, ct);
        var cpkTarget = await SpcData.ThresholdAsync(conn, plantCode, "CPK_TARGET", lineId, null, null, ct) ?? 1.00m;
        return new DailyDashboardDto(day, lineId, now, new KpiDto(kpi.DefectQty, kpi.InspectionCount, kpi.ActiveMachines, kpi.OutOfControlAlarms, kpi.OpenAlarms, kpi.CriticalOpenAlarms),
            Pareto(byCode, int.MaxValue), Pareto(byMachine, 5),
            cpk.OrderBy(c => c.Status switch { "CRITICAL" => 0, "WARNING" => 1, "GOOD" => 2, _ => 3 }).ThenBy(c => c.Cpk ?? decimal.MaxValue).ToList(),
            alarmList, streams, (int)(rotate ?? 30), cpkTarget);
    }

    /// <summary>수량 내림차순 + 누적 비율. top 이 있으면 상위 N 개만 (비율은 전체 기준)</summary>
    internal static List<ParetoItemDto> Pareto(IEnumerable<(string Key, string Label, int Qty)> rows, int top)
    {
        var list = rows.Where(r => r.Qty > 0).OrderByDescending(r => r.Qty).ThenBy(r => r.Key).ToList();
        var total = list.Sum(r => (decimal)r.Qty);
        var cumulative = 0m;
        var result = new List<ParetoItemDto>();
        foreach (var r in list.Take(top))
        {
            cumulative += r.Qty;
            result.Add(new ParetoItemDto(r.Key, r.Label, r.Qty, Math.Round(r.Qty * 100m / total, 1), Math.Round(cumulative * 100m / total, 1)));
        }
        return result;
    }

    private static async Task<IReadOnlyList<StreamDto>> LoadStreamsAsync(SqlConnection conn, string plantCode, int? lineId, int? machineId, DateTimeOffset since, CancellationToken ct)
        => (await conn.QueryAsync<StreamRow>(new CommandDefinition("""
            SELECT c.CtqId, c.CtqCode, c.CtqName, c.Unit, c.ChartType, p.PartId, p.PartNo, mc.MachineId, mc.MachineCode, l.LineId, l.LineCode,
                   s.SubgroupCount, s.LastAt,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM spc.fnCurrentControlLimit(c.CtqId, mc.MachineId, NULL)) THEN 1 ELSE 0 END AS BIT) AS HasApprovedLimit
            FROM (
                SELECT v.CtqId, v.MachineId, COUNT(*) AS SubgroupCount, MAX(v.InspectedAt) AS LastAt
                FROM spc.vSubgroup AS v
                WHERE v.PlantCode = @plantCode AND v.InspectedAt >= @since
                  AND (@lineId IS NULL OR v.LineId = @lineId) AND (@machineId IS NULL OR v.MachineId = @machineId)
                GROUP BY v.CtqId, v.MachineId
            ) AS s
            JOIN mst.Ctq AS c ON c.CtqId = s.CtqId
            JOIN mst.Part AS p ON p.PartId = c.PartId
            JOIN mst.Machine AS mc ON mc.MachineId = s.MachineId
            JOIN mst.Line AS l ON l.LineId = mc.LineId
            ORDER BY l.DisplayOrder, mc.DisplayOrder, mc.MachineCode, p.PartNo, c.DisplayOrder
            """, new { plantCode, lineId, machineId, since = Db.Utc(since) }, cancellationToken: ct)))
            .Select(r => new StreamDto(r.CtqId, r.CtqCode, r.CtqName, r.Unit, r.ChartType, r.PartId, r.PartNo, r.MachineId, r.MachineCode,
                r.LineId, r.LineCode, r.SubgroupCount, Db.FromUtc(r.LastAt), r.HasApprovedLimit))
            .ToList();

    private sealed class KpiRow
    {
        public int DefectQty { get; set; }
        public int InspectionCount { get; set; }
        public int ActiveMachines { get; set; }
        public int OutOfControlAlarms { get; set; }
        public int OpenAlarms { get; set; }
        public int CriticalOpenAlarms { get; set; }
    }

    private sealed class StreamRow
    {
        public int CtqId { get; set; }
        public string CtqCode { get; set; } = "";
        public string CtqName { get; set; } = "";
        public string Unit { get; set; } = "";
        public string ChartType { get; set; } = "";
        public int PartId { get; set; }
        public string PartNo { get; set; } = "";
        public int MachineId { get; set; }
        public string MachineCode { get; set; } = "";
        public int LineId { get; set; }
        public string LineCode { get; set; } = "";
        public int SubgroupCount { get; set; }
        public DateTime LastAt { get; set; }
        public bool HasApprovedLimit { get; set; }
    }
}
