namespace SEau.Spc.Biometrics;

/// <summary>ISO/IEC 19794-2 손가락 위치 코드.</summary>
public enum FingerPosition : byte
{
    Unknown = 0,
    RightThumb = 1, RightIndex = 2, RightMiddle = 3, RightRing = 4, RightLittle = 5,
    LeftThumb = 6, LeftIndex = 7, LeftMiddle = 8, LeftRing = 9, LeftLittle = 10,
}

/// <summary>템플릿 형식. 벤더 교체에 대비해 ISO 형식을 기본으로 한다.</summary>
public enum TemplateFormat : byte
{
    Iso19794_2 = 1,
    Ansi378 = 2,
    Vendor = 99,
}

public enum ReaderTransport : byte
{
    Usb = 1,
    Bluetooth = 2,
    BuiltIn = 3,
    Simulated = 9,
}

public enum ReaderState
{
    Disconnected,
    Connecting,
    Ready,
    Capturing,
    Error,
}

/// <summary>지문 템플릿(특징점). 이미지가 아니다.</summary>
public sealed record FingerprintTemplate(
    byte[] Data,
    TemplateFormat Format,
    int Quality,
    FingerPosition Finger = FingerPosition.Unknown);

/// <summary>서버에서 등록·승인되어 기기로 동기화된 템플릿. 화면 표시용 이름을 함께 가진다.</summary>
public sealed record EnrolledTemplate(
    Guid TemplateId,
    int UserId,
    string EmployeeNo,
    string DisplayName,
    FingerprintTemplate Template);

public sealed record ReaderInfo(
    string ReaderId,
    string DisplayName,
    ReaderTransport Transport,
    string? Vendor = null,
    string? Model = null,
    string? SerialNumber = null);

public sealed record CaptureOptions
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>0~100. 이 값 미만이면 LowQuality로 실패 처리.</summary>
    public int MinQuality { get; init; } = 40;
}

public enum CaptureStatus
{
    Ok,
    Timeout,
    LowQuality,
    Cancelled,
    NotConnected,
    DeviceError,
}

public sealed record CaptureResult(CaptureStatus Status, FingerprintTemplate? Template = null, string? Message = null)
{
    public bool IsSuccess => Status == CaptureStatus.Ok && Template is not null;

    public static CaptureResult Ok(FingerprintTemplate template) => new(CaptureStatus.Ok, template);
    public static CaptureResult Fail(CaptureStatus status, string? message = null) => new(status, null, message);
}

public sealed class ReaderStateChangedEventArgs(ReaderState previous, ReaderState current, string? message = null) : EventArgs
{
    public ReaderState Previous { get; } = previous;
    public ReaderState Current { get; } = current;
    public string? Message { get; } = message;
}
