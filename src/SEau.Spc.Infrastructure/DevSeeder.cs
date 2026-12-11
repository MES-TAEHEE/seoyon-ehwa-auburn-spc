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
}
