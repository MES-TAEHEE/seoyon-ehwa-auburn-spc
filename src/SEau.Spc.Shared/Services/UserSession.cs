using SEau.Spc.Biometrics;

namespace SEau.Spc.Shared.Services;

/// <summary>현재 로그인한 사용자. MAUI 는 기기당 1개(싱글턴), 웹은 회선당 1개(scoped).</summary>
public sealed class UserSession
{
    public int? UserId { get; private set; }
    public string? EmployeeNo { get; private set; }
    public string? DisplayName { get; private set; }
    public AuthMethod? Method { get; private set; }
    public DateTimeOffset? SignedInAt { get; private set; }

    /// <summary>서버 로그인 세션 (sec.LoginSession). 서버 연결 전 지문 데모 로그인이면 null</summary>
    public Guid? SessionId { get; private set; }

    public IReadOnlySet<string> Roles { get; private set; } = new HashSet<string>();

    /// <summary>웹: 저장된 로그인 복원이 끝났는지. 끝나기 전에는 화면이 "로그인 필요"를 띄우지 않는다</summary>
    public bool IsRestored { get; private set; }

    public bool IsSignedIn => UserId is not null;

    public bool IsInspector => HasAnyRole(Contracts.Roles.Inspector, Contracts.Roles.QaManager, Contracts.Roles.SysAdmin);

    public bool IsManager => HasAnyRole(Contracts.Roles.QaManager, Contracts.Roles.SysAdmin);

    public bool HasAnyRole(params string[] roles) => roles.Any(Roles.Contains);

    public event Action? Changed;

    public void SignIn(int userId, string employeeNo, string displayName, AuthMethod method, DateTimeOffset at,
        Guid? sessionId = null, IEnumerable<string>? roles = null)
    {
        UserId = userId;
        EmployeeNo = employeeNo;
        DisplayName = displayName;
        Method = method;
        SignedInAt = at;
        SessionId = sessionId;
        Roles = new HashSet<string>(roles ?? [], StringComparer.Ordinal);
        IsRestored = true;
        Changed?.Invoke();
    }

    public void SignOut()
    {
        UserId = null;
        EmployeeNo = null;
        DisplayName = null;
        Method = null;
        SignedInAt = null;
        SessionId = null;
        Roles = new HashSet<string>();
        Changed?.Invoke();
    }

    public void MarkRestored()
    {
        if (IsRestored)
            return;
        IsRestored = true;
        Changed?.Invoke();
    }
}

public sealed record PinSignInResult(bool Succeeded, int? UserId, string? DisplayName, string? Error,
    Guid? SessionId = null, IReadOnlyList<string>? Roles = null);

/// <summary>사번 + PIN(또는 비밀번호) 확인. 서버 API 가 붙으면 구현을 교체한다.</summary>
public interface IPinAuthenticator
{
    Task<PinSignInResult> SignInAsync(string employeeNo, string pin, CancellationToken cancellationToken = default);
}

/// <summary>서버 인증 API 연결 전 임시 구현: 항상 실패를 돌려준다.</summary>
public sealed class NotConnectedPinAuthenticator : IPinAuthenticator
{
    public Task<PinSignInResult> SignInAsync(string employeeNo, string pin, CancellationToken cancellationToken = default)
        => Task.FromResult(new PinSignInResult(false, null, null, "Sign-in server is not connected yet."));
}

/// <summary>
/// 로그인 유지. 웹은 브라우저 저장소(암호화)에 세션 ID 를 두고 새로고침·TV 재시작 때 서버 세션이 살아 있으면 복원한다.
/// 앱은 기기 세션을 따로 관리하므로 기본 구현(아무것도 안 함)을 쓴다.
/// </summary>
public interface ISessionPersistence
{
    Task SaveAsync(UserSession session);
    Task RestoreAsync(UserSession session);
    Task SignOutAsync(UserSession session);
}

public sealed class NoSessionPersistence : ISessionPersistence
{
    public Task SaveAsync(UserSession session) => Task.CompletedTask;

    public Task RestoreAsync(UserSession session)
    {
        session.MarkRestored();
        return Task.CompletedTask;
    }

    public Task SignOutAsync(UserSession session)
    {
        session.SignOut();
        return Task.CompletedTask;
    }
}
