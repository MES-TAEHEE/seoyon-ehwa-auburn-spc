using SEau.Spc.Contracts;
using SEau.Spc.Demo.Data;

namespace SEau.Spc.Demo.Services;

/// <summary>로그인으로 열린 세션. 웹 호스트가 이것으로 JWT 를 만든다.</summary>
public sealed record SessionGrant(Guid SessionId, string PlantCode, Guid? DeviceId, UserInfo User, bool MustChangePin, int Method);

/// <summary>
/// PIN 로그인, 세션 종료, PIN 관리. Infrastructure/AuthService.cs 의 메모리판.
/// 데모 차이: PIN 은 해시 대신 원문(UserCredentialRow.Pin)으로 비교한다 (공개 데모용 가짜 계정).
/// 지문 로그인과 sec.AuthEvent 기록은 없다 (웹에는 기기가 없고 DemoDb 에 AuthEvent 표가 없다).
/// </summary>
public sealed class AuthService(DemoDb db, SpcOptions options, DemoClock clock)
{
    private const int MethodPin = 2;

    /// <summary>device 는 서버판의 DeviceActor 자리. 웹에는 기기가 없으므로 항상 null 로 부른다</summary>
    public Task<SessionGrant> LoginWithPinAsync(PinLoginRequest request, object? device, CancellationToken ct)
    {
        var plant = options.PlantCode;
        var employeeNo = request.EmployeeNo?.Trim() ?? "";
        var now = clock.UtcNow;

        // sec.AppUser LEFT JOIN sec.UserCredential (PIN). SQL 비교는 대소문자 무시
        var user = InPlant(plant)
            ? db.Users.FirstOrDefault(u => u.IsActive && string.Equals(u.EmployeeNo, employeeNo, StringComparison.OrdinalIgnoreCase))
            : null;
        var cred = user is null ? null : Credential(user.UserId);

        if (user is null || cred is null)
            throw InvalidCredentials();

        if (cred.LockedUntil is { } lockedUntil && lockedUntil > now)
            throw new ApiException(423, ApiErrorCodes.AccountLocked, "Too many failed attempts. Try again later or ask a QA manager.");

        if (!string.Equals(request.Pin ?? "", cred.Pin, StringComparison.Ordinal))
        {
            var failed = cred.FailedCount + 1;
            var lockNow = failed >= options.PinMaxFailures;
            cred.FailedCount = lockNow ? 0 : failed;
            cred.LockedUntil = lockNow ? now + options.PinLockout : null;
            throw lockNow
                ? new ApiException(423, ApiErrorCodes.AccountLocked, "Too many failed attempts. Try again later or ask a QA manager.")
                : InvalidCredentials();
        }

        cred.FailedCount = 0;
        cred.LockedUntil = null;
        var session = new LoginSessionRow
        {
            SessionId = Guid.NewGuid(),
            UserId = user.UserId,
            DeviceId = null,
            Method = MethodPin,
            StartedAt = now,
            LastActivityAt = now,
        };
        db.Sessions.Add(session);
        return Task.FromResult(new SessionGrant(session.SessionId, plant, null, LoadUser(user.UserId), cred.MustChange, MethodPin));
    }

    public Task EndSessionAsync(Guid sessionId, string reason, CancellationToken ct)
    {
        var now = clock.UtcNow;
        foreach (var s in db.Sessions.Where(s => s.SessionId == sessionId && s.EndedAt is null))
        {
            s.EndedAt = now;
            s.EndReason = reason;
        }
        return Task.CompletedTask;
    }

    /// <summary>JWT 검증 시 호출: 세션이 열려 있고, 사용자가 활성이고, 기기가 차단되지 않았는지</summary>
    public Task<bool> IsSessionActiveAsync(Guid sessionId, CancellationToken ct)
    {
        var s = db.Sessions.FirstOrDefault(x => x.SessionId == sessionId && x.EndedAt is null);
        var ok = s is not null
                 && db.User(s.UserId) is { IsActive: true }
                 && !(s.DeviceId is { } deviceId && db.Devices.FirstOrDefault(d => d.DeviceId == deviceId) is { IsBlocked: true });
        if (ok)
        {
            var now = clock.UtcNow;
            if (s!.LastActivityAt is null || s.LastActivityAt < now.AddMinutes(-1))
                s.LastActivityAt = now;
        }
        return Task.FromResult(ok);
    }

    public Task<UserInfo> GetUserAsync(int userId, CancellationToken ct) => Task.FromResult(LoadUser(userId));

    public Task ChangePinAsync(Actor actor, ChangePinRequest request, CancellationToken ct)
    {
        if (ValidatePin(request.NewPin) is { } problem)
            throw ApiException.Validation(nameof(request.NewPin), problem);

        var cred = Credential(actor.UserId);
        if (cred is null || !string.Equals(request.CurrentPin ?? "", cred.Pin, StringComparison.Ordinal))
            throw InvalidCredentials();
        if (request.NewPin == request.CurrentPin)
            throw ApiException.Validation(nameof(request.NewPin), "New PIN must be different.");

        UpsertPin(db, actor.UserId, request.NewPin, mustChange: false, clock.UtcNow);
        return Task.CompletedTask;
    }

    /// <summary>관리자가 PIN 을 설정·초기화한다 (사용자는 다음 로그인 때 변경)</summary>
    public Task SetPinAsync(Actor actor, int userId, SetPinRequest request, CancellationToken ct)
    {
        if (ValidatePin(request.NewPin) is { } problem)
            throw ApiException.Validation(nameof(request.NewPin), problem);

        if (!InPlant(actor.PlantCode) || db.User(userId) is null)
            throw ApiException.NotFound("User");
        UpsertPin(db, userId, request.NewPin, mustChange: true, clock.UtcNow);
        return Task.CompletedTask;
    }

    /// <summary>MERGE sec.UserCredential (PIN). 데모는 원문 저장</summary>
    internal static void UpsertPin(DemoDb db, int userId, string pin, bool mustChange, DateTimeOffset now)
    {
        var cred = db.Credentials.FirstOrDefault(c => c.UserId == userId && c.CredentialType == "PIN");
        if (cred is null)
        {
            db.Credentials.Add(new UserCredentialRow { UserId = userId, CredentialType = "PIN", Pin = pin, UpdatedAt = now, MustChange = mustChange });
            return;
        }
        cred.Pin = pin;
        cred.UpdatedAt = now;
        cred.MustChange = mustChange;
        cred.FailedCount = 0;
        cred.LockedUntil = null;
    }

    /// <summary>현장 PIN 규칙 (PinHasher.Validate 와 같다): 숫자 4~8자리, 같은 숫자 반복·연속 숫자 금지</summary>
    internal static string? ValidatePin(string? pin)
    {
        if (string.IsNullOrEmpty(pin) || pin.Length is < 4 or > 8 || !pin.All(char.IsAsciiDigit))
            return "PIN must be 4 to 8 digits.";
        if (pin.Distinct().Count() == 1)
            return "PIN cannot repeat a single digit.";
        var ascending = true;
        var descending = true;
        for (var i = 1; i < pin.Length; i++)
        {
            ascending &= pin[i] - pin[i - 1] == 1;
            descending &= pin[i] - pin[i - 1] == -1;
        }
        return ascending || descending ? "PIN cannot be a simple sequence." : null;
    }

    // ---------------------------------------------------------------- 내부

    private bool InPlant(string plantCode) => string.Equals(plantCode, db.Plant.PlantCode, StringComparison.OrdinalIgnoreCase);

    private UserCredentialRow? Credential(int userId) => db.Credentials.FirstOrDefault(c => c.UserId == userId && c.CredentialType == "PIN");

    private UserInfo LoadUser(int userId)
    {
        var u = db.User(userId) ?? throw ApiException.NotFound("User");
        var roles = db.RolesOf(userId).Order(StringComparer.OrdinalIgnoreCase).ToList();
        return new UserInfo(u.UserId, u.EmployeeNo, u.DisplayName, u.DisplayNameLocal, u.PreferredLanguage, roles);
    }

    private static ApiException InvalidCredentials()
        => new(401, ApiErrorCodes.InvalidCredentials, "Employee number or PIN is incorrect.");
}
