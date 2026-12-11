using Dapper;
using Microsoft.Data.SqlClient;
using SEau.Spc.Contracts;

namespace SEau.Spc.Infrastructure;

/// <summary>
/// 생체 동의·지문 등록·기기 동기화·인증 이벤트 수집. 설계: docs/design/02-fingerprint.md
/// - 동의(GRANTED) 없이 등록 불가, 철회하면 동기화 대상에서 즉시 빠진다(sec.vSyncableFingerprintTemplate)
/// - 서버 보관 템플릿은 TemplateProtector 로 암호화, 기기 전송은 HTTPS 위에서 평문 템플릿(특징점)만
/// </summary>
public sealed class BiometricService(SqlConnectionFactory db, TemplateProtector protector, TimeProvider clock)
{
    private const int MaxTemplateBytes = 16 * 1024;
    private const int MaxEventsPerUpload = 500;
    private static readonly HashSet<string> Decisions = [ConsentDecisions.Granted, ConsentDecisions.Declined, ConsentDecisions.Withdrawn];
    private static readonly HashSet<int> Formats = [1, 2, 99];
    private static readonly HashSet<int> Outcomes = [1, 2, 3, 4, 5, 6, 7, 8, 20, 21, 22];

    public async Task<ConsentResponse> RecordConsentAsync(Actor actor, ConsentRequest request, CancellationToken ct)
    {
        if (!Decisions.Contains(request.Decision))
            throw ApiException.Validation(nameof(request.Decision), "Decision must be GRANTED, DECLINED or WITHDRAWN.");
        if (string.IsNullOrWhiteSpace(request.ConsentVersion))
            throw ApiException.Validation(nameof(request.ConsentVersion), "Consent form version is required.");
        if (request.DecidedAt > clock.GetUtcNow().AddMinutes(5))
            throw ApiException.Validation(nameof(request.DecidedAt), "Decision time cannot be in the future.");

        await using var conn = await db.OpenAsync(ct);
        await EnsureUserInPlantAsync(conn, request.UserId, actor.PlantCode, ct);
        var id = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT sec.BiometricConsent (UserId, ConsentVersion, Decision, DecidedAt, RecordedBy, DocumentRef, Note)
            OUTPUT inserted.ConsentId
            VALUES (@UserId, @ConsentVersion, @Decision, @decidedAt, @recordedBy, @DocumentRef, @Note)
            """, new { request.UserId, request.ConsentVersion, request.Decision, decidedAt = Db.Utc(request.DecidedAt), recordedBy = actor.UserId, request.DocumentRef, request.Note },
            cancellationToken: ct));
        return new ConsentResponse(id);
    }

    public async Task<EnrollResponse> EnrollAsync(Actor actor, EnrollRequest request, CancellationToken ct)
    {
        if (request.FingerPosition is < 1 or > 10)
            throw ApiException.Validation(nameof(request.FingerPosition), "Finger position must be 1-10 (ISO).");
        if (!Formats.Contains(request.TemplateFormat))
            throw ApiException.Validation(nameof(request.TemplateFormat), "Unknown template format.");
        if (request.Quality is < 0 or > 100)
            throw ApiException.Validation(nameof(request.Quality), "Quality must be 0-100.");

        byte[] template;
        try { template = Convert.FromBase64String(request.TemplateBase64 ?? ""); }
        catch (FormatException) { throw ApiException.Validation(nameof(request.TemplateBase64), "Template is not valid Base64."); }
        if (template.Length is 0 or > MaxTemplateBytes)
            throw ApiException.Validation(nameof(request.TemplateBase64), "Template size is invalid.");

        await using var conn = await db.OpenAsync(ct);
        await EnsureUserInPlantAsync(conn, request.UserId, actor.PlantCode, ct);

        var consent = await conn.QuerySingleOrDefaultAsync<ConsentRow>(new CommandDefinition("""
            SELECT TOP (1) ConsentId, Decision FROM sec.BiometricConsent
            WHERE UserId = @userId ORDER BY DecidedAt DESC, ConsentId DESC
            """, new { userId = request.UserId }, cancellationToken: ct));
        if (consent?.Decision != ConsentDecisions.Granted)
            throw ApiException.Conflict("Biometric consent is required before enrollment.");

        var (cipher, keyVersion) = protector.Protect(template);
        var now = Db.Utc(clock.GetUtcNow());

        return await Db.InTransactionAsync(conn, async tx =>
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE sec.FingerprintTemplate
                SET RevokedAt = @now, RevokedBy = @actor, RevokeReason = N'Re-enrolled'
                WHERE UserId = @userId AND FingerPosition = @finger AND RevokedAt IS NULL
                """, new { now, actor = actor.UserId, userId = request.UserId, finger = request.FingerPosition }, tx, cancellationToken: ct));

            var id = await conn.ExecuteScalarAsync<Guid>(new CommandDefinition("""
                INSERT sec.FingerprintTemplate (UserId, FingerPosition, TemplateFormat, Quality, TemplateCipher, KeyVersion,
                                                ReaderVendor, ReaderModel, ConsentId, EnrolledBy, EnrolledDeviceId)
                OUTPUT inserted.TemplateId
                VALUES (@UserId, @FingerPosition, @TemplateFormat, @Quality, @cipher, @keyVersion,
                        @ReaderVendor, @ReaderModel, @consentId, @actor, @deviceId)
                """, new
            {
                request.UserId,
                request.FingerPosition,
                request.TemplateFormat,
                request.Quality,
                cipher,
                keyVersion,
                request.ReaderVendor,
                request.ReaderModel,
                consentId = consent.ConsentId,
                actor = actor.UserId,
                deviceId = actor.DeviceId,
            }, tx, cancellationToken: ct));
            return new EnrollResponse(id);
        });
    }

    public async Task RevokeAsync(Actor actor, Guid templateId, string reason, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw ApiException.Validation(nameof(reason), "Reason is required.");
        await using var conn = await db.OpenAsync(ct);
        var n = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE t SET RevokedAt = @now, RevokedBy = @actor, RevokeReason = @reason
            FROM sec.FingerprintTemplate AS t
            JOIN sec.AppUser AS u ON u.UserId = t.UserId
            WHERE t.TemplateId = @templateId AND t.RevokedAt IS NULL AND u.PlantCode = @plant
            """, new { templateId, reason, actor = actor.UserId, plant = actor.PlantCode, now = Db.Utc(clock.GetUtcNow()) }, cancellationToken: ct));
        if (n == 0)
            throw ApiException.NotFound("Active template");
    }

    /// <summary>기기 1:N 매칭용 전체 템플릿. 기기는 응답을 받아 로컬 캐시를 통째로 교체한다</summary>
    public async Task<TemplateSyncResponse> GetSyncTemplatesAsync(DeviceActor device, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var rows = await conn.QueryAsync<SyncRow>(new CommandDefinition("""
            SELECT TemplateId, UserId, EmployeeNo, DisplayName, FingerPosition, TemplateFormat, Quality, TemplateCipher, KeyVersion
            FROM sec.vSyncableFingerprintTemplate
            WHERE PlantCode = @plant
            ORDER BY UserId, FingerPosition
            """, new { plant = device.PlantCode }, cancellationToken: ct));

        var templates = rows.Select(r => new SyncTemplate(
            r.TemplateId, r.UserId, r.EmployeeNo, r.DisplayName, r.FingerPosition, r.TemplateFormat, r.Quality,
            Convert.ToBase64String(protector.Unprotect(r.TemplateCipher, r.KeyVersion)))).ToList();

        var now = clock.GetUtcNow();
        await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE sec.Device SET LastTemplateSyncAt = @now WHERE DeviceId = @deviceId",
            new { deviceId = device.DeviceId, now = Db.Utc(now) }, cancellationToken: ct));
        return new TemplateSyncResponse(now, templates);
    }

    /// <summary>기기 인증 이벤트 일괄 수신. 같은 EventGuid 는 한 번만 저장(오프라인 재전송 안전)</summary>
    public async Task<AuthEventUploadResponse> UploadAuthEventsAsync(DeviceActor device, AuthEventUploadRequest request, CancellationToken ct)
    {
        var events = request.Events ?? [];
        if (events.Count > MaxEventsPerUpload)
            throw ApiException.Validation(nameof(request.Events), $"At most {MaxEventsPerUpload} events per upload.");
        foreach (var e in events)
        {
            if (e.Method is < 1 or > 3 || !Outcomes.Contains(e.Outcome))
                throw ApiException.Validation(nameof(request.Events), $"Event {e.EventGuid}: unknown method or outcome.");
        }

        await using var conn = await db.OpenAsync(ct);
        var accepted = 0;
        foreach (var e in events)
        {
            // 알 수 없는 사용자 ID 는 NULL 로 저장 (이벤트 자체는 감사 증적으로 남긴다)
            accepted += await conn.ExecuteAsync(new CommandDefinition("""
                INSERT sec.AuthEvent (EventGuid, PlantCode, DeviceId, OccurredAt, Method, Outcome, UserId, MatchScore, ReaderId, Detail)
                SELECT @EventGuid, @plant, @deviceId, @occurredAt, @Method, @Outcome, u.UserId, @Score, LEFT(@ReaderId, 100), LEFT(@Detail, 400)
                FROM (SELECT 1 AS x) AS one
                LEFT JOIN sec.AppUser AS u ON u.UserId = @UserId AND u.PlantCode = @plant
                WHERE NOT EXISTS (SELECT 1 FROM sec.AuthEvent WHERE EventGuid = @EventGuid)
                """, new
            {
                e.EventGuid,
                plant = device.PlantCode,
                deviceId = device.DeviceId,
                occurredAt = Db.Utc(e.OccurredAt),
                e.Method,
                e.Outcome,
                e.UserId,
                e.Score,
                e.ReaderId,
                e.Detail,
            }, cancellationToken: ct));
        }
        return new AuthEventUploadResponse(accepted, events.Count - accepted);
    }

    private static async Task EnsureUserInPlantAsync(SqlConnection conn, int userId, string plant, CancellationToken ct)
    {
        var n = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM sec.AppUser WHERE UserId = @userId AND PlantCode = @plant AND IsActive = 1",
            new { userId, plant }, cancellationToken: ct));
        if (n == 0)
            throw ApiException.NotFound("User");
    }

    private sealed class ConsentRow
    {
        public long ConsentId { get; set; }
        public string Decision { get; set; } = "";
    }

    private sealed class SyncRow
    {
        public Guid TemplateId { get; set; }
        public int UserId { get; set; }
        public string EmployeeNo { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public byte FingerPosition { get; set; }
        public byte TemplateFormat { get; set; }
        public byte Quality { get; set; }
        public byte[] TemplateCipher { get; set; } = [];
        public int KeyVersion { get; set; }
    }
}
