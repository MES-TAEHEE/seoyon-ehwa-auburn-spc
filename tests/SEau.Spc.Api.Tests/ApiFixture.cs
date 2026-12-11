using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using SEau.Spc.Contracts;

namespace SEau.Spc.Api.Tests;

/// <summary>
/// 테스트 전용 DB(SEauSpc_ApiTest_{PC 이름})를 매 실행마다 새로 만들고 database/*.sql + dev 샘플을 배포한 뒤 웹 호스트를 띄운다.
/// 로컬 SQL Server(Windows 인증)가 필요하다. 다른 서버는 환경 변수 SPC_TEST_SQL 로 지정.
/// </summary>
public sealed class ApiFixture : IAsyncLifetime
{
    /// <summary>공용 SQL 서버에서 여러 PC 가 동시에 돌려도 부딪히지 않도록 PC 이름을 붙인다</summary>
    public static readonly string Database = "SEauSpc_ApiTest_" + new string(Environment.MachineName.Where(char.IsAsciiLetterOrDigit).ToArray());
    public const string LockUserNo = "1003";

    private readonly string _server = Environment.GetEnvironmentVariable("SPC_TEST_SQL") ?? "localhost";
    private WebApplicationFactory<Program>? _factory;

    public string ConnectionString => $"Server={_server};Database={Database};Integrated Security=true;TrustServerCertificate=true";
    public WebApplicationFactory<Program> Factory => _factory!;

    public async Task InitializeAsync()
    {
        await RecreateDatabaseAsync();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development");
            b.UseSetting("ConnectionStrings:SpcDb", ConnectionString);
            b.UseSetting("Demo:Enabled", "false");                // 테스트 DB 에 데모 공장을 돌리지 않는다
            b.UseSetting("Alarms:WorkersEnabled", "false");   // 발송·일일 평가는 테스트가 직접 호출
            // 로컬 appsettings.Development.json(깃 제외)에 기대지 않도록 키와 PIN 을 테스트가 직접 준다
            b.UseSetting("Auth:SigningKey", RandomKey());
            b.UseSetting("Biometrics:TemplateProtection:CurrentKeyVersion", "1");
            b.UseSetting("Biometrics:TemplateProtection:Keys:1", RandomKey());
            b.UseSetting($"DevSeed:Pins:{Demo.InspectorNo}", Demo.InspectorPin);
            b.UseSetting($"DevSeed:Pins:{Demo.Inspector2No}", Demo.Inspector2Pin);
            b.UseSetting($"DevSeed:Pins:{Demo.ManagerNo}", Demo.ManagerPin);
        });
        _ = _factory.CreateClient();   // 기동(+ 데모 PIN 시드)
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
            await _factory.DisposeAsync();
    }

    public HttpClient Client(string? token = null, DeviceRegisterResponse? device = null)
    {
        var c = Factory.CreateClient();
        if (token is not null)
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (device is not null)
        {
            c.DefaultRequestHeaders.Add(ApiHeaders.DeviceId, device.DeviceId.ToString());
            c.DefaultRequestHeaders.Add(ApiHeaders.DeviceKey, device.DeviceKey);
        }
        return c;
    }

    public async Task<LoginResponse> LoginAsync(string employeeNo, string pin, DeviceRegisterResponse? device = null)
    {
        var res = await Client(device: device).PostAsJsonAsync("/api/auth/pin", new PinLoginRequest(employeeNo, pin));
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<LoginResponse>())!;
    }

    /// <summary>QA 매니저로 기기를 새로 등록한다 (테스트마다 별도 기기)</summary>
    public async Task<DeviceRegisterResponse> RegisterDeviceAsync(string name)
    {
        var manager = await LoginAsync(Demo.ManagerNo, Demo.ManagerPin);
        var res = await Client(manager.AccessToken).PostAsJsonAsync("/api/devices/register",
            new DeviceRegisterRequest(Guid.NewGuid(), DeviceTypes.Tablet, name, "Test tablet", null, "1.0.0"));
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<DeviceRegisterResponse>())!;
    }

    public Task ExecuteAsync(string sql) => ExecAsync(ConnectionString, sql);

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task RecreateDatabaseAsync()
    {
        var root = FindRepoRoot();
        var master = $"Server={_server};Database=master;Integrated Security=true;TrustServerCertificate=true";
        await ExecAsync(master, $"""
            IF DB_ID(N'{Database}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{Database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{Database}];
            END
            """);

        var scripts = Directory.GetFiles(Path.Combine(root, "database"), "*.sql").Order()
            .Concat(Directory.GetFiles(Path.Combine(root, "database", "dev"), "*.sql").Order());
        foreach (var file in scripts)
        {
            var sql = (await File.ReadAllTextAsync(file)).Replace("$(DatabaseName)", Database);
            var target = Path.GetFileName(file).StartsWith("000_", StringComparison.Ordinal) ? master : ConnectionString;
            foreach (var batch in Regex.Split(sql, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(batch))
                    await ExecAsync(target, batch);
            }
        }

        // 잠금 테스트 전용 사용자 (PIN 은 테스트에서 관리자 API 로 설정)
        await ExecAsync(ConnectionString, $"""
            INSERT sec.AppUser (PlantCode, EmployeeNo, DisplayName) VALUES ('SEAU', '{LockUserNo}', N'Lock Test');
            INSERT sec.UserRole (UserId, RoleCode) SELECT UserId, 'INSPECTOR' FROM sec.AppUser WHERE EmployeeNo = '{LockUserNo}';
            """);
    }

    private static async Task ExecAsync(string cs, string sql)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync();
    }

    private static string RandomKey() => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "database")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("database folder not found above test output.");
    }
}

/// <summary>테스트 DB 전용 데모 사용자 PIN (테스트마다 새로 만드는 DB 에만 쓰인다)</summary>
public static class Demo
{
    public const string InspectorNo = "1001";
    public const string InspectorPin = "2580";
    public const string Inspector2No = "1002";
    public const string Inspector2Pin = "1357";
    public const string ManagerNo = "9001";
    public const string ManagerPin = "9024";
    public const string MachineQr = "SEAU:M:S1-IM-01";
}

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<ApiFixture>
{
    public const string Name = "api";
}
