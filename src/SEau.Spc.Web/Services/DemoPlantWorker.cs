using SEau.Spc.Infrastructure;
using SEau.Spc.Infrastructure.Demo;
using SEau.Spc.Shared.Services;

namespace SEau.Spc.Web.Services;

/// <summary>
/// 데모 공장 실행기 (개발 환경 + Demo:Enabled = true 일 때만 등록).
/// 시작하면 기준정보를 맞추고 빈 구간(처음이면 60일)을 채운 뒤, 15초마다 도래한 검사를 넣고 알람을 처리한다.
/// 화면은 LiveUpdates 신호로 바로 갱신된다.
/// </summary>
public sealed class DemoPlantWorker(DemoPlant demo, LiveUpdates live, SpcOptions options, ILogger<DemoPlantWorker> log) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        try
        {
            var started = DateTime.UtcNow;
            await demo.EnsureMastersAsync(options.PlantCode, stoppingToken);
            var n = await demo.CatchUpAsync(options.PlantCode, stoppingToken);
            log.LogInformation("Demo plant ready: {Count} inspections back-filled in {Seconds:0} s", n, (DateTime.UtcNow - started).TotalSeconds);
            live.Publish(LiveUpdateKind.Inspection);
            live.Publish(LiveUpdateKind.Alarm);
            live.Publish(LiveUpdateKind.ControlLimit);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            log.LogError(ex, "Demo plant setup failed");
            return;
        }

        using var timer = new PeriodicTimer(Every);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var r = await demo.TickAsync(options.PlantCode, stoppingToken);
                if (r.Inspections > 0)
                    live.Publish(LiveUpdateKind.Inspection);
                if (r.Alarms > 0 || r.AlarmUpdates > 0)
                    live.Publish(LiveUpdateKind.Alarm);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "Demo plant tick failed");
            }
        }
    }
}
