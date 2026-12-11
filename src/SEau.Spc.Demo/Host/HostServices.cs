using Microsoft.JSInterop;
using SEau.Spc.Biometrics;
using SEau.Spc.Contracts;
using SEau.Spc.Demo.Data;
using SEau.Spc.Demo.Services;
using SEau.Spc.Shared.Services;

namespace SEau.Spc.Demo.Host;

public sealed class FormFactor : IFormFactor
{
    public string GetFormFactor() => "Web";

    public string GetPlatform() => "Browser demo";
}

/// <summary>사번 + PIN 로그인 (브라우저 안의 AuthService)</summary>
public sealed class DemoPinAuthenticator(AuthService auth) : IPinAuthenticator
{
    public async Task<PinSignInResult> SignInAsync(string employeeNo, string pin, CancellationToken cancellationToken = default)
    {
        try
        {
            var grant = await auth.LoginWithPinAsync(new PinLoginRequest(employeeNo, pin), null, cancellationToken);
            return new PinSignInResult(true, grant.User.UserId, grant.User.DisplayName, null, grant.SessionId, grant.User.Roles);
        }
        catch (ApiException ex) when (ex.Code is ApiErrorCodes.InvalidCredentials or ApiErrorCodes.AccountLocked)
        {
            return new PinSignInResult(false, null, null, ex.Message);
        }
    }
}

/// <summary>
/// 로그인 유지: 브라우저 sessionStorage 에 사번만 둔다 (탭을 닫으면 끝).
/// 데모 데이터는 새로고침하면 처음부터 다시 만들어지므로 세션도 새로 연다.
/// </summary>
public sealed class DemoSessionPersistence(IJSRuntime js, AuthService auth, DemoDb db, DemoClock clock) : ISessionPersistence
{
    private const string Key = "spc.demo.user";

    public async Task SaveAsync(UserSession session)
    {
        if (session.EmployeeNo is { } no)
            await js.InvokeVoidAsync("sessionStorage.setItem", Key, no);
    }

    public async Task RestoreAsync(UserSession session)
    {
        try
        {
            if (session.IsSignedIn)
                return;
            var no = await js.InvokeAsync<string?>("sessionStorage.getItem", Key);
            if (string.IsNullOrEmpty(no))
                return;
            // 같은 탭에서 새로고침: 활성 사용자면 새 세션을 연다 (PIN 은 다시 묻지 않는다)
            var user = db.Users.FirstOrDefault(u => u.EmployeeNo == no && u.IsActive);
            if (user is null)
                return;
            var sessionId = Guid.NewGuid();
            var now = clock.UtcNow;
            db.Sessions.Add(new LoginSessionRow { SessionId = sessionId, UserId = user.UserId, Method = 2, StartedAt = now, LastActivityAt = now });
            session.SignIn(user.UserId, user.EmployeeNo, user.DisplayName, AuthMethod.Pin, now, sessionId, db.RolesOf(user.UserId).ToList());
        }
        finally
        {
            session.MarkRestored();
        }
    }

    public async Task SignOutAsync(UserSession session)
    {
        if (session.SessionId is { } sid)
            await auth.EndSessionAsync(sid, "LOGOUT", CancellationToken.None);
        session.SignOut();
        await js.InvokeVoidAsync("sessionStorage.removeItem", Key);
    }
}
