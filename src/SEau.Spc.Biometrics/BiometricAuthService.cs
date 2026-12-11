namespace SEau.Spc.Biometrics;

public sealed record BiometricAuthOptions
{
    /// <summary>기기 식별자 (sec.Device.DeviceId). 인증 이벤트에 기록된다.</summary>
    public required string DeviceId { get; init; }

    /// <summary>이 점수 이상이어야 동일인으로 본다. 벤더 매처 점수 체계에 맞춰 설정.</summary>
    public int MatchThreshold { get; init; } = 60;

    /// <summary>최고점과 다른 사람의 최고점 차이가 이 값 미만이면 모호(Ambiguous)로 본다.</summary>
    public int AmbiguityMargin { get; init; } = 10;

    /// <summary>연속 실패 허용 횟수. 초과하면 PIN 대체.</summary>
    public int MaxConsecutiveFailures { get; init; } = 3;

    /// <summary>마지막 서버 동기화 후 이 시간이 지나면 기기 캐시로 지문 로그인을 허용하지 않는다.</summary>
    public TimeSpan TemplateCacheMaxAge { get; init; } = TimeSpan.FromHours(24);

    public CaptureOptions Capture { get; init; } = new();
}

public sealed record IdentifyResult(
    AuthOutcome Outcome,
    EnrolledTemplate? Match,
    int? Score,
    int RemainingAttempts,
    AuthEvent Event)
{
    public bool IsIdentified => Outcome == AuthOutcome.Identified && Match is not null;

    /// <summary>true 이면 화면은 사번 + PIN 입력으로 넘어가야 한다.</summary>
    public bool RequiresFallback =>
        !IsIdentified &&
        (RemainingAttempts <= 0 ||
         Outcome is AuthOutcome.ReaderUnavailable or AuthOutcome.TemplateCacheExpired or AuthOutcome.FallbackRequired);
}

/// <summary>
/// 지문 1:N 식별. 캡처 → 기기 캐시 템플릿과 비교 → 판정 → 재시도·PIN 대체 정책 → 인증 이벤트 기록.
/// 기기당 1개 인스턴스(싱글턴)로 사용한다.
/// </summary>
public sealed class BiometricAuthService(
    IActiveReaderAccessor readers,
    IFingerprintMatcher matcher,
    ITemplateStore templates,
    IAuthEventSink events,
    BiometricAuthOptions options,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _consecutiveFailures;

    public int ConsecutiveFailures => Volatile.Read(ref _consecutiveFailures);

    public int RemainingAttempts => Math.Max(0, options.MaxConsecutiveFailures - ConsecutiveFailures);

    /// <summary>PIN 로그인 성공 등으로 실패 횟수를 초기화한다.</summary>
    public void ResetFailures() => Interlocked.Exchange(ref _consecutiveFailures, 0);

    public async Task<IdentifyResult> IdentifyAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await IdentifyCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<IdentifyResult> IdentifyCoreAsync(CancellationToken ct)
    {
        var reader = readers.Current;

        if (RemainingAttempts <= 0)
        {
            return await FinishAsync(AuthOutcome.FallbackRequired, reader, countFailure: false, detail: "max consecutive failures reached", ct: ct);
        }

        if (reader is null)
        {
            return await FinishAsync(AuthOutcome.ReaderUnavailable, null, countFailure: false, detail: "no reader selected", ct: ct);
        }

        if (reader.State == ReaderState.Disconnected)
        {
            var connected = await reader.ConnectAsync(ct).ConfigureAwait(false);
            if (!connected)
            {
                return await FinishAsync(AuthOutcome.ReaderUnavailable, reader, countFailure: false, detail: "connect failed", ct: ct);
            }
        }

        if (reader.State != ReaderState.Ready)
        {
            return await FinishAsync(AuthOutcome.ReaderUnavailable, reader, countFailure: false, detail: $"reader state {reader.State}", ct: ct);
        }

        var lastSync = await templates.GetLastSyncedAtAsync(ct).ConfigureAwait(false);
        if (lastSync is null || _time.GetUtcNow() - lastSync.Value > options.TemplateCacheMaxAge)
        {
            return await FinishAsync(AuthOutcome.TemplateCacheExpired, reader, countFailure: false,
                detail: lastSync is null ? "never synced" : $"last sync {lastSync:O}", ct: ct);
        }

        var capture = await reader.CaptureAsync(options.Capture, ct).ConfigureAwait(false);
        if (capture.Status == CaptureStatus.Cancelled)
        {
            return await FinishAsync(AuthOutcome.Cancelled, reader, countFailure: false, detail: null, ct: ct);
        }

        if (capture.Status is CaptureStatus.NotConnected or CaptureStatus.DeviceError)
        {
            return await FinishAsync(AuthOutcome.ReaderUnavailable, reader, countFailure: false, detail: capture.Message ?? capture.Status.ToString(), ct: ct);
        }

        if (!capture.IsSuccess)
        {
            return await FinishAsync(AuthOutcome.CaptureFailed, reader, countFailure: true, detail: capture.Message ?? capture.Status.ToString(), ct: ct);
        }

        var probe = capture.Template!;
        var enrolled = await templates.GetActiveAsync(ct).ConfigureAwait(false);

        // 사용자별 최고점 (한 사람이 손가락 여러 개를 등록할 수 있다)
        var bestPerUser = enrolled
            .Where(t => t.Template.Format == probe.Format)
            .Select(t => (Template: t, Score: matcher.Compare(probe, t.Template)))
            .GroupBy(x => x.Template.UserId)
            .Select(g => g.MaxBy(x => x.Score))
            .OrderByDescending(x => x.Score)
            .ToList();

        if (bestPerUser.Count == 0 || bestPerUser[0].Score < options.MatchThreshold)
        {
            var top = bestPerUser.Count > 0 ? bestPerUser[0].Score : (int?)null;
            return await FinishAsync(AuthOutcome.NoMatch, reader, countFailure: true, detail: null, ct: ct, score: top);
        }

        var best = bestPerUser[0];
        if (bestPerUser.Count > 1)
        {
            var runnerUp = bestPerUser[1];
            if (runnerUp.Score >= options.MatchThreshold && best.Score - runnerUp.Score < options.AmbiguityMargin)
            {
                return await FinishAsync(AuthOutcome.Ambiguous, reader, countFailure: true,
                    detail: $"runner-up user {runnerUp.Template.UserId} score {runnerUp.Score}", ct: ct, score: best.Score);
            }
        }

        ResetFailures();
        return await FinishAsync(AuthOutcome.Identified, reader, countFailure: false, detail: null, ct: ct, score: best.Score, match: best.Template);
    }

    private async Task<IdentifyResult> FinishAsync(
        AuthOutcome outcome,
        IFingerprintReader? reader,
        bool countFailure,
        string? detail,
        CancellationToken ct,
        int? score = null,
        EnrolledTemplate? match = null)
    {
        if (countFailure)
        {
            Interlocked.Increment(ref _consecutiveFailures);
        }

        var authEvent = new AuthEvent(
            EventId: Guid.NewGuid(),
            OccurredAt: _time.GetUtcNow(),
            DeviceId: options.DeviceId,
            Method: AuthMethod.Fingerprint,
            Outcome: outcome,
            UserId: match?.UserId,
            Score: score,
            ReaderId: reader?.Info.ReaderId,
            Detail: detail);

        // 취소는 사용자가 화면을 닫은 것이므로 이벤트를 남기지 않는다.
        if (outcome != AuthOutcome.Cancelled)
        {
            await events.WriteAsync(authEvent, CancellationToken.None).ConfigureAwait(false);
        }

        return new IdentifyResult(outcome, match, score, RemainingAttempts, authEvent);
    }
}
