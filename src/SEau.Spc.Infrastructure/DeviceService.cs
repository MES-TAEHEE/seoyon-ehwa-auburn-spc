using System.Security.Cryptography;
using Dapper;
using SEau.Spc.Contracts;

namespace SEau.Spc.Infrastructure;

/// <summary>
/// 태블릿·PDA 등록·인증·차단 (FR-TB-01: 회사 지급 기기만, 분실 시 차단).
/// 기기는 등록 때 받은 키를 매 요청 헤더로 보낸다.
/// </summary>
public sealed class DeviceService(SqlConnectionFactory db, TimeProvider clock)
{
    private static readonly HashSet<string> Types = [DeviceTypes.Tablet, DeviceTypes.Pda, DeviceTypes.Pc, DeviceTypes.Tv];

    public async Task<DeviceRegisterResponse> RegisterAsync(Actor actor, DeviceRegisterRequest request, CancellationToken ct)
    {
        if (request.DeviceId == Guid.Empty)
            throw ApiException.Validation(nameof(request.DeviceId), "DeviceId is required.");
        if (!Types.Contains(request.DeviceType))
            throw ApiException.Validation(nameof(request.DeviceType), "Unknown device type.");
        if (string.IsNullOrWhiteSpace(request.DeviceName) || request.DeviceName.Length > 100)
            throw ApiException.Validation(nameof(request.DeviceName), "Device name is required (max 100).");

        var (key, hash) = DeviceKeys.Create();
        await using var conn = await db.OpenAsync(ct);
        var existing = await conn.QuerySingleOrDefaultAsync<DeviceRow>(new CommandDefinition(
            "SELECT DeviceId, PlantCode, DeviceType, DeviceName, IsBlocked FROM sec.Device WHERE DeviceId = @id", new { id = request.DeviceId }, cancellationToken: ct));

        if (existing is { } e)
        {
            if (e.PlantCode != actor.PlantCode)
                throw ApiException.Forbidden("Device belongs to another plant.");
            if (e.IsBlocked)
                throw ApiException.Conflict("Device is blocked. Unblock it first.");
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE sec.Device
                SET DeviceType = @DeviceType, DeviceName = @DeviceName, Model = @Model, SerialNo = @SerialNo, AppVersion = @AppVersion,
                    DeviceKeyHash = @hash, DeviceKeyIssuedAt = @now, RegisteredBy = @userId
                WHERE DeviceId = @DeviceId
                """, new { request.DeviceId, request.DeviceType, request.DeviceName, request.Model, request.SerialNo, request.AppVersion, hash, now = Db.Utc(clock.GetUtcNow()), userId = actor.UserId },
                cancellationToken: ct));
        }
        else
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT sec.Device (DeviceId, PlantCode, DeviceType, DeviceName, Model, SerialNo, AppVersion, RegisteredBy, DeviceKeyHash, DeviceKeyIssuedAt)
                VALUES (@DeviceId, @plant, @DeviceType, @DeviceName, @Model, @SerialNo, @AppVersion, @userId, @hash, @now)
                """, new { request.DeviceId, plant = actor.PlantCode, request.DeviceType, request.DeviceName, request.Model, request.SerialNo, request.AppVersion, userId = actor.UserId, hash, now = Db.Utc(clock.GetUtcNow()) },
                cancellationToken: ct));
        }

        return new DeviceRegisterResponse(request.DeviceId, key);
    }

    /// <summary>헤더 값으로 기기를 확인한다. 키 불일치·미등록이면 null, 차단이면 예외</summary>
    public async Task<DeviceActor?> AuthenticateAsync(Guid deviceId, string key, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<DeviceRow>(new CommandDefinition("""
            SELECT DeviceId, PlantCode, DeviceType, DeviceName, IsBlocked, DeviceKeyHash FROM sec.Device WHERE DeviceId = @deviceId
            """, new { deviceId }, cancellationToken: ct));
        if (row?.DeviceKeyHash is null || !CryptographicOperations.FixedTimeEquals(row.DeviceKeyHash, DeviceKeys.HashKey(key)))
            return null;
        if (row.IsBlocked)
            throw new ApiException(403, ApiErrorCodes.DeviceBlocked, "This device is blocked. Contact IT.");

        await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE sec.Device SET LastSeenAt = @now WHERE DeviceId = @deviceId AND (LastSeenAt IS NULL OR LastSeenAt < DATEADD(MINUTE, -1, @now))",
            new { deviceId, now = Db.Utc(clock.GetUtcNow()) }, cancellationToken: ct));
        return new DeviceActor(row.DeviceId, row.PlantCode, row.DeviceType, row.DeviceName);
    }

    public async Task<DeviceStatus> HeartbeatAsync(DeviceActor device, DeviceHeartbeatRequest request, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var now = clock.GetUtcNow();
        await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE sec.Device SET LastSeenAt = @now, AppVersion = COALESCE(@appVersion, AppVersion) WHERE DeviceId = @deviceId",
            new { deviceId = device.DeviceId, appVersion = request.AppVersion, now = Db.Utc(now) }, cancellationToken: ct));
        return new DeviceStatus(device.DeviceId, device.DeviceName, device.DeviceType, false, now);
    }

    /// <summary>분실·도난 기기 차단. 그 기기의 열린 세션도 모두 종료한다</summary>
    public async Task BlockAsync(Actor actor, Guid deviceId, string reason, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw ApiException.Validation(nameof(reason), "Reason is required.");
        await using var conn = await db.OpenAsync(ct);
        var now = Db.Utc(clock.GetUtcNow());
        var n = await Db.InTransactionAsync(conn, async tx =>
        {
            var updated = await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE sec.Device SET IsBlocked = 1, BlockedAt = @now, BlockedReason = @reason
                WHERE DeviceId = @deviceId AND PlantCode = @plant
                """, new { deviceId, reason, now, plant = actor.PlantCode }, tx, cancellationToken: ct));
            await conn.ExecuteAsync(new CommandDefinition(
                "UPDATE sec.LoginSession SET EndedAt = @now, EndReason = 'FORCED' WHERE DeviceId = @deviceId AND EndedAt IS NULL",
                new { deviceId, now }, tx, cancellationToken: ct));
            return updated;
        });
        if (n == 0)
            throw ApiException.NotFound("Device");
    }

    public async Task UnblockAsync(Actor actor, Guid deviceId, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var n = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE sec.Device SET IsBlocked = 0, BlockedAt = NULL, BlockedReason = NULL, DeviceKeyHash = NULL
            WHERE DeviceId = @deviceId AND PlantCode = @plant
            """, new { deviceId, plant = actor.PlantCode }, cancellationToken: ct));
        if (n == 0)
            throw ApiException.NotFound("Device");
        // 키를 지웠으므로 차단 해제 후에는 관리자가 다시 등록해야 한다
    }

    private sealed class DeviceRow
    {
        public Guid DeviceId { get; set; }
        public string PlantCode { get; set; } = "";
        public string DeviceType { get; set; } = "";
        public string DeviceName { get; set; } = "";
        public bool IsBlocked { get; set; }
        public byte[]? DeviceKeyHash { get; set; }
    }
}
