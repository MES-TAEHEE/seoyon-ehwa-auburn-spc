using Microsoft.JSInterop;
using SEau.Spc.Demo.Data;
using SEau.Spc.Demo.Services;
using SEau.Spc.Shared.Services;

// 브라우저 전용 앱
[assembly: System.Runtime.Versioning.SupportedOSPlatform("browser")]

namespace SEau.Spc.Demo.Host;

/// <summary>
/// 데모 시작
/// 1) StartAsync (화면 뜨기 전): 스냅샷 내려받기 → 메모리 DB 적재(7일 단위로 "지금"에 맞춤)
/// 2) RunAsync (화면이 뜬 뒤 백그라운드): 남는 구간(7일 미만)을 데모 공장이 이어서 생성 → 15초마다 실시간 진행
/// 진행 상황은 index.html 의 로딩 화면과 데모 안내 상자에 보여 준다.
/// </summary>
public sealed class DemoBootstrap(DemoDb db, DemoPlantSim plant, LiveUpdates live, DemoClock clock, IJSRuntime js)
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(15);
    private DateTimeOffset _dataUntil;

    public async Task StartAsync()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Progress("Downloading plant data");
        await System.Runtime.InteropServices.JavaScript.JSHost.ImportAsync(SnapshotJs.Module, "../js/snapshot.js");
        var exportedAt = await SnapshotJs.Load("data/snapshot.json");
        var download = sw.Elapsed;

        await Progress("Loading 60 days of inspections");
        var loaded = SnapshotLoader.Load(db, exportedAt, clock.UtcNow);
        _dataUntil = loaded.DataUntil;
        Console.WriteLine($"Demo data loaded: {loaded.Inspections} inspections (shifted {loaded.Shift.TotalDays:0} days); " +
                          $"download {download.TotalSeconds:0.0}s, load {(sw.Elapsed - download).TotalSeconds:0.0}s");
    }

    /// <summary>화면이 뜬 뒤 백그라운드로: 이어 채우기 → 실시간</summary>
    public async Task RunAsync()
    {
        await Task.Yield();
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var created = await plant.CatchUpAsync(_dataUntil, Status);
            Console.WriteLine($"Demo plant ready: {created} inspections generated up to now in {sw.Elapsed.TotalSeconds:0.0}s");
            live.Publish(LiveUpdateKind.Inspection);
            live.Publish(LiveUpdateKind.Alarm);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Demo plant catch-up failed: {ex}");
        }
        await Status(null);

        using var timer = new PeriodicTimer(Every);
        while (await timer.WaitForNextTickAsync())
        {
            try
            {
                var r = await plant.TickAsync();
                if (r.Inspections > 0)
                    live.Publish(LiveUpdateKind.Inspection);
                if (r.Alarms > 0 || r.AlarmUpdates > 0)
                    live.Publish(LiveUpdateKind.Alarm);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Demo plant tick failed: {ex}");
            }
        }
    }

    private Task Progress(string text) => Call("spcDemo.progress", text);

    private Task Status(string? text) => Call("spcDemo.status", text);

    private async Task Call(string fn, string? text)
    {
        try
        {
            await js.InvokeVoidAsync(fn, text);
        }
        catch (JSException)
        {
        }
        // 브라우저가 글자를 그리고 클릭을 처리할 틈을 준다 (WASM 은 단일 스레드)
        await Task.Delay(1);
    }
}
