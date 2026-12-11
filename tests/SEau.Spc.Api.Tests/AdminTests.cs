using System.Net;
using System.Net.Http.Json;
using SEau.Spc.Contracts;

namespace SEau.Spc.Api.Tests;

/// <summary>기준정보 관리 API (W-08 ~ W-11): 권한, 검증, 금형 교체, 임계값 범위, 코드 승격, 사용자·수신 그룹</summary>
[Collection(ApiCollection.Name)]
public sealed class AdminTests(ApiFixture fx)
{
    private sealed record IdResult(int MachineId, int PartId, int CtqId, int ThresholdId, int UserId, int GroupId, long RunId);

    private async Task<HttpClient> ManagerAsync() => fx.Client((await fx.LoginAsync(Demo.ManagerNo, Demo.ManagerPin)).AccessToken);

    [Fact]
    public async Task Set_pin_command_bootstraps_an_admin_without_config()
    {
        await fx.ExecuteAsync("INSERT sec.AppUser (PlantCode, EmployeeNo, DisplayName) VALUES ('SEAU', '9300', N'Bootstrap admin');");
        var seeder = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<SEau.Spc.Infrastructure.DevSeeder>(fx.Factory.Services);

        await Assert.ThrowsAsync<ArgumentException>(() => seeder.SetPinAsync("SEAU", "9300", "1234", default));   // 연속 숫자
        await Assert.ThrowsAsync<ArgumentException>(() => seeder.SetPinAsync("SEAU", "0000-none", "4826", default));

        Assert.Equal("Bootstrap admin", await seeder.SetPinAsync("SEAU", "9300", "4826", default));
        Assert.False(string.IsNullOrEmpty((await fx.LoginAsync("9300", "4826")).AccessToken));

        // 다시 설정하면 새 PIN 으로 바뀐다 (잠금 해제 겸용)
        await seeder.SetPinAsync("SEAU", "9300", "7391", default);
        Assert.False(string.IsNullOrEmpty((await fx.LoginAsync("9300", "7391")).AccessToken));
    }

    [Fact]
    public async Task Inspector_cannot_open_master_data()
    {
        var c = fx.Client((await fx.LoginAsync(Demo.InspectorNo, Demo.InspectorPin)).AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync("/api/admin/machines")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("/api/admin/parts",
            new PartSaveRequest(null, "X-1", "X", null, null, null, true, true))).StatusCode);
    }

    [Fact]
    public async Task Mold_change_replaces_the_running_part_and_tablets_see_it()
    {
        var c = await ManagerAsync();
        var machines = await c.GetFromJsonAsync<List<MachineAdminDto>>("/api/admin/machines");
        var m = machines!.First(x => x.MachineCode == "S2-IM-02");
        Assert.NotEmpty(m.OpenRuns);
        Assert.Equal("SEAU:M:S2-IM-02", m.QrCode);

        var part = await (await c.PostAsJsonAsync("/api/admin/parts",
            new PartSaveRequest(null, " t-84790-mc01 ", "Mold change test part", "hmma", "Test car", null, true, true))).Content.ReadFromJsonAsync<IdResult>();
        var dup = await c.PostAsJsonAsync("/api/admin/parts", new PartSaveRequest(null, "T-84790-MC01", "Dup", null, null, null, true, true));
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);

        var run = await c.PostAsJsonAsync("/api/admin/runs", new StartRunRequest(m.MachineId, part!.PartId, "mt-01", 2, EndOthers: true));
        run.EnsureSuccessStatusCode();
        var again = await c.PostAsJsonAsync("/api/admin/runs", new StartRunRequest(m.MachineId, part.PartId, "MT-01", 2, EndOthers: false));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);

        var scan = await c.GetFromJsonAsync<ScanResponse>("/api/master/scan/SEAU:M:S2-IM-02");
        var only = Assert.Single(scan!.RunningParts);
        Assert.Equal("T-84790-MC01", only.Part.PartNo);
        Assert.Equal("MT-01", only.MoldCode);

        var history = await c.GetFromJsonAsync<List<RunAdminDto>>($"/api/admin/machines/{m.MachineId}/runs");
        Assert.Contains(history!, r => r.EndedAt is not null && r.PartId != part.PartId);

        var runId = (await run.Content.ReadFromJsonAsync<IdResult>())!.RunId;
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsync($"/api/admin/runs/{runId}/end", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostAsync($"/api/admin/runs/{runId}/end", null)).StatusCode);
        scan = await c.GetFromJsonAsync<ScanResponse>("/api/master/scan/SEAU:M:S2-IM-02");
        Assert.Empty(scan!.RunningParts);
    }

    [Fact]
    public async Task Ctq_rules_are_checked()
    {
        var c = await ManagerAsync();
        var part = await (await c.PostAsJsonAsync("/api/admin/parts",
            new PartSaveRequest(null, "T-CTQ-01", "CTQ test part", null, null, null, true, true))).Content.ReadFromJsonAsync<IdResult>();
        CtqSaveRequest Ctq(string chart, int n, decimal? lsl, decimal? usl, decimal? target = null)
            => new(null, part!.PartId, "h-rib", "Rib height", "리브 높이", "DIMENSION", "mm", 2, target, lsl, usl, n, chart, 120, "TABLET", false, "Height gauge", 1, true);

        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/admin/ctqs", Ctq("XBAR_R", 1, 6.1m, 6.3m))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/admin/ctqs", Ctq("I_MR", 3, 6.1m, 6.3m))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/admin/ctqs", Ctq("XBAR_R", 5, 6.3m, 6.1m))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/admin/ctqs", Ctq("XBAR_R", 5, 6.1m, 6.3m, target: 7m))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/admin/ctqs", Ctq("XBAR_R", 5, null, null))).StatusCode);

        var ok = await c.PostAsJsonAsync("/api/admin/ctqs", Ctq("XBAR_R", 5, 6.12m, 6.28m, 6.2m));
        ok.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await c.PostAsJsonAsync("/api/admin/ctqs", Ctq("XBAR_R", 5, 6.12m, 6.28m))).StatusCode);

        var list = await c.GetFromJsonAsync<List<CtqAdminDto>>($"/api/admin/ctqs?partId={part!.PartId}");
        var saved = Assert.Single(list!);
        Assert.Equal("H-RIB", saved.CtqCode);
        Assert.False(saved.HasApprovedLimit);
        var forTablet = await c.GetFromJsonAsync<List<CtqDto>>($"/api/master/parts/{part.PartId}/ctqs");
        Assert.Equal(6.28m, Assert.Single(forTablet!).Usl);
    }

    [Fact]
    public async Task Threshold_override_wins_and_can_be_removed()
    {
        var c = await ManagerAsync();
        var machine = (await c.GetFromJsonAsync<List<MachineAdminDto>>("/api/admin/machines"))!.First(x => x.MachineCode == "S1-IM-03");
        var res = await c.PostAsJsonAsync("/api/admin/thresholds", new ThresholdSaveRequest(null, "CPK_TARGET", null, machine.MachineId, null, 1.33m, "Customer request"));
        res.EnsureSuccessStatusCode();
        var id = (await res.Content.ReadFromJsonAsync<IdResult>())!.ThresholdId;

        Assert.Equal(1.33m, await fx.ScalarAsync<decimal>($"SELECT Value FROM mst.fnThreshold('SEAU', 'CPK_TARGET', NULL, {machine.MachineId}, NULL)"));
        Assert.Equal(HttpStatusCode.Conflict, (await c.PostAsJsonAsync("/api/admin/thresholds",
            new ThresholdSaveRequest(null, "CPK_TARGET", null, machine.MachineId, null, 1.5m, null))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/admin/thresholds",
            new ThresholdSaveRequest(null, "CPK_TARGET", null, machine.MachineId, null, 9m, null))).StatusCode);

        var all = await c.GetFromJsonAsync<List<ThresholdDto>>("/api/admin/thresholds");
        var plantDefault = all!.First(t => t.ThresholdCode == "CPK_TARGET" && t.MachineId is null && t.LineId is null && t.PartId is null);
        Assert.Equal(HttpStatusCode.Conflict, (await c.DeleteAsync($"/api/admin/thresholds/{plantDefault.ThresholdId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await c.DeleteAsync($"/api/admin/thresholds/{id}")).StatusCode);
        Assert.Equal(plantDefault.Value, await fx.ScalarAsync<decimal>($"SELECT Value FROM mst.fnThreshold('SEAU', 'CPK_TARGET', NULL, {machine.MachineId}, NULL)"));
    }

    [Fact]
    public async Task Promoted_defect_code_opens_a_revision_and_reaches_tablets()
    {
        var c = await ManagerAsync();
        var req = new DefectCodeSaveRequest(true, "zt", "Clip tower whitening", "클립 백화", 28, "#7A5195", true, "Rev.T1", null, "Clip tower whitening");
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsJsonAsync("/api/admin/defect-codes", req)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await c.PostAsJsonAsync("/api/admin/defect-codes", req)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/admin/defect-codes", req with { DefectCode = "ZU", ColorHex = "purple" })).StatusCode);

        var revisions = await c.GetFromJsonAsync<List<DefectRevisionDto>>("/api/admin/defect-codes/revisions");
        var rev = revisions!.Single(r => r.RevisionNo == "Rev.T1");
        Assert.Equal(1, rev.CodeCount);
        Assert.Contains("ZT", rev.Summary);

        var codes = await c.GetFromJsonAsync<List<DefectCodeDto>>("/api/master/defect-codes");
        Assert.Contains(codes!, x => x.DefectCode == "ZT" && x.ColorHex == "#7A5195");

        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsJsonAsync("/api/admin/defect-codes", req with { IsNew = false, IsActive = false })).StatusCode);
        codes = await c.GetFromJsonAsync<List<DefectCodeDto>>("/api/master/defect-codes");
        Assert.DoesNotContain(codes!, x => x.DefectCode == "ZT");
        var admin = await c.GetFromJsonAsync<List<DefectCodeAdminDto>>("/api/admin/defect-codes");
        Assert.Contains(admin!, x => x.DefectCode == "ZT" && !x.IsActive && x.PromotedFromReason == "Clip tower whitening");
    }

    [Fact]
    public async Task Only_admins_manage_accounts_and_new_users_can_sign_in()
    {
        await fx.ExecuteAsync("""
            IF NOT EXISTS (SELECT 1 FROM sec.AppUser WHERE EmployeeNo = '9100')
            BEGIN
                INSERT sec.AppUser (PlantCode, EmployeeNo, DisplayName) VALUES ('SEAU', '9100', N'Admin Test');
                INSERT sec.UserRole (UserId, RoleCode) SELECT UserId, 'SYS_ADMIN' FROM sec.AppUser WHERE EmployeeNo = '9100';
            END
            """);
        var manager = await ManagerAsync();
        var adminId = await fx.ScalarAsync<int>("SELECT UserId FROM sec.AppUser WHERE EmployeeNo = '9100'");
        (await manager.PutAsJsonAsync($"/api/users/{adminId}/pin", new SetPinRequest("4826"))).EnsureSuccessStatusCode();
        var admin = fx.Client((await fx.LoginAsync("9100", "4826")).AccessToken);

        var create = new UserSaveRequest(null, "1777", "New Inspector", null, "new.inspector@seau.example.com", "es", true, [Roles.Inspector], "7391");
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PostAsJsonAsync("/api/admin/users", create)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/users", create with { InitialPin = "1234" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/users", create with { Email = "not-an-email" })).StatusCode);
        var res = await admin.PostAsJsonAsync("/api/admin/users", create);
        res.EnsureSuccessStatusCode();
        var newId = (await res.Content.ReadFromJsonAsync<IdResult>())!.UserId;

        var login = await fx.LoginAsync("1777", "7391");
        Assert.True(login.MustChangePin);
        Assert.Equal(new[] { Roles.Inspector }, login.User.Roles);

        // 역할 변경 → 열린 세션 종료
        (await admin.PostAsJsonAsync("/api/admin/users", create with { UserId = newId, Roles = [Roles.Inspector, Roles.Viewer], InitialPin = null })).EnsureSuccessStatusCode();
        Assert.Equal(0, await fx.ScalarAsync<int>($"SELECT COUNT(*) FROM sec.LoginSession WHERE UserId = {newId} AND EndedAt IS NULL"));

        // 자기 관리자 권한은 못 뺀다
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/users",
            new UserSaveRequest(adminId, "9100", "Admin Test", null, null, "en", true, [Roles.QaManager], null))).StatusCode);

        var users = await manager.GetFromJsonAsync<List<UserAdminDto>>("/api/admin/users");
        var u = users!.Single(x => x.UserId == newId);
        Assert.Equal(new[] { "INSPECTOR", "VIEWER" }, u.Roles);
        Assert.True(u.HasPin);
        Assert.NotNull(u.LastLoginAt);
    }

    [Fact]
    public async Task Recipient_group_keeps_users_and_shared_mailboxes()
    {
        var c = await ManagerAsync();
        var users = await c.GetFromJsonAsync<List<UserAdminDto>>("/api/admin/users");
        var manager = users!.First(u => u.EmployeeNo == Demo.ManagerNo);
        var req = new RecipientGroupSaveRequest(null, "t night shift", "Night shift leads", "Teams:Night", true, [manager.UserId], ["night-leads@seau.example.com", " NIGHT-LEADS@seau.example.com "]);

        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/admin/recipient-groups", req with { ExternalEmails = ["nope"] })).StatusCode);
        var res = await c.PostAsJsonAsync("/api/admin/recipient-groups", req);
        res.EnsureSuccessStatusCode();
        var id = (await res.Content.ReadFromJsonAsync<IdResult>())!.GroupId;

        var g = (await c.GetFromJsonAsync<List<RecipientGroupDto>>("/api/admin/recipient-groups"))!.Single(x => x.GroupId == id);
        Assert.Equal("T_NIGHT_SHIFT", g.GroupCode);
        Assert.Equal(2, g.Members.Count);

        (await c.PostAsJsonAsync("/api/admin/recipient-groups", req with { GroupId = id, UserIds = [], ExternalEmails = ["night-leads@seau.example.com"] })).EnsureSuccessStatusCode();
        g = (await c.GetFromJsonAsync<List<RecipientGroupDto>>("/api/admin/recipient-groups"))!.Single(x => x.GroupId == id);
        var only = Assert.Single(g.Members);
        Assert.Null(only.UserId);
    }
}
