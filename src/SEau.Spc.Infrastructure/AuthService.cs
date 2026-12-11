using Dapper;
using Microsoft.Data.SqlClient;
using SEau.Spc.Contracts;

namespace SEau.Spc.Infrastructure;

/// <summary>로그인으로 열린 세션. 웹 호스트가 이것으로 JWT 를 만든다.</summary>
public sealed record SessionGrant(Guid SessionId, string PlantCode, Guid? DeviceId, UserInfo User, bool MustChangePin, int Method);

/// <summary>
/// PIN·지문 로그인, 세션 종료, PIN 관리.
/// 모든 시도는 sec.AuthEvent 에 남기고, 성공하면 sec.LoginSession 을 연다 (측정 레코드가 SessionId 를 참조).
/// 코드값은 012 스크립트와 같다: Method 1=지문 2=PIN, Outcome 1=Identified 20=PinAccepted 21=PinRejected 22=Locked
/// </summary>
public sealed class AuthService(SqlConnectionFactory db, SpcOptions options, TimeProvider clock)
{
    private const int MethodFingerprint = 1;
    private const int MethodPin = 2;
    private const int OutcomeIdentified = 1;
    private const int OutcomePinAccepted = 20;
    private const int OutcomePinRejected = 21;
    private const int OutcomeLocked = 22;

    public async Task<SessionGrant> LoginWithPinAsync(PinLoginRequest request, DeviceActor? device, CancellationToken ct)
    {
        var plant = device?.PlantCode ?? options.PlantCode;
        var employeeNo = request.EmployeeNo?.Trim() ?? "";
        var now = clock.GetUtcNow();
        await using var conn = await db.OpenAsync(ct);

        var row = await conn.QuerySingleOrDefaultAsync<CredentialRow>(new CommandDefinition("""
            SELECT u.UserId, c.Salt, c.Hash, c.Iterations, c.FailedCount, c.LockedUntil, c.MustChange
            FROM sec.AppUser AS u
            LEFT JOIN sec.UserCredential AS c ON c.UserId = u.UserId AND c.CredentialType = 'PIN'
            WHERE u.PlantCode = @plant AND u.EmployeeNo = @employeeNo AND u.IsActive = 1
            """, new { plant, employeeNo }, cancellationToken: ct));

        if (row is null || row.Hash is null || row.Salt is null)
        {
            await WriteEventAsync(conn, null, plant, device?.DeviceId, now, MethodPin, OutcomePinRejected, row?.UserId, null, null, null, "unknown user or no PIN", ct);
            throw InvalidCredentials();
        }

        if (row.LockedUntil is { } lockedUntil && Db.FromUtc(lockedUntil) > now)
        {
            await WriteEventAsync(conn, null, plant, device?.DeviceId, now, MethodPin, OutcomeLocked, row.UserId, null, null, null, null, ct);
            throw new ApiException(423, ApiErrorCodes.AccountLocked, "Too many failed attempts. Try again later or ask a QA manager.");
        }

        if (!PinHasher.Verify(request.Pin ?? "", row.Salt, row.Hash, row.Iterations))
        {
            var failed = row.FailedCount + 1;
            var lockNow = failed >= options.PinMaxFailures;
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE sec.UserCredential
                SET FailedCount = @failedCount, LockedUntil = @lockedUntil
                WHERE UserId = @userId AND CredentialType = 'PIN'
                """, new
            {
                failedCount = lockNow ? 0 : failed,
                lockedUntil = lockNow ? Db.Utc(now + options.PinLockout) : (DateTime?)null,
                userId = row.UserId,
            }, cancellationToken: ct));
            await WriteEventAsync(conn, null, plant, device?.DeviceId, now, MethodPin, lockNow ? OutcomeLocked : OutcomePinRejected,
                row.UserId, null, null, null, $"failure {failed}", ct);
            throw lockNow
                ? new ApiException(423, ApiErrorCodes.AccountLocked, "Too many failed attempts. Try again later or ask a QA manager.")
                : InvalidCredentials();
        }

        return await Db.InTransactionAsync(conn, async tx =>
        {
            await conn.ExecuteAsync(new CommandDefinition(
                "UPDATE sec.UserCredential SET FailedCount = 0, LockedUntil = NULL WHERE UserId = @userId AND CredentialType = 'PIN'",
                new { userId = row.UserId }, tx, cancellationToken: ct));
            var sessionId = await OpenSessionAsync(conn, tx, plant, row.UserId, device?.DeviceId, MethodPin, now, ct);
            await WriteEventAsync(conn, tx, plant, device?.DeviceId, now, MethodPin, OutcomePinAccepted, row.UserId, sessionId, null, null, null, ct);
            var user = await LoadUserAsync(conn, tx, row.UserId, ct);
            return new SessionGrant(sessionId, plant, device?.DeviceId, user, row.MustChange, MethodPin);
        });
    }

    /// <summary>
    /// 기기가 지문 1:N 식별에 성공한 뒤 세션을 연다. 서버는 다음을 확인한다:
    /// 기기 인증(호출 전 웹 호스트가 확인) · 이벤트 1회성 · 시각 오차 · 그 템플릿이 지금도 동기화 대상(동의 유효·미폐기)인지
    /// </summary>
    public async Task<SessionGrant> LoginWithFingerprintAsync(FingerprintLoginRequest request, DeviceActor device, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if ((now - request.OccurredAt).Duration() > options.FingerprintLoginMaxSkew)
            throw ApiException.Validation(nameof(request.OccurredAt), "Fingerprint result is too old. Scan again.");

        await using var conn = await db.OpenAsync(ct);

        var replay = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM sec.AuthEvent WHERE EventGuid = @eventGuid", new { eventGuid = request.EventGuid }, cancellationToken: ct));
        if (replay > 0)
            throw new ApiException(409, ApiErrorCodes.Replay, "This fingerprint result was already used.");

        var valid = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM sec.vSyncableFingerprintTemplate
            WHERE TemplateId = @templateId AND UserId = @userId AND PlantCode = @plant
            """, new { templateId = request.TemplateId, userId = request.UserId, plant = device.PlantCode }, cancellationToken: ct));
        if (valid == 0)
            throw new ApiException(401, ApiErrorCodes.InvalidCredentials, "Fingerprint is not registered or consent is not active. Use PIN.");

        try
        {
            return await Db.InTransactionAsync(conn, async tx =>
            {
                var sessionId = await OpenSessionAsync(conn, tx, device.PlantCode, request.UserId, device.DeviceId, MethodFingerprint, now, ct);
                await WriteEventAsync(conn, tx, device.PlantCode, device.DeviceId, request.OccurredAt, MethodFingerprint, OutcomeIdentified,
                    request.UserId, sessionId, request.Score, request.ReaderId, null, ct, request.EventGuid);
                var user = await LoadUserAsync(conn, tx, request.UserId, ct);
                return new SessionGrant(sessionId, device.PlantCode, device.DeviceId, user, false, MethodFingerprint);
            });
        }
        catch (SqlException ex) when (Db.IsUniqueViolation(ex))
        {
            throw new ApiException(409, ApiErrorCodes.Replay, "This fingerprint result was already used.");
        }
    }

    public async Task EndSessionAsync(Guid sessionId, string reason, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE sec.LoginSession SET EndedAt = @now, EndReason = @reason
            WHERE SessionId = @sessionId AND EndedAt IS NULL
            """, new { sessionId, reason, now = Db.Utc(clock.GetUtcNow()) }, cancellationToken: ct));
    }

    /// <summary>JWT 검증 시 호출: 세션이 열려 있고, 사용자가 활성이고, 기기가 차단되지 않았는지</summary>
    public async Task<bool> IsSessionActiveAsync(Guid sessionId, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var ok = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*)
            FROM sec.LoginSession AS s
            JOIN sec.AppUser AS u ON u.UserId = s.UserId AND u.IsActive = 1
            LEFT JOIN sec.Device AS d ON d.DeviceId = s.DeviceId
            WHERE s.SessionId = @sessionId AND s.EndedAt IS NULL AND ISNULL(d.IsBlocked, 0) = 0
            """, new { sessionId }, cancellationToken: ct));
        if (ok > 0)
        {
            await conn.ExecuteAsync(new CommandDefinition(
                "UPDATE sec.LoginSession SET LastActivityAt = @now WHERE SessionId = @sessionId AND (LastActivityAt IS NULL OR LastActivityAt < DATEADD(MINUTE, -1, @now))",
                new { sessionId, now = Db.Utc(clock.GetUtcNow()) }, cancellationToken: ct));
        }
        return ok > 0;
    }

    public async Task<UserInfo> GetUserAsync(int userId, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        return await LoadUserAsync(conn, null, userId, ct);
    }

    public async Task ChangePinAsync(Actor actor, ChangePinRequest request, CancellationToken ct)
    {
        if (PinHasher.Validate(request.NewPin) is { } problem)
            throw ApiException.Validation(nameof(request.NewPin), problem);

        await using var conn = await db.OpenAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<CredentialRow>(new CommandDefinition("""
            SELECT UserId, Salt, Hash, Iterations, FailedCount, LockedUntil, MustChange
            FROM sec.UserCredential WHERE UserId = @userId AND CredentialType = 'PIN'
            """, new { userId = actor.UserId }, cancellationToken: ct));
        if (row?.Hash is null || row.Salt is null || !PinHasher.Verify(request.CurrentPin ?? "", row.Salt, row.Hash, row.Iterations))
            throw InvalidCredentials();
        if (request.NewPin == request.CurrentPin)
            throw ApiException.Validation(nameof(request.NewPin), "New PIN must be different.");

        await UpsertPinAsync(conn, actor.UserId, request.NewPin, mustChange: false, ct);
    }

    /// <summary>관리자가 PIN 을 설정·초기화한다 (사용자는 다음 로그인 때 변경)</summary>
    public async Task SetPinAsync(Actor actor, int userId, SetPinRequest request, CancellationToken ct)
    {
        if (PinHasher.Validate(request.NewPin) is { } problem)
            throw ApiException.Validation(nameof(request.NewPin), problem);

        await using var conn = await db.OpenAsync(ct);
        var exists = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM sec.AppUser WHERE UserId = @userId AND PlantCode = @plant",
            new { userId, plant = actor.PlantCode }, cancellationToken: ct));
        if (exists == 0)
            throw ApiException.NotFound("User");
        await UpsertPinAsync(conn, userId, request.NewPin, mustChange: true, ct);
    }

    internal static async Task UpsertPinAsync(SqlConnection conn, int userId, string pin, bool mustChange, CancellationToken ct)
    {
        var (salt, hash, iterations) = PinHasher.Hash(pin);
        await conn.ExecuteAsync(new CommandDefinition("""
            MERGE sec.UserCredential AS t
            USING (SELECT @userId AS UserId, 'PIN' AS CredentialType) AS s
               ON t.UserId = s.UserId AND t.CredentialType = s.CredentialType
            WHEN MATCHED THEN UPDATE SET Algorithm = @algorithm, Iterations = @iterations, Salt = @salt, Hash = @hash,
                 UpdatedAt = SYSUTCDATETIME(), MustChange = @mustChange, FailedCount = 0, LockedUntil = NULL
            WHEN NOT MATCHED THEN INSERT (UserId, CredentialType, Algorithm, Iterations, Salt, Hash, MustChange)
                 VALUES (@userId, 'PIN', @algorithm, @iterations, @salt, @hash, @mustChange);
            """, new { userId, algorithm = PinHasher.Algorithm, iterations, salt, hash, mustChange }, cancellationToken: ct));
    }

    private static async Task<Guid> OpenSessionAsync(SqlConnection conn, SqlTransaction tx, string plant, int userId, Guid? deviceId, int method, DateTimeOffset now, CancellationToken ct)
    {
        var sessionId = Guid.NewGuid();
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT sec.LoginSession (SessionId, PlantCode, UserId, DeviceId, Method, StartedAt, LastActivityAt)
            VALUES (@sessionId, @plant, @userId, @deviceId, @method, @now, @now)
            """, new { sessionId, plant, userId, deviceId, method, now = Db.Utc(now) }, tx, cancellationToken: ct));
        return sessionId;
    }

    private static Task WriteEventAsync(SqlConnection conn, SqlTransaction? tx, string plant, Guid? deviceId, DateTimeOffset occurredAt,
        int method, int outcome, int? userId, Guid? sessionId, int? score, string? readerId, string? detail, CancellationToken ct, Guid? eventGuid = null)
        => conn.ExecuteAsync(new CommandDefinition("""
            INSERT sec.AuthEvent (EventGuid, PlantCode, DeviceId, OccurredAt, Method, Outcome, UserId, SessionId, MatchScore, ReaderId, Detail)
            VALUES (@eventGuid, @plant, @deviceId, @occurredAt, @method, @outcome, @userId, @sessionId, @score, @readerId, @detail)
            """, new
        {
            eventGuid = eventGuid ?? Guid.NewGuid(),
            plant,
            deviceId,
            occurredAt = Db.Utc(occurredAt),
            method,
            outcome,
            userId,
            sessionId,
            score,
            readerId,
            detail,
        }, tx, cancellationToken: ct));

    private static async Task<UserInfo> LoadUserAsync(SqlConnection conn, SqlTransaction? tx, int userId, CancellationToken ct)
    {
        var u = await conn.QuerySingleOrDefaultAsync<UserRow>(new CommandDefinition("""
            SELECT UserId, EmployeeNo, DisplayName, DisplayNameLocal, PreferredLanguage FROM sec.AppUser WHERE UserId = @userId
            """, new { userId }, tx, cancellationToken: ct)) ?? throw ApiException.NotFound("User");
        var roles = (await conn.QueryAsync<string>(new CommandDefinition(
            "SELECT RoleCode FROM sec.UserRole WHERE UserId = @userId ORDER BY RoleCode", new { userId }, tx, cancellationToken: ct))).ToList();
        return new UserInfo(u.UserId, u.EmployeeNo, u.DisplayName, u.DisplayNameLocal, u.PreferredLanguage, roles);
    }

    private static ApiException InvalidCredentials()
        => new(401, ApiErrorCodes.InvalidCredentials, "Employee number or PIN is incorrect.");

    private sealed class CredentialRow
    {
        public int UserId { get; set; }
        public byte[]? Salt { get; set; }
        public byte[]? Hash { get; set; }
        public int Iterations { get; set; }
        public int FailedCount { get; set; }
        public DateTime? LockedUntil { get; set; }
        public bool MustChange { get; set; }
    }

    private sealed class UserRow
    {
        public int UserId { get; set; }
        public string EmployeeNo { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string? DisplayNameLocal { get; set; }
        public string PreferredLanguage { get; set; } = "en";
    }
}
