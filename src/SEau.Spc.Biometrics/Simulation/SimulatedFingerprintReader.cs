using System.Collections.Concurrent;

namespace SEau.Spc.Biometrics.Simulation;

/// <summary>
/// 개발·시연·테스트용 가상 스캐너. 운영 빌드에는 등록하지 않는다.
/// EnqueueCapture 로 다음 캡처 결과를 미리 넣어 두면 순서대로 돌려준다.
/// 큐가 비어 있으면 PresentFinger 가 호출될 때까지(또는 제한시간까지) 기다린다.
/// </summary>
public sealed class SimulatedFingerprintReader : IFingerprintReader
{
    private readonly ConcurrentQueue<CaptureResult> _scripted = new();
    private TaskCompletionSource<CaptureResult>? _pending;
    private ReaderState _state = ReaderState.Disconnected;

    public SimulatedFingerprintReader(ReaderInfo? info = null)
    {
        Info = info ?? new ReaderInfo("SIM-001", "Simulated reader", ReaderTransport.Simulated, "SEau", "Simulator");
    }

    public ReaderInfo Info { get; }

    public ReaderState State => _state;

    /// <summary>true 이면 ConnectAsync 가 실패한다 (장치 미연결 시나리오).</summary>
    public bool FailToConnect { get; set; }

    public event EventHandler<ReaderStateChangedEventArgs>? StateChanged;

    public void EnqueueCapture(CaptureResult result) => _scripted.Enqueue(result);

    /// <summary>대기 중인 캡처에 손가락을 올린 것처럼 결과를 전달한다.</summary>
    public bool PresentFinger(FingerprintTemplate template)
        => _pending?.TrySetResult(CaptureResult.Ok(template)) ?? false;

    public Task<bool> ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (FailToConnect)
        {
            SetState(ReaderState.Error, "simulated connect failure");
            return Task.FromResult(false);
        }

        SetState(ReaderState.Ready);
        return Task.FromResult(true);
    }

    public Task DisconnectAsync()
    {
        _pending?.TrySetResult(CaptureResult.Fail(CaptureStatus.NotConnected));
        SetState(ReaderState.Disconnected);
        return Task.CompletedTask;
    }

    public async Task<CaptureResult> CaptureAsync(CaptureOptions options, CancellationToken cancellationToken = default)
    {
        if (_state != ReaderState.Ready)
        {
            return CaptureResult.Fail(CaptureStatus.NotConnected);
        }

        SetState(ReaderState.Capturing);
        try
        {
            CaptureResult result;
            if (_scripted.TryDequeue(out var scripted))
            {
                result = scripted;
            }
            else
            {
                _pending = new TaskCompletionSource<CaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(options.Timeout);
                try
                {
                    result = await _pending.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    result = cancellationToken.IsCancellationRequested
                        ? CaptureResult.Fail(CaptureStatus.Cancelled)
                        : CaptureResult.Fail(CaptureStatus.Timeout, "no finger presented");
                }
                finally
                {
                    _pending = null;
                }
            }

            if (result.IsSuccess && result.Template!.Quality < options.MinQuality)
            {
                return CaptureResult.Fail(CaptureStatus.LowQuality, $"quality {result.Template.Quality} < {options.MinQuality}");
            }

            return result;
        }
        finally
        {
            if (_state == ReaderState.Capturing)
            {
                SetState(ReaderState.Ready);
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        _pending?.TrySetCanceled();
        return ValueTask.CompletedTask;
    }

    private void SetState(ReaderState next, string? message = null)
    {
        var previous = _state;
        _state = next;
        if (previous != next)
        {
            StateChanged?.Invoke(this, new ReaderStateChangedEventArgs(previous, next, message));
        }
    }
}

/// <summary>테스트 전용 매처: 바이트가 같으면 100점, 아니면 0점. 실제 지문 비교가 아니다.</summary>
public sealed class ExactMatchMatcher : IFingerprintMatcher
{
    public int Compare(FingerprintTemplate probe, FingerprintTemplate enrolled)
        => probe.Data.AsSpan().SequenceEqual(enrolled.Data) ? 100 : 0;
}

/// <summary>고정 리더 1대를 돌려주는 접근자 (시뮬레이터·테스트용).</summary>
public sealed class FixedReaderAccessor(IFingerprintReader? reader) : IActiveReaderAccessor
{
    public IFingerprintReader? Current { get; set; } = reader;
}

/// <summary>메모리 템플릿 저장소 (테스트·시연용).</summary>
public sealed class InMemoryTemplateStore(IEnumerable<EnrolledTemplate>? templates = null, DateTimeOffset? syncedAt = null) : ITemplateStore
{
    public List<EnrolledTemplate> Templates { get; } = templates?.ToList() ?? [];

    public DateTimeOffset? SyncedAt { get; set; } = syncedAt;

    public Task<IReadOnlyList<EnrolledTemplate>> GetActiveAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<EnrolledTemplate>>(Templates);

    public Task<DateTimeOffset?> GetLastSyncedAtAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(SyncedAt);
}
