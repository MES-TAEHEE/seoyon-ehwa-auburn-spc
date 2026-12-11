namespace SEau.Spc.Contracts;

/// <summary>
/// API 오류 코드. 응답은 RFC 7807 ProblemDetails 이고 확장 필드 "code" 에 이 값이 들어간다.
/// 앱은 code 로 다국어 메시지를 고른다.
/// </summary>
public static class ApiErrorCodes
{
    public const string Validation = "validation";
    public const string InvalidCredentials = "invalid_credentials";
    public const string AccountLocked = "account_locked";
    public const string DeviceBlocked = "device_blocked";
    public const string DeviceUnknown = "device_unknown";
    public const string Replay = "replay";
    public const string NotFound = "not_found";
    public const string Forbidden = "forbidden";
    public const string Conflict = "conflict";
    public const string OutOfSpecNotConfirmed = "out_of_spec_not_confirmed";
    public const string ReasonRequired = "reason_required";
    public const string AuditRule = "audit_rule";
}
