using SEau.Spc.Contracts;
using SEau.Spc.Infrastructure;
using SEau.Spc.Shared.Services;

namespace SEau.Spc.Web.Services;

/// <summary>웹(PC·TV) 로그인: 같은 프로세스의 AuthService 를 직접 호출한다 (기기 없음)</summary>
public sealed class WebPinAuthenticator(AuthService auth) : IPinAuthenticator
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
