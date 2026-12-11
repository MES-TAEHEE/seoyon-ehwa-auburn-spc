namespace SEau.Spc.Biometrics;

public enum AuthMethod : byte
{
    Fingerprint = 1,
    Pin = 2,
    Password = 3,
}

public enum AuthOutcome : byte
{
    Identified = 1,
    NoMatch = 2,
    Ambiguous = 3,
    CaptureFailed = 4,
    Cancelled = 5,
    ReaderUnavailable = 6,
    TemplateCacheExpired = 7,
    FallbackRequired = 8,
}

/// <summary>
/// 인증 시도 1건. 성공·실패 모두 기록해 서버 sec.AuthEvent 로 보낸다.
/// EventId 는 기기에서 생성해 오프라인 재전송 시 중복 적재를 막는다.
/// </summary>
public sealed record AuthEvent(
    Guid EventId,
    DateTimeOffset OccurredAt,
    string DeviceId,
    AuthMethod Method,
    AuthOutcome Outcome,
    int? UserId,
    int? Score,
    string? ReaderId,
    string? Detail);

/// <summary>인증 이벤트 저장소. MAUI 에서는 오프라인 큐 → 서버 API 로 전송한다.</summary>
public interface IAuthEventSink
{
    Task WriteAsync(AuthEvent authEvent, CancellationToken cancellationToken = default);
}

public sealed class NullAuthEventSink : IAuthEventSink
{
    public static readonly NullAuthEventSink Instance = new();

    public Task WriteAsync(AuthEvent authEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
