namespace SEau.Spc.Biometrics;

/// <summary>
/// 지문 캡처 장치 1대. USB·Bluetooth·시뮬레이터 구현이 이 인터페이스를 따른다.
/// 벤더 SDK 호출은 구현 클래스 안에만 둔다.
/// </summary>
public interface IFingerprintReader : IAsyncDisposable
{
    ReaderInfo Info { get; }

    ReaderState State { get; }

    event EventHandler<ReaderStateChangedEventArgs>? StateChanged;

    /// <summary>장치 연결(USB 권한 요청, BLE 연결 포함). 성공 시 State=Ready.</summary>
    Task<bool> ConnectAsync(CancellationToken cancellationToken = default);

    Task DisconnectAsync();

    /// <summary>손가락 1회 캡처 후 템플릿 추출. 이미지는 반환하지 않는다.</summary>
    Task<CaptureResult> CaptureAsync(CaptureOptions options, CancellationToken cancellationToken = default);
}

/// <summary>연결 가능한 장치 검색 (USB 열거 / BLE 스캔).</summary>
public interface IFingerprintReaderProvider
{
    ReaderTransport Transport { get; }

    Task<IReadOnlyList<ReaderInfo>> DiscoverAsync(CancellationToken cancellationToken = default);

    IFingerprintReader Create(ReaderInfo reader);
}

/// <summary>템플릿 2개 비교. 벤더 매처를 감싼다. 점수 체계는 벤더마다 다르므로 임계값은 설정으로 둔다.</summary>
public interface IFingerprintMatcher
{
    /// <summary>점수가 높을수록 같은 손가락일 가능성이 높다.</summary>
    int Compare(FingerprintTemplate probe, FingerprintTemplate enrolled);
}

/// <summary>기기에 캐시된 활성 템플릿 (서버와 동기화).</summary>
public interface ITemplateStore
{
    Task<IReadOnlyList<EnrolledTemplate>> GetActiveAsync(CancellationToken cancellationToken = default);

    /// <summary>마지막 서버 동기화 시각(UTC). 한 번도 동기화하지 않았으면 null.</summary>
    Task<DateTimeOffset?> GetLastSyncedAtAsync(CancellationToken cancellationToken = default);
}

/// <summary>현재 활성 리더를 고르는 곳. MAUI 쪽에서 연결된 장치를 관리한다.</summary>
public interface IActiveReaderAccessor
{
    IFingerprintReader? Current { get; }
}
