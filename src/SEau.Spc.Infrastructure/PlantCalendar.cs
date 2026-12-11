using System.Collections.Concurrent;
using Dapper;
using Microsoft.Data.SqlClient;
using SEau.Spc.Contracts;

namespace SEau.Spc.Infrastructure;

/// <summary>교대 정의 (mst.Shift). 시각은 공장 현지 시각</summary>
public sealed record ShiftDefinition(string ShiftCode, TimeSpan StartLocal, TimeSpan EndLocal, bool EndsNextDay);

/// <summary>
/// UTC 시각 → 공장 현지 교대·생산일자. 생산일자는 교대 시작일 기준
/// (야간조 19:00~07:00 이면 다음 날 03:00 측정값도 전날 생산일자).
/// </summary>
public static class ShiftCalculator
{
    public static ShiftNow Resolve(DateTimeOffset instant, TimeZoneInfo zone, IReadOnlyList<ShiftDefinition> shifts)
    {
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        var date = DateOnly.FromDateTime(local.DateTime);
        var time = local.TimeOfDay;

        foreach (var s in shifts)
        {
            if (!s.EndsNextDay)
            {
                if (time >= s.StartLocal && time < s.EndLocal)
                    return new ShiftNow(s.ShiftCode, date);
            }
            else
            {
                if (time >= s.StartLocal)
                    return new ShiftNow(s.ShiftCode, date);
                if (time < s.EndLocal)
                    return new ShiftNow(s.ShiftCode, date.AddDays(-1));
            }
        }

        // 교대 정의에 빈 시간대가 있으면 첫 교대로 본다 (기준정보 오류는 관리 화면에서 확인)
        return new ShiftNow(shifts.Count > 0 ? shifts[0].ShiftCode : "DAY", date);
    }
}

/// <summary>공장 시간대·교대 정의를 캐시한다 (기준정보 변경은 드물다)</summary>
public sealed class PlantCalendar(SqlConnectionFactory db)
{
    private readonly ConcurrentDictionary<string, (TimeZoneInfo Zone, IReadOnlyList<ShiftDefinition> Shifts, DateTime LoadedAt)> _cache = new();
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    public async Task<ShiftNow> ResolveAsync(string plantCode, DateTimeOffset instant, CancellationToken ct)
    {
        var (zone, shifts) = await GetAsync(plantCode, ct);
        return ShiftCalculator.Resolve(instant, zone, shifts);
    }

    private async Task<(TimeZoneInfo, IReadOnlyList<ShiftDefinition>)> GetAsync(string plantCode, CancellationToken ct)
    {
        if (_cache.TryGetValue(plantCode, out var hit) && DateTime.UtcNow - hit.LoadedAt < Ttl)
            return (hit.Zone, hit.Shifts);

        await using var conn = await db.OpenAsync(ct);
        var tz = await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT TimeZoneId FROM mst.Plant WHERE PlantCode = @plantCode", new { plantCode }, cancellationToken: ct))
            ?? throw ApiException.NotFound("Plant");
        var rows = await conn.QueryAsync<ShiftRow>(new CommandDefinition(
            "SELECT ShiftCode, StartLocal, EndLocal, EndsNextDay FROM mst.Shift WHERE PlantCode = @plantCode AND IsActive = 1 ORDER BY DisplayOrder",
            new { plantCode }, cancellationToken: ct));
        var shifts = rows.Select(r => new ShiftDefinition(r.ShiftCode, r.StartLocal, r.EndLocal, r.EndsNextDay)).ToList();
        var zone = TimeZoneInfo.FindSystemTimeZoneById(tz);
        _cache[plantCode] = (zone, shifts, DateTime.UtcNow);
        return (zone, shifts);
    }

    private sealed class ShiftRow
    {
        public string ShiftCode { get; set; } = "";
        public TimeSpan StartLocal { get; set; }
        public TimeSpan EndLocal { get; set; }
        public bool EndsNextDay { get; set; }
    }
}
