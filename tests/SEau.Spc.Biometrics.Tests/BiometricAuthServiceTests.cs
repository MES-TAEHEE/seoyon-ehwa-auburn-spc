using SEau.Spc.Biometrics;
using SEau.Spc.Biometrics.Simulation;

namespace SEau.Spc.Biometrics.Tests;

public class BiometricAuthServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 15, 0, 0, TimeSpan.Zero);

    private static FingerprintTemplate Tpl(byte b, int quality = 80)
        => new([b, b, b], TemplateFormat.Iso19794_2, quality, FingerPosition.RightIndex);

    private static EnrolledTemplate Enrolled(int userId, byte b)
        => new(Guid.NewGuid(), userId, $"E{userId:000}", $"User {userId}", Tpl(b));

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ListSink : IAuthEventSink
    {
        public List<AuthEvent> Events { get; } = [];
        public Task WriteAsync(AuthEvent authEvent, CancellationToken cancellationToken = default)
        {
            Events.Add(authEvent);
            return Task.CompletedTask;
        }
    }

    /// <summary>점수를 직접 지정하는 매처: (probe 첫 바이트, enrolled 첫 바이트) → 점수.</summary>
    private sealed class TableMatcher(Dictionary<(byte, byte), int> scores) : IFingerprintMatcher
    {
        public int Compare(FingerprintTemplate probe, FingerprintTemplate enrolled)
            => scores.TryGetValue((probe.Data[0], enrolled.Data[0]), out var s) ? s : 0;
    }

    private static (BiometricAuthService Service, SimulatedFingerprintReader Reader, ListSink Sink, InMemoryTemplateStore Store, FixedTime Time)
        Create(IFingerprintMatcher? matcher = null, params EnrolledTemplate[] enrolled)
    {
        var reader = new SimulatedFingerprintReader();
        var store = new InMemoryTemplateStore(enrolled, Now.AddHours(-1));
        var sink = new ListSink();
        var time = new FixedTime(Now);
        var service = new BiometricAuthService(
            new FixedReaderAccessor(reader),
            matcher ?? new ExactMatchMatcher(),
            store,
            sink,
            new BiometricAuthOptions { DeviceId = "TAB-01", MatchThreshold = 60, AmbiguityMargin = 10, MaxConsecutiveFailures = 3 },
            time);
        return (service, reader, sink, store, time);
    }

    [Fact]
    public async Task Identifies_matching_user_and_logs_event()
    {
        var (service, reader, sink, _, _) = Create(null, Enrolled(1, 0x11), Enrolled(2, 0x22));
        reader.EnqueueCapture(CaptureResult.Ok(Tpl(0x22)));

        var result = await service.IdentifyAsync();

        Assert.True(result.IsIdentified);
        Assert.Equal(2, result.Match!.UserId);
        Assert.Equal(100, result.Score);
        var e = Assert.Single(sink.Events);
        Assert.Equal(AuthOutcome.Identified, e.Outcome);
        Assert.Equal("TAB-01", e.DeviceId);
        Assert.Equal("SIM-001", e.ReaderId);
        Assert.Equal(2, e.UserId);
    }

    [Fact]
    public async Task No_match_counts_failure_and_requires_fallback_after_three()
    {
        var (service, reader, sink, _, _) = Create(null, Enrolled(1, 0x11));

        for (var i = 0; i < 3; i++)
        {
            reader.EnqueueCapture(CaptureResult.Ok(Tpl(0x99)));
        }

        var r1 = await service.IdentifyAsync();
        var r2 = await service.IdentifyAsync();
        var r3 = await service.IdentifyAsync();

        Assert.Equal(AuthOutcome.NoMatch, r1.Outcome);
        Assert.Equal(2, r1.RemainingAttempts);
        Assert.False(r1.RequiresFallback);
        Assert.Equal(0, r3.RemainingAttempts);
        Assert.True(r3.RequiresFallback);

        var r4 = await service.IdentifyAsync();
        Assert.Equal(AuthOutcome.FallbackRequired, r4.Outcome);
        Assert.Equal(4, sink.Events.Count);
    }

    [Fact]
    public async Task Successful_identify_resets_failure_count()
    {
        var (service, reader, _, _, _) = Create(null, Enrolled(1, 0x11));
        reader.EnqueueCapture(CaptureResult.Ok(Tpl(0x99)));
        reader.EnqueueCapture(CaptureResult.Ok(Tpl(0x11)));

        await service.IdentifyAsync();
        Assert.Equal(1, service.ConsecutiveFailures);

        var ok = await service.IdentifyAsync();
        Assert.True(ok.IsIdentified);
        Assert.Equal(0, service.ConsecutiveFailures);
    }

    [Fact]
    public async Task Two_users_within_margin_is_ambiguous()
    {
        var matcher = new TableMatcher(new()
        {
            [(0x50, 0x11)] = 75,
            [(0x50, 0x22)] = 70,
        });
        var (service, reader, _, _, _) = Create(matcher, Enrolled(1, 0x11), Enrolled(2, 0x22));
        reader.EnqueueCapture(CaptureResult.Ok(Tpl(0x50)));

        var result = await service.IdentifyAsync();

        Assert.Equal(AuthOutcome.Ambiguous, result.Outcome);
        Assert.Null(result.Match);
        Assert.Equal(1, service.ConsecutiveFailures);
    }

    [Fact]
    public async Task Clear_winner_beyond_margin_is_identified()
    {
        var matcher = new TableMatcher(new()
        {
            [(0x50, 0x11)] = 90,
            [(0x50, 0x22)] = 65,
        });
        var (service, reader, _, _, _) = Create(matcher, Enrolled(1, 0x11), Enrolled(2, 0x22));
        reader.EnqueueCapture(CaptureResult.Ok(Tpl(0x50)));

        var result = await service.IdentifyAsync();

        Assert.True(result.IsIdentified);
        Assert.Equal(1, result.Match!.UserId);
    }

    [Fact]
    public async Task Same_user_with_two_fingers_is_not_ambiguous()
    {
        var matcher = new TableMatcher(new()
        {
            [(0x50, 0x11)] = 80,
            [(0x50, 0x12)] = 78,
        });
        var (service, reader, _, _, _) = Create(matcher, Enrolled(1, 0x11), Enrolled(1, 0x12));
        reader.EnqueueCapture(CaptureResult.Ok(Tpl(0x50)));

        var result = await service.IdentifyAsync();

        Assert.True(result.IsIdentified);
        Assert.Equal(80, result.Score);
    }

    [Fact]
    public async Task Low_quality_capture_is_capture_failed()
    {
        var (service, reader, _, _, _) = Create(null, Enrolled(1, 0x11));
        reader.EnqueueCapture(CaptureResult.Ok(Tpl(0x11, quality: 10)));

        var result = await service.IdentifyAsync();

        Assert.Equal(AuthOutcome.CaptureFailed, result.Outcome);
        Assert.Equal(1, service.ConsecutiveFailures);
    }

    [Fact]
    public async Task Reader_connect_failure_goes_straight_to_fallback_without_counting()
    {
        var (service, reader, _, _, _) = Create(null, Enrolled(1, 0x11));
        reader.FailToConnect = true;

        var result = await service.IdentifyAsync();

        Assert.Equal(AuthOutcome.ReaderUnavailable, result.Outcome);
        Assert.True(result.RequiresFallback);
        Assert.Equal(0, service.ConsecutiveFailures);
    }

    [Fact]
    public async Task Stale_template_cache_blocks_fingerprint_login()
    {
        var (service, reader, _, _, time) = Create(null, Enrolled(1, 0x11));
        time.Now = Now.AddHours(30);
        reader.EnqueueCapture(CaptureResult.Ok(Tpl(0x11)));

        var result = await service.IdentifyAsync();

        Assert.Equal(AuthOutcome.TemplateCacheExpired, result.Outcome);
        Assert.True(result.RequiresFallback);
    }

    [Fact]
    public async Task Cancelled_capture_writes_no_event()
    {
        var (service, _, sink, _, _) = Create(null, Enrolled(1, 0x11));
        using var cts = new CancellationTokenSource();

        var pending = service.IdentifyAsync(cts.Token);
        await Task.Delay(50);
        cts.Cancel();

        var result = await pending;
        Assert.Equal(AuthOutcome.Cancelled, result.Outcome);
        Assert.Empty(sink.Events);
    }

    [Fact]
    public async Task Present_finger_completes_waiting_capture()
    {
        var (service, reader, _, _, _) = Create(null, Enrolled(7, 0x77));

        var pending = service.IdentifyAsync();
        await Task.Delay(50);
        Assert.True(reader.PresentFinger(Tpl(0x77)));

        var result = await pending;
        Assert.True(result.IsIdentified);
        Assert.Equal(7, result.Match!.UserId);
    }
}
