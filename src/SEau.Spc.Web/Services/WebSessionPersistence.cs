using Microsoft.AspNetCore.Components.Server.ProtectedBrowserStorage;
using SEau.Spc.Biometrics;
using SEau.Spc.Infrastructure;
using SEau.Spc.Shared.Services;

namespace SEau.Spc.Web.Services;

/// <summary>
/// 웹 로그인 유지: 브라우저 localStorage 에 세션 ID 를 Data Protection 으로 암호화해 둔다.
/// 복원 조건: 서버 세션이 끝나지 않았고(로그아웃·기기 차단·관리자 종료 아님), 저장 후 MaxAge 이내.
/// TV 는 같은 브라우저를 계속 켜 두므로 재시작해도 다시 로그인하지 않아도 된다.
/// </summary>
public sealed class WebSessionPersistence(ProtectedLocalStorage storage, AuthService auth, ILogger<WebSessionPersistence> log) : ISessionPersistence
{
    private const string Key = "spc.session";
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    private sealed record Stored(Guid SessionId, int UserId, string EmployeeNo, DateTimeOffset SavedAt);

    public async Task SaveAsync(UserSession session)
    {
        if (session is { SessionId: { } sid, UserId: { } uid, EmployeeNo: { } no })
            await storage.SetAsync(Key, new Stored(sid, uid, no, DateTimeOffset.UtcNow));
    }

    public async Task RestoreAsync(UserSession session)
    {
        try
        {
            if (session.IsSignedIn)
                return;
            var result = await storage.GetAsync<Stored>(Key);
            if (result is not { Success: true, Value: { } s })
                return;
            if (DateTimeOffset.UtcNow - s.SavedAt > MaxAge || !await auth.IsSessionActiveAsync(s.SessionId, CancellationToken.None))
            {
                await storage.DeleteAsync(Key);
                return;
            }
            var user = await auth.GetUserAsync(s.UserId, CancellationToken.None);
            session.SignIn(user.UserId, user.EmployeeNo, user.DisplayName, AuthMethod.Pin, s.SavedAt, s.SessionId, user.Roles);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or InvalidOperationException or ApiException)
        {
            // 키가 바뀌었거나(서버 재설치) 값이 손상됨 → 다시 로그인
            log.LogInformation(ex, "Stored web session could not be restored");
            try { await storage.DeleteAsync(Key); } catch (InvalidOperationException) { }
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
        try { await storage.DeleteAsync(Key); } catch (InvalidOperationException) { }
    }
}
