using SEau.Spc.Infrastructure;

namespace SEau.Spc.Web.Services;

/// <summary>알람 발송 워커: 대기열을 주기적으로 비운다</summary>
public sealed class NotificationWorker(NotificationDispatcher dispatcher, AlarmOptions options, ILogger<NotificationWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (dispatcher.ActiveChannels.Count == 0)
            log.LogWarning("No alarm channel is configured (Alarms:Smtp / Alarms:Teams). Notifications stay PENDING.");
        else
            log.LogInformation("Alarm notifications enabled for {Channels}", string.Join(", ", dispatcher.ActiveChannels));

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(5, options.NotificationPollSeconds)));
        do
        {
            try
            {
                // 밀린 건이 많으면 한 주기 안에서 계속 비운다
                DispatchResult r;
                do
                {
                    r = await dispatcher.DispatchDueAsync(20, stoppingToken);
                    if (r.Claimed > 0)
                        log.LogInformation("Notifications: {Sent} sent, {Failed} failed, {Dead} dead", r.Sent, r.Failed, r.Dead);
                } while (r.Claimed == 20 && !stoppingToken.IsCancellationRequested);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogError(ex, "Notification dispatch failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

/// <summary>일 단위 알람(Cpk 미달·불량률 초과) 주기 평가: 오늘·어제 생산일자</summary>
public sealed class DailyAlarmWorker(AlarmService alarms, PlantCalendar calendar, SpcOptions spc, AlarmOptions options,
    TimeProvider clock, LiveUpdates live, ILogger<DailyAlarmWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Max(1, options.DailyEvaluationMinutes)));
        do
        {
            try
            {
                var today = (await calendar.ResolveAsync(spc.PlantCode, clock.GetUtcNow(), stoppingToken)).ProductionDate;
                var raised = 0;
                foreach (var date in new[] { today.AddDays(-1), today })
                    raised += await alarms.EvaluateDailyAsync(spc.PlantCode, date, stoppingToken);
                if (raised > 0)
                {
                    log.LogInformation("Daily evaluation raised {Count} alarm(s)", raised);
                    live.Publish(SEau.Spc.Shared.Services.LiveUpdateKind.Alarm);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogError(ex, "Daily alarm evaluation failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
