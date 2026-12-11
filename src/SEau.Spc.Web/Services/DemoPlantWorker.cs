using Microsoft.Data.SqlClient;
using SEau.Spc.Infrastructure;
using SEau.Spc.Infrastructure.Demo;
using SEau.Spc.Shared.Services;

namespace SEau.Spc.Web.Services;

/// <summary>
/// 데모 공장 실행기 (개발 환경 + Demo:Enabled = true 일 때만 등록).
/// 시작하면 기준정보를 맞추고 빈 구간(처음이면 60일)을 채운 뒤, 15초마다 도래한 검사를 넣고 알람을 처리한다.
/// 화면은 LiveUpdates 신호로 바로 갱신된다.
/// <para>
/// 공용 개발 DB 를 여러 PC 가 같이 쓸 때 데모 데이터가 두 번 생기지 않도록, DB 앱 잠금을 잡은 한 곳에서만 돈다.
/// 잠금을 잡지 못하면 1분마다 다시 시도한다 (지금 돌던 PC 가 꺼지면 다른 PC 가 이어받는다).
/// </para>
/// </summary>
public sealed class DemoPlantWorker(DemoPlant demo, LiveUpdates live, SpcOptions options, SqlConnectionFactory db, ILogger<DemoPlantWorker> log) : BackgroundService
{
    private const string LockName = "SEau.Spc.DemoPlant";
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RetryLock = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        var waitingLogged = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            SqlConnection? lockConn = null;
            try
            {
                lockConn = await TryLockAsync(stoppingToken);
                if (lockConn is null)
                {
                    if (!waitingLogged)
                        log.LogInformation("Demo plant is already running on another machine for this database; this instance will stand by");
                    waitingLogged = true;
                    await Task.Delay(RetryLock, stoppingToken);
                    continue;
                }
                waitingLogged = false;
                await RunAsync(lockConn, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "Demo plant stopped; retrying in a minute");
                await Task.Delay(RetryLock, stoppingToken);
            }
            finally
            {
                if (lockConn is not null)
                    await lockConn.DisposeAsync();   // 연결을 닫으면 세션 잠금도 풀린다
            }
        }
    }

    /// <summary>세션 소유 앱 잠금. 연결이 열려 있는 동안 유지된다</summary>
    private async Task<SqlConnection?> TryLockAsync(CancellationToken ct)
    {
        var conn = await db.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "EXEC @r = sp_getapplock @Resource = @name, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;";
        cmd.Parameters.AddWithValue("@name", LockName);
        var result = cmd.Parameters.Add("@r", System.Data.SqlDbType.Int);
        result.Direction = System.Data.ParameterDirection.Output;
        await cmd.ExecuteNonQueryAsync(ct);
        if ((int)result.Value >= 0)
            return conn;
        await conn.DisposeAsync();
        return null;
    }

    private async Task RunAsync(SqlConnection lockConn, CancellationToken stoppingToken)
    {
        var started = DateTime.UtcNow;
        await demo.EnsureMastersAsync(options.PlantCode, stoppingToken);
        var n = await demo.CatchUpAsync(options.PlantCode, stoppingToken);
        log.LogInformation("Demo plant ready: {Count} inspections back-filled in {Seconds:0} s", n, (DateTime.UtcNow - started).TotalSeconds);
        live.Publish(LiveUpdateKind.Inspection);
        live.Publish(LiveUpdateKind.Alarm);
        live.Publish(LiveUpdateKind.ControlLimit);

        using var timer = new PeriodicTimer(Every);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (lockConn.State != System.Data.ConnectionState.Open)
                throw new InvalidOperationException("Demo plant lock connection was lost.");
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
