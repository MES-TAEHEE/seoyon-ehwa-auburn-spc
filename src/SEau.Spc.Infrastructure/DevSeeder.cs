using Dapper;

namespace SEau.Spc.Infrastructure;

/// <summary>
/// 개발 환경 전용: 데모 사용자(database/dev/900_dev_seed.sql)에 PIN 이 없으면 설정한다.
/// PIN 값은 appsettings.Development.json 의 DevSeed:Pins 에 있다. 운영에서는 호출하지 않는다.
/// </summary>
public sealed class DevSeeder(SqlConnectionFactory db)
{
    public async Task<int> SeedPinsAsync(string plantCode, IReadOnlyDictionary<string, string> pinsByEmployeeNo, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var seeded = 0;
        foreach (var (employeeNo, pin) in pinsByEmployeeNo)
        {
            var userId = await conn.ExecuteScalarAsync<int?>(new CommandDefinition("""
                SELECT u.UserId FROM sec.AppUser AS u
                WHERE u.PlantCode = @plantCode AND u.EmployeeNo = @employeeNo
                  AND NOT EXISTS (SELECT 1 FROM sec.UserCredential c WHERE c.UserId = u.UserId AND c.CredentialType = 'PIN')
                """, new { plantCode, employeeNo }, cancellationToken: ct));
            if (userId is null)
                continue;
            await AuthService.UpsertPinAsync(conn, userId.Value, pin, mustChange: false, ct);
            seeded++;
        }
        return seeded;
    }

    /// <summary>
    /// 최초 관리자 PIN 설정 (명령줄 set-pin). 빈 DB 에는 로그인할 관리자가 없으므로 DB 에 직접 넣는다.
    /// 그 다음부터 계정·PIN 은 Users &amp; devices 화면에서 관리한다. 잠금도 함께 푼다.
    /// </summary>
    public async Task<string> SetPinAsync(string plantCode, string employeeNo, string pin, CancellationToken ct)
    {
        if (PinHasher.Validate(pin) is { } problem)
            throw new ArgumentException(problem);
        await using var conn = await db.OpenAsync(ct);
        var user = await conn.QuerySingleOrDefaultAsync<UserRow>(new CommandDefinition("""
            SELECT u.UserId, u.DisplayName FROM sec.AppUser AS u
            WHERE u.PlantCode = @plantCode AND u.EmployeeNo = @employeeNo AND u.IsActive = 1
            """, new { plantCode, employeeNo }, cancellationToken: ct))
            ?? throw new ArgumentException($"No active user with employee no. {employeeNo}.");
        await AuthService.UpsertPinAsync(conn, user.UserId, pin, mustChange: false, ct);
        return user.DisplayName;
    }

    private sealed class UserRow
    {
        public int UserId { get; set; }
        public string DisplayName { get; set; } = "";
    }
}
