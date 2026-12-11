using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using SEau.Spc.Contracts;
using SEau.Spc.Infrastructure;

namespace SEau.Spc.Api.Tests;

/// <summary>관리한계 승인 → 관리도·공정능력 → 알람 생성·중복 방지·처리 → 발송 워커</summary>
[Collection(ApiCollection.Name)]
public sealed class AlarmTests(ApiFixture fx)
{
    private const string TestEmail = "qa-alerts@example.test";

    private sealed record Stream(int MachineId, int PartId, int CtqId, HttpClient Inspector, HttpClient Manager);

    /// <summary>테스트마다 빈 설비에 전용 품번·CTQ(Xbar-R n=3, 규격 9.00~11.00)를 만든다 → 다른 테스트 데이터와 섞이지 않는다</summary>
    private async Task<Stream> NewStreamAsync(string machineCode, string partNo)
    {
        await fx.ExecuteAsync($"""
            DECLARE @m INT = (SELECT MachineId FROM mst.Machine WHERE PlantCode = 'SEAU' AND MachineCode = '{machineCode}');
            INSERT mst.Part (PlantCode, PartNo, PartName, CustomerCode, ExternalCode, IsSpcTarget) VALUES ('SEAU', '{partNo}', N'Alarm test', 'TEST', '{partNo}', 1);
            DECLARE @p INT = SCOPE_IDENTITY();
            INSERT mst.Ctq (PlantCode, PartId, CtqCode, CtqName, CtqType, Unit, DecimalPlaces, TargetValue, Lsl, Usl, SubgroupSize, ChartType, SampleIntervalMin, DataSource, Gauge, DisplayOrder)
            VALUES ('SEAU', @p, 'LEN', N'Length', 'DIMENSION', 'mm', 2, 10.00, 9.00, 11.00, 3, 'XBAR_R', 60, 'TABLET', N'Caliper', 1);
            INSERT mst.MachinePartRun (PlantCode, MachineId, PartId, MoldCode, CavityCount, StartedAt, Source)
            VALUES ('SEAU', @m, @p, 'TEST-MOLD', 1, DATEADD(DAY, -1, SYSUTCDATETIME()), 'MANUAL');
            IF NOT EXISTS (SELECT 1 FROM alm.RecipientGroupMember WHERE ExternalEmail = '{TestEmail}')
                INSERT alm.RecipientGroupMember (GroupId, ExternalEmail) SELECT GroupId, '{TestEmail}' FROM alm.RecipientGroup WHERE GroupCode = 'QA_TEAM';
            """);
        var machineId = await fx.ScalarAsync<int>($"SELECT MachineId FROM mst.Machine WHERE MachineCode = '{machineCode}'");
        var partId = await fx.ScalarAsync<int>($"SELECT PartId FROM mst.Part WHERE PartNo = '{partNo}'");
        var ctqId = await fx.ScalarAsync<int>($"SELECT CtqId FROM mst.Ctq WHERE PartId = {partId}");
        var inspector = fx.Client((await fx.LoginAsync(Demo.InspectorNo, Demo.InspectorPin)).AccessToken);
        var manager = fx.Client((await fx.LoginAsync(Demo.ManagerNo, Demo.ManagerPin)).AccessToken);
        return new Stream(machineId, partId, ctqId, inspector, manager);
    }

    private static InspectionSubmitRequest Subgroup(Stream s, DateTimeOffset at, decimal a, decimal b, decimal c, bool confirm = false, params DefectInput[] defects)
        => new(Guid.NewGuid(), s.MachineId, s.PartId, ProductionTypes.Mass, at, null, null, false,
            [
                new MeasurementInput(s.CtqId, 1, null, a, confirm),
                new MeasurementInput(s.CtqId, 2, null, b, confirm),
                new MeasurementInput(s.CtqId, 3, null, c, confirm),
            ],
            defects);

    /// <summary>안정된 공정: 평균 10.00 근처, 부분군 범위 0.02~0.08</summary>
    private static async Task SeedHistoryAsync(Stream s, int count, DateTimeOffset start)
    {
        decimal[] wobble = [-0.04m, -0.02m, 0m, 0.02m, 0.04m];
        for (var i = 0; i < count; i++)
        {
            decimal V(int j) => 10.00m + wobble[(i + j) % 5] + Math.Round(wobble[(i * 3 + j * 2) % 5] / 2, 2);
            var res = await s.Inspector.PostAsJsonAsync("/api/inspections", Subgroup(s, start.AddMinutes(2 * i), V(0), V(1), V(2)));
            Assert.Equal(HttpStatusCode.Created, res.StatusCode);
            Assert.Empty((await res.Content.ReadFromJsonAsync<InspectionSubmitResponse>())!.RaisedAlarms ?? []);
        }
    }

    private async Task<ControlLimitDto> ApproveLimitAsync(Stream s)
    {
        var calc = new CalculateLimitRequest(s.CtqId, s.MachineId, null, null, null);
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Inspector.PostAsJsonAsync("/api/spc/control-limits/calculate", calc)).StatusCode);

        var draftRes = await s.Manager.PostAsJsonAsync("/api/spc/control-limits/calculate", calc);
        Assert.Equal(HttpStatusCode.Created, draftRes.StatusCode);
        var draft = (await draftRes.Content.ReadFromJsonAsync<ControlLimitDto>())!;
        Assert.Equal("DRAFT", draft.Status);
        Assert.Equal(25, draft.BasisSubgroups);
        Assert.InRange(draft.CenterX, 9.95m, 10.05m);
        Assert.True(draft.UclX > draft.CenterX && draft.LclX < draft.CenterX);

        var approved = (await (await s.Manager.PostAsync($"/api/spc/control-limits/{draft.ControlLimitId}/approve", null))
            .Content.ReadFromJsonAsync<ControlLimitDto>())!;
        Assert.Equal("APPROVED", approved.Status);
        Assert.Equal("QA Manager (demo)", approved.ApprovedByName);
        return approved;
    }

    [Fact]
    public async Task Limits_need_enough_subgroups()
    {
        var s = await NewStreamAsync("S1-IM-03", "TST-ALM-FEW");
        await SeedHistoryAsync(s, 5, DateTimeOffset.UtcNow.AddMinutes(-30));
        var res = await s.Manager.PostAsJsonAsync("/api/spc/control-limits/calculate", new CalculateLimitRequest(s.CtqId, s.MachineId, null, null, null));
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);

        // 관리한계가 없어도 관리도 데이터는 나온다 (판정 없음)
        var chart = (await s.Inspector.GetFromJsonAsync<ChartResponse>($"/api/spc/chart?ctqId={s.CtqId}&machineId={s.MachineId}"))!;
        Assert.Null(chart.Limits);
        Assert.Equal(5, chart.Points.Count);
        Assert.All(chart.Points, p => Assert.Empty(p.Violations));
    }

    [Fact]
    public async Task Out_of_control_point_raises_one_alarm_with_notifications_chart_and_capability()
    {
        var s = await NewStreamAsync("S2-IM-02", "TST-ALM-OOC");
        await SeedHistoryAsync(s, 25, DateTimeOffset.UtcNow.AddMinutes(-90));
        var limit = await ApproveLimitAsync(s);

        // 규격(9~11) 안이지만 관리한계 밖
        var req = Subgroup(s, DateTimeOffset.UtcNow.AddMinutes(-1), 10.40m, 10.42m, 10.38m);
        var first = (await (await s.Inspector.PostAsJsonAsync("/api/inspections", req)).Content.ReadFromJsonAsync<InspectionSubmitResponse>())!;
        Assert.Equal([AlarmRules.OutOfControl], first.RaisedAlarms);

        // 같은 검사 재전송 → 알람 추가 없음
        var again = (await (await s.Inspector.PostAsJsonAsync("/api/inspections", req)).Content.ReadFromJsonAsync<InspectionSubmitResponse>())!;
        Assert.True(again.WasDuplicate);
        Assert.Equal(1, await fx.ScalarAsync<int>($"SELECT COUNT(*) FROM alm.Alarm WHERE InspectionId = {first.InspectionId}"));

        var alarms = (await s.Inspector.GetFromJsonAsync<List<AlarmSummaryDto>>($"/api/alarms?status=OPEN&machineId={s.MachineId}"))!;
        var alarm = Assert.Single(alarms);
        Assert.Equal("CRITICAL", alarm.Severity);
        Assert.Equal("S2-IM-02", alarm.MachineCode);
        Assert.Equal(limit.UclX, alarm.LimitValue);
        Assert.Contains("outside control limits", alarm.Message);

        // 라우팅: QA_TEAM 메일 + Teams 각 1건, 외부 이벤트 1건
        var detail = (await s.Inspector.GetFromJsonAsync<AlarmDetailDto>($"/api/alarms/{alarm.AlarmId}"))!;
        Assert.Equal(["EMAIL", "TEAMS"], detail.Notifications.Select(n => n.Channel).Order());
        Assert.All(detail.Notifications, n => Assert.Equal("PENDING", n.Status));
        Assert.DoesNotContain(TestEmail, detail.Notifications.Single(n => n.Channel == "EMAIL").Target);   // 화면에는 가려서
        Assert.Contains(TestEmail, await fx.ScalarAsync<string>($"SELECT Target FROM alm.Notification WHERE AlarmId = {alarm.AlarmId} AND Channel = 'EMAIL'"));
        Assert.Equal(1, await fx.ScalarAsync<int>($"SELECT COUNT(*) FROM ifc.OutboundEvent WHERE EventType = 'alarm.created' AND AggregateId = '{alarm.AlarmGuid}'"));

        // 관리도: 마지막 점에 판정 표시
        var chart = (await s.Inspector.GetFromJsonAsync<ChartResponse>($"/api/spc/chart?ctqId={s.CtqId}&machineId={s.MachineId}"))!;
        Assert.Equal(limit.ControlLimitId, chart.Limits!.ControlLimitId);
        Assert.Equal(26, chart.Points.Count);
        Assert.Contains("BeyondLimits", chart.Points[^1].Violations);
        Assert.All(chart.Points.Take(25), p => Assert.DoesNotContain("BeyondLimits", p.Violations));

        // 공정능력: 승인된 관리한계의 σ 사용
        var cap = (await s.Inspector.GetFromJsonAsync<CapabilityResponse>($"/api/spc/capability?ctqId={s.CtqId}&machineId={s.MachineId}"))!;
        Assert.Equal("CONTROL_LIMIT", cap.SigmaSource);
        Assert.Equal(26, cap.SubgroupCount);
        Assert.True(cap.Cpk > 1.0m, $"Cpk {cap.Cpk}");

        // 일 평가: 이 품번의 Cpk 목표를 비현실적으로 높이면 CPK_BELOW (같은 날 다시 돌려도 1건)
        await fx.ExecuteAsync($"INSERT mst.Threshold (PlantCode, ThresholdCode, PartId, Value) VALUES ('SEAU', 'CPK_TARGET', {s.PartId}, 50)");
        var service = fx.Factory.Services.GetRequiredService<AlarmService>();
        var dates = (await s.Inspector.GetFromJsonAsync<List<InspectionSummaryDto>>($"/api/inspections?machineId={s.MachineId}&take=100"))!.Count;
        Assert.True(dates >= 26);
        var productionDates = await DistinctProductionDatesAsync(s.MachineId);
        foreach (var d in productionDates)
            await service.EvaluateDailyAsync("SEAU", d, CancellationToken.None);
        foreach (var d in productionDates)
            await service.EvaluateDailyAsync("SEAU", d, CancellationToken.None);
        Assert.Equal(1, await fx.ScalarAsync<int>($"SELECT COUNT(*) FROM alm.Alarm WHERE RuleCode = 'CPK_BELOW' AND CtqId = {s.CtqId}"));
    }

    private async Task<List<DateOnly>> DistinctProductionDatesAsync(int machineId)
    {
        var csv = await fx.ScalarAsync<string>($"SELECT STRING_AGG(CONVERT(CHAR(10), d, 23), ',') FROM (SELECT DISTINCT ProductionDate AS d FROM spc.Inspection WHERE MachineId = {machineId}) AS x");
        return csv.Split(',').Select(DateOnly.Parse).ToList();
    }

    [Fact]
    public async Task Out_of_spec_and_defect_surge_raise_alarms_once()
    {
        var s = await NewStreamAsync("S2-IM-03", "TST-ALM-SURGE");
        await fx.ExecuteAsync($"""
            INSERT mst.Threshold (PlantCode, ThresholdCode, MachineId, Value) VALUES ('SEAU', 'SURGE_COUNT', {s.MachineId}, 5), ('SEAU', 'SURGE_WINDOW_MIN', {s.MachineId}, 60);
            """);

        // 규격 이탈: 관리한계 없이도, 초품에서도 알린다
        var oos = Subgroup(s, DateTimeOffset.UtcNow.AddMinutes(-20), 10.0m, 11.3m, 10.1m, confirm: true) with { ProductionType = ProductionTypes.First };
        var r1 = (await (await s.Inspector.PostAsJsonAsync("/api/inspections", oos)).Content.ReadFromJsonAsync<InspectionSubmitResponse>())!;
        Assert.Equal([AlarmRules.OutOfSpec], r1.RaisedAlarms);
        var oosAlarm = Assert.Single((await s.Inspector.GetFromJsonAsync<List<AlarmSummaryDto>>($"/api/alarms?machineId={s.MachineId}"))!);
        Assert.Equal(11.3m, oosAlarm.ObservedValue);
        Assert.Equal(11.00m, oosAlarm.LimitValue);

        // 불량 급증: 60분 안에 B 유형 합계 5 이상 → 1건, 이후 같은 창에서는 추가 없음
        var at = DateTimeOffset.UtcNow.AddMinutes(-10);
        async Task<IReadOnlyList<string>> Defect(int qty) => (await (await s.Inspector.PostAsJsonAsync("/api/inspections",
            new InspectionSubmitRequest(Guid.NewGuid(), s.MachineId, s.PartId, ProductionTypes.Mass, at, null, null, false, [], [new DefectInput("B", qty, null, null)])))
            .Content.ReadFromJsonAsync<InspectionSubmitResponse>())!.RaisedAlarms ?? [];

        Assert.Empty(await Defect(3));
        Assert.Equal([AlarmRules.DefectSurge], await Defect(2));
        Assert.Empty(await Defect(4));
        Assert.Equal(1, await fx.ScalarAsync<int>($"SELECT COUNT(*) FROM alm.Alarm WHERE RuleCode = 'DEFECT_SURGE' AND MachineId = {s.MachineId}"));
        Assert.Equal(5m, await fx.ScalarAsync<decimal>($"SELECT ObservedValue FROM alm.Alarm WHERE RuleCode = 'DEFECT_SURGE' AND MachineId = {s.MachineId}"));
    }

    [Fact]
    public async Task Alarm_ack_close_and_notes_follow_the_workflow()
    {
        var s = await NewStreamAsync("S1-IM-02", "TST-ALM-FLOW");
        var r = (await (await s.Inspector.PostAsJsonAsync("/api/inspections",
            Subgroup(s, DateTimeOffset.UtcNow.AddMinutes(-5), 8.80m, 10.0m, 10.0m, confirm: true))).Content.ReadFromJsonAsync<InspectionSubmitResponse>())!;
        Assert.Equal([AlarmRules.OutOfSpec], r.RaisedAlarms);
        var alarmId = await fx.ScalarAsync<long>($"SELECT AlarmId FROM alm.Alarm WHERE InspectionId = {r.InspectionId}");
        var managerId = await fx.ScalarAsync<int>($"SELECT UserId FROM sec.AppUser WHERE EmployeeNo = '{Demo.ManagerNo}'");

        var ack = (await (await s.Inspector.PostAsJsonAsync($"/api/alarms/{alarmId}/ack", new AlarmAckRequest(managerId, "Re-measured, same result")))
            .Content.ReadFromJsonAsync<AlarmDetailDto>())!;
        Assert.Equal(AlarmStatuses.Ack, ack.Alarm.Status);
        Assert.Equal("Kim Minsu", ack.AckByName);
        Assert.Equal("QA Manager (demo)", ack.Alarm.AssigneeName);
        Assert.Equal(HttpStatusCode.Conflict, (await s.Inspector.PostAsJsonAsync($"/api/alarms/{alarmId}/ack", new AlarmAckRequest(null, null))).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await s.Inspector.PostAsJsonAsync($"/api/alarms/{alarmId}/close", new AlarmCloseRequest("Fixed"))).StatusCode);
        var noNote = await s.Manager.PostAsJsonAsync($"/api/alarms/{alarmId}/close", new AlarmCloseRequest(" "));
        Assert.Equal(HttpStatusCode.BadRequest, noNote.StatusCode);
        Assert.Equal(ApiErrorCodes.ReasonRequired, await noNote.ErrorCodeAsync());

        (await s.Manager.PostAsJsonAsync($"/api/alarms/{alarmId}/notes", new AlarmNoteRequest("Gate insert replaced"))).EnsureSuccessStatusCode();
        var closed = (await (await s.Manager.PostAsJsonAsync($"/api/alarms/{alarmId}/close", new AlarmCloseRequest("Mold cleaned; 5 parts re-checked OK")))
            .Content.ReadFromJsonAsync<AlarmDetailDto>())!;
        Assert.Equal(AlarmStatuses.Closed, closed.Alarm.Status);
        Assert.Equal("Kim Minsu", closed.AckByName);           // 확인자는 유지
        Assert.Equal("QA Manager (demo)", closed.ClosedByName);
        Assert.Equal(3, closed.Notes.Count);
        Assert.Equal(HttpStatusCode.Conflict, (await s.Manager.PostAsJsonAsync($"/api/alarms/{alarmId}/close", new AlarmCloseRequest("Again"))).StatusCode);

        // 상태 이력(temporal) + 외부 이벤트: 생성·확인·종결
        Assert.Equal(2, await fx.ScalarAsync<int>($"SELECT COUNT(*) FROM alm.Alarm_History WHERE AlarmId = {alarmId}"));
        Assert.Equal(3, await fx.ScalarAsync<int>($"SELECT COUNT(*) FROM ifc.OutboundEvent e JOIN alm.Alarm a ON e.AggregateId = CONVERT(VARCHAR(50), a.AlarmGuid) WHERE a.AlarmId = {alarmId}"));
        Assert.Equal(HttpStatusCode.NotFound, (await s.Inspector.GetAsync("/api/alarms/999999999")).StatusCode);
    }

    private sealed class FakeSender(string channel, bool fail) : INotificationSender
    {
        public List<(string Target, AlarmSummaryDto Alarm)> Sent { get; } = [];
        public string Channel => channel;
        public bool IsConfigured => true;

        public Task<string?> SendAsync(string target, AlarmSummaryDto alarm, CancellationToken ct)
        {
            if (fail)
                throw new HttpRequestException("Teams webhook returned 502 Bad Gateway.");
            Sent.Add((target, alarm));
            return Task.FromResult<string?>("msg-" + alarm.AlarmId);
        }
    }

    [Fact]
    public async Task Dispatcher_sends_retries_with_backoff_and_gives_up()
    {
        var s = await NewStreamAsync("S2-IM-01", "TST-ALM-SEND");
        var r = (await (await s.Inspector.PostAsJsonAsync("/api/inspections",
            Subgroup(s, DateTimeOffset.UtcNow.AddMinutes(-3), 11.50m, 10.0m, 10.0m, confirm: true))).Content.ReadFromJsonAsync<InspectionSubmitResponse>())!;
        var alarmId = await fx.ScalarAsync<long>($"SELECT AlarmId FROM alm.Alarm WHERE InspectionId = {r.InspectionId}");

        var email = new FakeSender("EMAIL", fail: false);
        var teams = new FakeSender("TEAMS", fail: true);
        var dispatcher = new NotificationDispatcher(fx.Factory.Services.GetRequiredService<SqlConnectionFactory>(), [email, teams], TimeProvider.System);

        await dispatcher.DispatchDueAsync(500, CancellationToken.None);
        Assert.Contains(email.Sent, x => x.Alarm.AlarmId == alarmId && x.Target.Contains(TestEmail));
        Assert.Equal("SENT", await fx.ScalarAsync<string>($"SELECT Status FROM alm.Notification WHERE AlarmId = {alarmId} AND Channel = 'EMAIL'"));
        Assert.Equal("FAILED", await fx.ScalarAsync<string>($"SELECT Status FROM alm.Notification WHERE AlarmId = {alarmId} AND Channel = 'TEAMS'"));
        Assert.Equal(1, await fx.ScalarAsync<int>($"SELECT Attempts FROM alm.Notification WHERE AlarmId = {alarmId} AND Channel = 'TEAMS'"));
        Assert.Equal(1, await fx.ScalarAsync<int>($"SELECT COUNT(*) FROM alm.Notification WHERE AlarmId = {alarmId} AND Channel = 'TEAMS' AND NextAttemptAt > SYSUTCDATETIME() AND LastError LIKE '%502%'"));

        // 재시도 시각 전에는 다시 꺼내지 않는다
        await dispatcher.DispatchDueAsync(500, CancellationToken.None);
        Assert.Equal(1, await fx.ScalarAsync<int>($"SELECT Attempts FROM alm.Notification WHERE AlarmId = {alarmId} AND Channel = 'TEAMS'"));

        // 마지막 시도까지 실패하면 DEAD
        await fx.ExecuteAsync($"UPDATE alm.Notification SET Attempts = {NotificationDispatcher.MaxAttempts - 1}, NextAttemptAt = DATEADD(MINUTE, -1, SYSUTCDATETIME()) WHERE AlarmId = {alarmId} AND Channel = 'TEAMS'");
        await dispatcher.DispatchDueAsync(500, CancellationToken.None);
        Assert.Equal("DEAD", await fx.ScalarAsync<string>($"SELECT Status FROM alm.Notification WHERE AlarmId = {alarmId} AND Channel = 'TEAMS'"));
        Assert.Single(email.Sent, x => x.Alarm.AlarmId == alarmId);   // 성공한 메일은 다시 보내지 않음

        // 채널 설정이 하나도 없으면 아무것도 꺼내지 않는다 (PENDING 유지)
        Assert.Equal(new DispatchResult(0, 0, 0, 0),
            await new NotificationDispatcher(fx.Factory.Services.GetRequiredService<SqlConnectionFactory>(), [], TimeProvider.System).DispatchDueAsync(10, CancellationToken.None));
    }
}
