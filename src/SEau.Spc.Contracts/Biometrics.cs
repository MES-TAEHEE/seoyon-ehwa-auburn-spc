namespace SEau.Spc.Contracts;

public static class ConsentDecisions
{
    public const string Granted = "GRANTED";
    public const string Declined = "DECLINED";
    public const string Withdrawn = "WITHDRAWN";
}

/// <summary>생체정보 동의 기록. 관리자가 서명 문서를 확인한 뒤 입력한다.</summary>
public sealed record ConsentRequest(
    int UserId,
    string Decision,
    string ConsentVersion,
    DateTimeOffset DecidedAt,
    string? DocumentRef,
    string? Note);

public sealed record ConsentResponse(long ConsentId);

/// <summary>
/// 지문 등록. 템플릿은 ISO/IEC 19794-2 등 특징점 데이터(Base64)만 보낸다. 이미지는 보내지 않는다.
/// 같은 손가락에 활성 템플릿이 있으면 폐기하고 새로 등록한다.
/// </summary>
public sealed record EnrollRequest(
    int UserId,
    int FingerPosition,
    int TemplateFormat,
    int Quality,
    string TemplateBase64,
    string? ReaderVendor,
    string? ReaderModel);

public sealed record EnrollResponse(Guid TemplateId);

public sealed record RevokeTemplateRequest(string Reason);

/// <summary>기기 동기화용 템플릿. 전송 구간은 HTTPS, 기기는 받은 뒤 자체 키로 다시 암호화해 저장한다.</summary>
public sealed record SyncTemplate(
    Guid TemplateId,
    int UserId,
    string EmployeeNo,
    string DisplayName,
    int FingerPosition,
    int TemplateFormat,
    int Quality,
    string TemplateBase64);

public sealed record TemplateSyncResponse(DateTimeOffset SyncedAt, IReadOnlyList<SyncTemplate> Templates);

/// <summary>기기에서 쌓인 인증 이벤트 일괄 업로드 (오프라인 큐 포함). EventGuid 로 중복 제거.</summary>
public sealed record AuthEventDto(
    Guid EventGuid,
    DateTimeOffset OccurredAt,
    int Method,
    int Outcome,
    int? UserId,
    int? Score,
    string? ReaderId,
    string? Detail);

public sealed record AuthEventUploadRequest(IReadOnlyList<AuthEventDto> Events);

public sealed record AuthEventUploadResponse(int Accepted, int Duplicates);
