using SEau.Spc.Contracts;
using SEau.Spc.Demo.Data;

namespace SEau.Spc.Demo.Services;

// Infrastructure/Common.cs · PlantCalendar.cs 의 브라우저판. 이름·시그니처를 같게 두어 서비스 이식이 기계적으로 되게 한다.

public sealed class SpcOptions
{
    public string PlantCode { get; set; } = DemoDb.PlantCode;
    public int PinMaxFailures { get; set; } = 5;
    public TimeSpan PinLockout { get; set; } = TimeSpan.FromMinutes(15);
    public TimeSpan OfflineMaxAge { get; set; } = TimeSpan.FromDays(7);
    public TimeSpan SelfVoidWindow { get; set; } = TimeSpan.FromMinutes(30);
}

/// <summary>호출자 (로그인한 사용자)</summary>
public sealed record Actor(int UserId, string PlantCode, Guid? SessionId, Guid? DeviceId, IReadOnlySet<string> Roles)
{
    public bool IsManager => Roles.Contains(Contracts.Roles.QaManager) || Roles.Contains(Contracts.Roles.SysAdmin);
}

/// <summary>호출자에게 그대로 보여 줄 수 있는 업무 오류</summary>
public sealed class ApiException(int status, string code, string message, IDictionary<string, string[]>? errors = null)
    : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public IDictionary<string, string[]>? Errors { get; } = errors;

    public static ApiException Validation(string field, string message)
        => new(400, ApiErrorCodes.Validation, message, new Dictionary<string, string[]> { [field] = [message] });

    public static ApiException NotFound(string what) => new(404, ApiErrorCodes.NotFound, $"{what} not found.");
    public static ApiException Forbidden(string message) => new(403, ApiErrorCodes.Forbidden, message);
    public static ApiException Conflict(string message) => new(409, ApiErrorCodes.Conflict, message);
}

/// <summary>데모 시계. 실제 시각을 쓴다 (스냅샷을 7일 단위로 옮겨 "지금"에 맞춘다)</summary>
public sealed class DemoClock
{
    /// <summary>시험용: 시계를 앞당겨 스냅샷이 오래된 경우(이어 채우기 최대 7일)를 재현한다. 주소에 ?fastforward=일수</summary>
    public TimeSpan Offset { get; set; }

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow + Offset;
}

/// <summary>UTC 시각 → 공장 현지 교대·생산일자 (생산일자는 교대 시작일 기준)</summary>
public sealed class PlantCalendar(DemoDb db)
{
    private TimeZoneInfo? _zone;

    public TimeZoneInfo Zone => _zone ??= TimeZoneInfo.FindSystemTimeZoneById(db.Plant.TimeZoneId);

    public ShiftNow Resolve(DateTimeOffset instant)
    {
        var local = TimeZoneInfo.ConvertTime(instant, Zone);
        var date = DateOnly.FromDateTime(local.DateTime);
        var time = local.TimeOfDay;
        var shifts = db.Shifts.Where(s => s.IsActive).OrderBy(s => s.DisplayOrder).ToList();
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
        return new ShiftNow(shifts.Count > 0 ? shifts[0].ShiftCode : "DAY", date);
    }

    public Task<ShiftNow> ResolveAsync(string plantCode, DateTimeOffset instant, CancellationToken ct) => Task.FromResult(Resolve(instant));

    /// <summary>현지 날짜 + 시각 → UTC</summary>
    public DateTimeOffset LocalToUtc(DateOnly date, TimeSpan time)
    {
        var local = date.ToDateTime(TimeOnly.MinValue).Add(time);
        return new DateTimeOffset(local, Zone.GetUtcOffset(local));
    }

    public DateTime ToLocal(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, Zone).DateTime;
}

internal static class Dec
{
    public static decimal? Of(double? v) => v is null || double.IsNaN(v.Value) || double.IsInfinity(v.Value) ? null : Math.Round((decimal)v.Value, 6);

    public static decimal Of(double v) => Of((double?)v) ?? 0m;
}
