using SEau.Spc.Demo.Data;

namespace SEau.Spc.Demo.Services;

/// <summary>
/// 기기 차단·해제 (FR-TB-01: 분실 시 차단). Infrastructure/DeviceService.cs 의 메모리판.
/// 웹 관리 화면이 쓰는 Block/Unblock 만 옮겼다 (등록·기기 인증·heartbeat 는 브라우저 데모에 없다).
/// </summary>
public sealed class DeviceService(DemoDb db, DemoClock clock)
{
    /// <summary>분실·도난 기기 차단. 그 기기의 열린 세션도 모두 종료한다</summary>
    public Task BlockAsync(Actor actor, Guid deviceId, string reason, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw ApiException.Validation(nameof(reason), "Reason is required.");
        var now = clock.UtcNow;

        var device = InPlant(actor.PlantCode) ? db.Devices.FirstOrDefault(d => d.DeviceId == deviceId) : null;
        if (device is not null)
        {
            device.IsBlocked = true;
            device.BlockedAt = now;
            device.BlockedReason = reason;
        }
        // 서버도 같은 트랜잭션에서 기기 행 유무와 관계없이 세션을 닫는다
        foreach (var s in db.Sessions.Where(s => s.DeviceId == deviceId && s.EndedAt is null))
        {
            s.EndedAt = now;
            s.EndReason = "FORCED";
        }
        if (device is null)
            throw ApiException.NotFound("Device");
        return Task.CompletedTask;
    }

    public Task UnblockAsync(Actor actor, Guid deviceId, CancellationToken ct)
    {
        var device = (InPlant(actor.PlantCode) ? db.Devices.FirstOrDefault(d => d.DeviceId == deviceId) : null)
            ?? throw ApiException.NotFound("Device");
        device.IsBlocked = false;
        device.BlockedAt = null;
        device.BlockedReason = null;
        // 서버는 기기 키(DeviceKeyHash)도 지워 재등록을 요구한다. 데모에는 기기 키가 없다
        return Task.CompletedTask;
    }

    private bool InPlant(string plantCode) => string.Equals(plantCode, db.Plant.PlantCode, StringComparison.OrdinalIgnoreCase);
}
