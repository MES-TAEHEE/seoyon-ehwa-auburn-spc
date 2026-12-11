using System.Net;
using System.Net.Http.Json;
using SEau.Spc.Contracts;

namespace SEau.Spc.Api.Tests;

/// <summary>분석 화면 API: 월 대시보드(W-02), 다차원 파레토(W-05), 불량률 보고 + 특이사항(W-06)</summary>
[Collection(ApiCollection.Name)]
public sealed class AnalyticsTests(ApiFixture fx)
{
    private static string D(DateOnly d) => d.ToString("yyyy-MM-dd");

    [Fact]
    public async Task Monthly_dashboard_has_a_point_per_day_and_twelve_alarm_months()
    {
        var c = fx.Client((await fx.LoginAsync(Demo.InspectorNo, Demo.InspectorPin)).AccessToken);
        var m = await c.GetFromJsonAsync<MonthlyDashboardDto>("/api/dashboard/monthly");
        Assert.NotNull(m);
        Assert.Equal(12, m!.AlarmTrend.Count);
        Assert.Equal(m.Days.Count, m.DefectRate.Count);
        Assert.All(m.CpkTrend, r => Assert.Equal(m.Days.Count, r.Days.Count));
        Assert.All(m.AlarmTrend, a => Assert.Equal(a.Total, a.ByRule.Values.Sum()));

        var bad = await c.GetAsync("/api/dashboard/monthly?year=2026&month=13");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task Pareto_accepts_every_dimension_and_rejects_unknown()
    {
        var c = fx.Client((await fx.LoginAsync(Demo.InspectorNo, Demo.InspectorPin)).AccessToken);
        var to = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        var from = to.AddDays(-30);
        foreach (var dim in ParetoDimensions.All)
        {
            var p = await c.GetFromJsonAsync<ParetoResponse>($"/api/dashboard/pareto?dimension={dim}&from={D(from)}&to={D(to)}");
            Assert.Equal(dim, p!.Dimension);
            Assert.Equal(p.TotalQty, p.Items.Sum(i => i.Qty));
            if (p.Items.Count > 0 && dim != ParetoDimensions.Date)
                Assert.InRange(p.Items[^1].CumulativePct, 99.5m, 100.0001m);
        }
        var bad = await c.GetAsync($"/api/dashboard/pareto?dimension=COLOR&from={D(from)}&to={D(to)}");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task Defect_rate_fills_every_day_and_rows_add_up()
    {
        var c = fx.Client((await fx.LoginAsync(Demo.InspectorNo, Demo.InspectorPin)).AccessToken);
        var to = DateOnly.FromDateTime(DateTime.UtcNow);
        var from = to.AddDays(-6);
        foreach (var by in DefectRateBreakdowns.All)
        {
            var r = await c.GetFromJsonAsync<DefectRateResponse>($"/api/dashboard/defect-rate?from={D(from)}&to={D(to)}&breakdown={by}");
            Assert.Equal(7, r!.Trend.Count);
            Assert.Equal(r.Total.DefectQty, r.Rows.Sum(x => x.DefectQty));
            Assert.Equal(r.Total.ProducedQty, r.Rows.Sum(x => x.ProducedQty));
            Assert.All(r.Rows, x => Assert.Equal(x.DefectQty, x.ByCode.Values.Sum()));
        }
        var monthly = await c.GetFromJsonAsync<DefectRateResponse>($"/api/dashboard/defect-rate?from={D(from.AddMonths(-2))}&to={D(to)}&granularity=MONTH&breakdown=LINE");
        Assert.InRange(monthly!.Trend.Count, 3, 4);
    }

    [Fact]
    public async Task Report_note_is_manager_only_and_round_trips()
    {
        var day = new DateOnly(2001, 2, 3);
        var inspector = fx.Client((await fx.LoginAsync(Demo.InspectorNo, Demo.InspectorPin)).AccessToken);
        var denied = await inspector.PutAsJsonAsync("/api/dashboard/report-notes", new ReportNoteRequest(day, null, "x"));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var manager = fx.Client((await fx.LoginAsync(Demo.ManagerNo, Demo.ManagerPin)).AccessToken);
        var saved = await manager.PutAsJsonAsync("/api/dashboard/report-notes", new ReportNoteRequest(day, null, "  Mold #3 cleaned, short shots stopped  "));
        saved.EnsureSuccessStatusCode();
        var note = await saved.Content.ReadFromJsonAsync<ReportNoteDto>();
        Assert.Equal("Mold #3 cleaned, short shots stopped", note!.Note);

        var report = await manager.GetFromJsonAsync<DefectRateResponse>($"/api/dashboard/defect-rate?from={D(day)}&to={D(day)}");
        Assert.Contains(report!.Notes, n => n.ProductionDate == day && n.LineId is null);

        var cleared = await manager.PutAsJsonAsync("/api/dashboard/report-notes", new ReportNoteRequest(day, null, ""));
        Assert.Equal(HttpStatusCode.NoContent, cleared.StatusCode);
        report = await manager.GetFromJsonAsync<DefectRateResponse>($"/api/dashboard/defect-rate?from={D(day)}&to={D(day)}");
        Assert.DoesNotContain(report!.Notes, n => n.ProductionDate == day);
    }
}
