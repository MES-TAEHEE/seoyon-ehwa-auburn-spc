using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SEau.Spc.Contracts;

namespace SEau.Spc.Api.Tests;

internal static class Http
{
    public static async Task<string?> ErrorCodeAsync(this HttpResponseMessage res)
    {
        var json = await res.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("code", out var c) ? c.GetString() : null;
    }
}

[Collection(ApiCollection.Name)]
public sealed class AuthAndDeviceTests(ApiFixture fx)
{
    [Fact]
    public async Task Pin_login_returns_token_roles_and_opens_session()
    {
        var login = await fx.LoginAsync(Demo.InspectorNo, Demo.InspectorPin);

        Assert.False(string.IsNullOrEmpty(login.AccessToken));
        Assert.Contains(Roles.Inspector, login.User.Roles);
        Assert.Equal(1, await fx.ScalarAsync<int>($"SELECT COUNT(*) FROM sec.LoginSession WHERE SessionId = '{login.SessionId}' AND EndedAt IS NULL"));

        var me = await fx.Client(login.AccessToken).GetFromJsonAsync<UserInfo>("/api/auth/me");
        Assert.Equal(Demo.InspectorNo, me!.EmployeeNo);
    }

    [Fact]
    public async Task Wrong_pin_is_rejected_and_account_locks_after_five_failures()
    {
        var manager = await fx.LoginAsync(Demo.ManagerNo, Demo.ManagerPin);
        var userId = await fx.ScalarAsync<int>($"SELECT UserId FROM sec.AppUser WHERE EmployeeNo = '{ApiFixture.LockUserNo}'");
        (await fx.Client(manager.AccessToken).PutAsJsonAsync($"/api/users/{userId}/pin", new SetPinRequest("4826"))).EnsureSuccessStatusCode();

        var anon = fx.Client();
        for (var i = 1; i <= 4; i++)
        {
            var bad = await anon.PostAsJsonAsync("/api/auth/pin", new PinLoginRequest(ApiFixture.LockUserNo, "0000"));
            Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
            Assert.Equal(ApiErrorCodes.InvalidCredentials, await bad.ErrorCodeAsync());
        }
        var fifth = await anon.PostAsJsonAsync("/api/auth/pin", new PinLoginRequest(ApiFixture.LockUserNo, "0000"));
        Assert.Equal((HttpStatusCode)423, fifth.StatusCode);

        // 잠긴 동안에는 맞는 PIN 도 거부
        var correct = await anon.PostAsJsonAsync("/api/auth/pin", new PinLoginRequest(ApiFixture.LockUserNo, "4826"));
        Assert.Equal((HttpStatusCode)423, correct.StatusCode);

        // 모든 시도가 감사 이벤트로 남는다
        Assert.True(await fx.ScalarAsync<int>($"SELECT COUNT(*) FROM sec.AuthEvent WHERE UserId = {userId}") >= 6);
    }

    [Fact]
    public async Task Weak_pin_is_rejected()
    {
        var manager = await fx.LoginAsync(Demo.ManagerNo, Demo.ManagerPin);
        var res = await fx.Client(manager.AccessToken).PutAsJsonAsync("/api/users/1000/pin", new SetPinRequest("1234"));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal(ApiErrorCodes.Validation, await res.ErrorCodeAsync());
    }

    [Fact]
    public async Task Api_requires_token_and_inspector_cannot_use_manager_endpoints()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await fx.Client().GetAsync("/api/master/defect-codes")).StatusCode);

        var inspector = await fx.LoginAsync(Demo.InspectorNo, Demo.InspectorPin);
        var res = await fx.Client(inspector.AccessToken).PostAsJsonAsync("/api/devices/register",
            new DeviceRegisterRequest(Guid.NewGuid(), DeviceTypes.Tablet, "X", null, null, null));
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task Logout_invalidates_the_token_immediately()
    {
        var login = await fx.LoginAsync(Demo.Inspector2No, Demo.Inspector2Pin);
        var client = fx.Client(login.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/auth/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task Device_key_is_checked_and_blocking_ends_device_sessions()
    {
        var device = await fx.RegisterDeviceAsync("S1-TAB-BLOCK");

        var ok = await fx.Client(device: device).PostAsJsonAsync("/api/devices/me/heartbeat", new DeviceHeartbeatRequest("1.0.1"));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        var wrong = fx.Client(device: device with { DeviceKey = "wrong" });
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrong.PostAsJsonAsync("/api/devices/me/heartbeat", new DeviceHeartbeatRequest(null))).StatusCode);

        // 이 기기에서 검사원이 로그인한 상태
        var onDevice = await fx.LoginAsync(Demo.InspectorNo, Demo.InspectorPin, device);
        Assert.Equal(HttpStatusCode.OK, (await fx.Client(onDevice.AccessToken).GetAsync("/api/auth/me")).StatusCode);

        // 시스템관리자 역할을 매니저에게 임시 부여해 차단
        var managerId = await fx.ScalarAsync<int>($"SELECT UserId FROM sec.AppUser WHERE EmployeeNo = '{Demo.ManagerNo}'");
        await fx.ScalarAsync<int>($"IF NOT EXISTS (SELECT 1 FROM sec.UserRole WHERE UserId = {managerId} AND RoleCode = 'SYS_ADMIN') INSERT sec.UserRole (UserId, RoleCode) VALUES ({managerId}, 'SYS_ADMIN'); SELECT 1;");
        var admin = await fx.LoginAsync(Demo.ManagerNo, Demo.ManagerPin);
        var block = await fx.Client(admin.AccessToken).PostAsJsonAsync($"/api/devices/{device.DeviceId}/block", new DeviceBlockRequest("Lost on S1 floor"));
        Assert.Equal(HttpStatusCode.NoContent, block.StatusCode);

        var blocked = await fx.Client(device: device).PostAsJsonAsync("/api/devices/me/heartbeat", new DeviceHeartbeatRequest(null));
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        Assert.Equal(ApiErrorCodes.DeviceBlocked, await blocked.ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await fx.Client(onDevice.AccessToken).GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task Fingerprint_flow_consent_enroll_sync_login_and_replay()
    {
        var device = await fx.RegisterDeviceAsync("S1-TAB-FP");
        var manager = await fx.LoginAsync(Demo.ManagerNo, Demo.ManagerPin, device);
        var mgr = fx.Client(manager.AccessToken, device);
        var userId = await fx.ScalarAsync<int>($"SELECT UserId FROM sec.AppUser WHERE EmployeeNo = '{Demo.InspectorNo}'");
        var template = new byte[] { 0x46, 0x4D, 0x52, 0x00, 0x20, 0x32, 0x30, 0x00, 0x01, 0x02, 0x03 };

        // 동의 없이 등록 불가
        var noConsentUser = await fx.ScalarAsync<int>($"SELECT UserId FROM sec.AppUser WHERE EmployeeNo = '{Demo.Inspector2No}'");
        var denied = await mgr.PostAsJsonAsync("/api/biometrics/templates",
            new EnrollRequest(noConsentUser, 2, 1, 80, Convert.ToBase64String(template), "Test", "Sim"));
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);

        (await mgr.PostAsJsonAsync("/api/biometrics/consents",
            new ConsentRequest(userId, ConsentDecisions.Granted, "v1-draft", DateTimeOffset.UtcNow.AddMinutes(-1), "HR-binder-01", null))).EnsureSuccessStatusCode();
        var enroll = await mgr.PostAsJsonAsync("/api/biometrics/templates",
            new EnrollRequest(userId, 2, 1, 82, Convert.ToBase64String(template), "Test", "Sim"));
        enroll.EnsureSuccessStatusCode();
        var templateId = (await enroll.Content.ReadFromJsonAsync<EnrollResponse>())!.TemplateId;

        // DB 에는 암호문만 저장
        var stored = await fx.ScalarAsync<byte[]>($"SELECT TemplateCipher FROM sec.FingerprintTemplate WHERE TemplateId = '{templateId}'");
        Assert.NotEqual(template, stored);

        // 기기 동기화: 로그인 없이 기기 키만으로, 원래 템플릿으로 복호화되어 내려온다
        var sync = await fx.Client(device: device).GetFromJsonAsync<TemplateSyncResponse>("/api/biometrics/templates/sync");
        var synced = Assert.Single(sync!.Templates, t => t.TemplateId == templateId);
        Assert.Equal(template, Convert.FromBase64String(synced.TemplateBase64));

        // 지문 로그인 → 같은 이벤트 재사용은 거부
        var fp = new FingerprintLoginRequest(Guid.NewGuid(), userId, templateId, 91, DateTimeOffset.UtcNow, "usb:test");
        var login = await fx.Client(device: device).PostAsJsonAsync("/api/auth/fingerprint", fp);
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<LoginResponse>())!;
        Assert.Equal(Demo.InspectorNo, token.User.EmployeeNo);
        var replay = await fx.Client(device: device).PostAsJsonAsync("/api/auth/fingerprint", fp);
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        Assert.Equal(ApiErrorCodes.Replay, await replay.ErrorCodeAsync());

        // 기기 없이 지문 로그인 불가
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await fx.Client().PostAsJsonAsync("/api/auth/fingerprint", fp with { EventGuid = Guid.NewGuid() })).StatusCode);

        // 동의 철회 → 동기화 대상에서 빠지고 지문 로그인 불가
        (await mgr.PostAsJsonAsync("/api/biometrics/consents",
            new ConsentRequest(userId, ConsentDecisions.Withdrawn, "v1-draft", DateTimeOffset.UtcNow, null, "Employee request"))).EnsureSuccessStatusCode();
        var after = await fx.Client(device: device).GetFromJsonAsync<TemplateSyncResponse>("/api/biometrics/templates/sync");
        Assert.DoesNotContain(after!.Templates, t => t.TemplateId == templateId);
        var withdrawn = await fx.Client(device: device).PostAsJsonAsync("/api/auth/fingerprint", fp with { EventGuid = Guid.NewGuid(), OccurredAt = DateTimeOffset.UtcNow });
        Assert.Equal(HttpStatusCode.Unauthorized, withdrawn.StatusCode);
    }

    [Fact]
    public async Task Offline_auth_events_upload_is_idempotent()
    {
        var device = await fx.RegisterDeviceAsync("S2-PDA-EVT");
        var events = new AuthEventUploadRequest(
        [
            new AuthEventDto(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-30), 1, 2, null, 12, "usb:x", "no match"),
            new AuthEventDto(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-29), 1, 6, null, null, null, "reader unplugged"),
            new AuthEventDto(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-28), 1, 2, 999_999, 5, null, "unknown user id kept as null"),
        ]);
        var first = await (await fx.Client(device: device).PostAsJsonAsync("/api/biometrics/auth-events", events)).Content.ReadFromJsonAsync<AuthEventUploadResponse>();
        var second = await (await fx.Client(device: device).PostAsJsonAsync("/api/biometrics/auth-events", events)).Content.ReadFromJsonAsync<AuthEventUploadResponse>();
        Assert.Equal(new AuthEventUploadResponse(3, 0), first);
        Assert.Equal(new AuthEventUploadResponse(0, 3), second);
    }
}
