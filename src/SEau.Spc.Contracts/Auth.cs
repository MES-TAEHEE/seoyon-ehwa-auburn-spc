namespace SEau.Spc.Contracts;

/// <summary>API 경로·헤더 상수. 앱(HttpClient)과 서버가 같이 쓴다.</summary>
public static class ApiHeaders
{
    /// <summary>등록된 기기 ID (sec.Device.DeviceId)</summary>
    public const string DeviceId = "X-Device-Id";

    /// <summary>기기 등록 시 한 번 발급되는 기기 비밀값. 서버는 해시만 저장한다.</summary>
    public const string DeviceKey = "X-Device-Key";
}

public static class Roles
{
    public const string Inspector = "INSPECTOR";
    public const string QaManager = "QA_MANAGER";
    public const string SysAdmin = "SYS_ADMIN";
    public const string Viewer = "VIEWER";
    public const string Kiosk = "KIOSK";
}

/// <summary>사번 + PIN 로그인. 태블릿에서 호출하면 기기 헤더도 함께 보낸다.</summary>
public sealed record PinLoginRequest(string EmployeeNo, string Pin);

/// <summary>
/// 기기에서 지문으로 1:N 식별한 결과로 세션을 연다. 기기 인증 헤더 필수.
/// EventGuid 는 기기가 만든 인증 이벤트 ID — 한 번만 사용할 수 있다(재전송 공격 방지).
/// </summary>
public sealed record FingerprintLoginRequest(
    Guid EventGuid,
    int UserId,
    Guid TemplateId,
    int Score,
    DateTimeOffset OccurredAt,
    string? ReaderId);

public sealed record UserInfo(
    int UserId,
    string EmployeeNo,
    string DisplayName,
    string? DisplayNameLocal,
    string PreferredLanguage,
    IReadOnlyList<string> Roles);

public sealed record LoginResponse(
    string AccessToken,
    DateTimeOffset ExpiresAt,
    Guid SessionId,
    UserInfo User,
    bool MustChangePin);

public sealed record ChangePinRequest(string CurrentPin, string NewPin);

/// <summary>관리자가 사용자 PIN 을 (재)설정한다. 사용자는 다음 로그인 때 바꿔야 한다.</summary>
public sealed record SetPinRequest(string NewPin);
