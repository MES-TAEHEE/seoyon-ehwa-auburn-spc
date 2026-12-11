using System.Net;
using System.Net.Http.Json;
using SEau.Spc.Contracts;

namespace SEau.Spc.Api.Tests;

/// <summary>웹 화면용 대시보드 API: 라인 목록, 스트림 목록, 일일 5-panel, 검사 이력 날짜 필터</summary>
[Collection(ApiCollection.Name)]
public sealed class DashboardTests(ApiFixture fx)
{
    [Fact]
    public async Task Dashboard_requires_sign_in()
    {
        var anon = fx.Factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/dashboard/daily")).StatusCode);
    }

    [Fact]
    public async Task Lines_streams_and_daily_board_respond_for_any_user()
    {
        var c = fx.Client((await fx.LoginAsync(Demo.InspectorNo, Demo.InspectorPin)).AccessToken);

        var lines = await c.GetFromJsonAsync<List<LineDto>>("/api/dashboard/lines");
        Assert.Contains(lines!, l => l.LineCode == "S1");
        Assert.Contains(lines!, l => l.LineCode == "S2");

        var streams = await c.GetFromJsonAsync<List<StreamDto>>("/api/dashboard/streams?days=30");
        Assert.NotNull(streams);
        Assert.All(streams!, s => Assert.True(s.SubgroupCount > 0));

        var daily = await c.GetFromJsonAsync<DailyDashboardDto>("/api/dashboard/daily");
        Assert.NotNull(daily);
        Assert.True(daily!.TvRotateSeconds > 0);
        Assert.True(daily.Kpi.DefectQty >= 0);
        Assert.All(daily.DefectPareto, p => Assert.InRange(p.CumulativePct, 0m, 100.0001m));

        var s1 = lines!.First(l => l.LineCode == "S1");
        var lineOnly = await c.GetFromJsonAsync<DailyDashboardDto>($"/api/dashboard/daily?lineId={s1.LineId}");
        Assert.Equal(s1.LineId, lineOnly!.LineId);
        Assert.All(lineOnly.Streams, s => Assert.Equal(s1.LineId, s.LineId));
    }

    [Fact]
    public async Task Inspection_list_filters_by_production_date()
    {
        var c = fx.Client((await fx.LoginAsync(Demo.InspectorNo, Demo.InspectorPin)).AccessToken);
        var rows = await c.GetFromJsonAsync<List<InspectionSummaryDto>>("/api/inspections?date=2000-01-01");
        Assert.Empty(rows!);
    }
}
