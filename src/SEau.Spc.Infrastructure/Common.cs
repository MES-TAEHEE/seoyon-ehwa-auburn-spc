using System.Data;
using Microsoft.Data.SqlClient;
using SEau.Spc.Contracts;

namespace SEau.Spc.Infrastructure;

public sealed class SpcOptions
{
    public const string Section = "Spc";

    /// <summary>SQL Server 연결 문자열 (ConnectionStrings:SpcDb 가 우선)</summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>이 서버가 담당하는 공장. 다공장 확산 시 사용자·기기의 PlantCode 로 분기</summary>
    public string PlantCode { get; set; } = "SEAU";

    public int PinMaxFailures { get; set; } = 5;
    public TimeSpan PinLockout { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>지문 로그인 요청의 OccurredAt 허용 오차 (재사용 방지)</summary>
    public TimeSpan FingerprintLoginMaxSkew { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>오프라인 입력을 받아 주는 최대 기간</summary>
    public TimeSpan OfflineMaxAge { get; set; } = TimeSpan.FromDays(7);

    /// <summary>검사원이 본인 입력을 스스로 무효 처리할 수 있는 시간</summary>
    public TimeSpan SelfVoidWindow { get; set; } = TimeSpan.FromMinutes(30);
}

/// <summary>API 호출자. 웹 호스트가 JWT·기기 인증 결과로 만든다.</summary>
public sealed record Actor(int UserId, string PlantCode, Guid? SessionId, Guid? DeviceId, IReadOnlySet<string> Roles)
{
    public bool IsManager => Roles.Contains(Contracts.Roles.QaManager) || Roles.Contains(Contracts.Roles.SysAdmin);
}

/// <summary>인증된 기기</summary>
public sealed record DeviceActor(Guid DeviceId, string PlantCode, string DeviceType, string DeviceName);

/// <summary>호출자에게 그대로 보여 줄 수 있는 업무 오류. 웹 호스트가 ProblemDetails 로 바꾼다.</summary>
public sealed class ApiException(int status, string code, string message, IDictionary<string, string[]>? errors = null)
    : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public IDictionary<string, string[]>? Errors { get; } = errors;

    public static ApiException Validation(string field, string message)
        => new(400, ApiErrorCodes.Validation, message, new Dictionary<string, string[]> { [field] = [message] });

    public static ApiException NotFound(string what) => new(404, ApiErrorCodes.NotFound, $"{what} not found.");
    public static ApiException Forbidden(string message) => new(403, ApiErrorCodes.Forbidden, message);
    public static ApiException Conflict(string message) => new(409, ApiErrorCodes.Conflict, message);
}

public sealed class SqlConnectionFactory(string connectionString)
{
    /// <summary>
    /// Dapper 는 DateTime 매개변수를 기본으로 SQL datetime(1/300초 단위)으로 보낸다.
    /// 컬럼은 datetime2(3) 이라 "InspectedAt &lt;= @to" 같은 비교에서 @to 가 반올림돼 방금 저장한 행이 빠질 수 있다.
    /// 그래서 모든 DateTime 매개변수를 datetime2 로 보낸다.
    /// </summary>
    static SqlConnectionFactory()
    {
        Dapper.SqlMapper.AddTypeMap(typeof(DateTime), System.Data.DbType.DateTime2);
        Dapper.SqlMapper.AddTypeMap(typeof(DateTime?), System.Data.DbType.DateTime2);
    }

    public async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        return conn;
    }
}

internal static class Db
{
    /// <summary>DB 는 UTC 로 저장한다 (datetime2)</summary>
    public static DateTime Utc(DateTimeOffset value) => value.UtcDateTime;

    public static DateTimeOffset FromUtc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    public static DateTimeOffset? FromUtc(DateTime? value) => value is null ? null : FromUtc(value.Value);

    public static bool IsUniqueViolation(SqlException ex) => ex.Number is 2627 or 2601;

    /// <summary>030·040 스크립트의 감사 트리거 오류 (50001~50099)</summary>
    public static bool IsAuditRule(SqlException ex) => ex.Number is >= 50001 and <= 50099;

    public static async Task<T> InTransactionAsync<T>(SqlConnection conn, Func<SqlTransaction, Task<T>> work)
    {
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        try
        {
            var result = await work(tx);
            await tx.CommitAsync();
            return result;
        }
        catch
        {
            await tx.RollbackAsync();
            throw;
        }
    }
}
