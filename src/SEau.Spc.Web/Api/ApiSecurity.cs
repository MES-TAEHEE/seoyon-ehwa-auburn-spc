using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using SEau.Spc.Contracts;
using SEau.Spc.Infrastructure;

namespace SEau.Spc.Web.Api;

public sealed class JwtOptions
{
    public const string Section = "Auth";
    public const string Issuer = "seau-spc";
    public const string Audience = "seau-spc-api";

    /// <summary>Base64 32바이트 이상. 운영 값은 환경 변수(Auth__SigningKey) 등 비밀 저장소에 둔다</summary>
    public string SigningKey { get; set; } = "";

    /// <summary>교대 1회(12시간)를 넘기지 않는다</summary>
    public int AccessTokenHours { get; set; } = 12;

    public SymmetricSecurityKey GetKey()
    {
        var bytes = string.IsNullOrWhiteSpace(SigningKey) ? [] : Convert.FromBase64String(SigningKey);
        if (bytes.Length < 32)
            throw new InvalidOperationException("Auth:SigningKey must be a Base64 value of at least 32 bytes.");
        return new SymmetricSecurityKey(bytes);
    }
}

public static class SpcClaims
{
    public const string UserId = "sub";
    public const string SessionId = "sid";
    public const string Plant = "plant";
    public const string Device = "did";
    public const string Role = "role";
    public const string Name = "name";
    public const string Method = "amr";
}

public static class Policies
{
    public const string AnyUser = "any-user";
    public const string Inspector = "inspector";
    public const string Manager = "manager";
    public const string Admin = "admin";
}

/// <summary>세션 → 액세스 토큰 (HS256)</summary>
public sealed class TokenService(JwtOptions options, TimeProvider clock)
{
    private readonly SigningCredentials _credentials = new(options.GetKey(), SecurityAlgorithms.HmacSha256);

    public LoginResponse Issue(SessionGrant grant)
    {
        var now = clock.GetUtcNow();
        var expires = now.AddHours(options.AccessTokenHours);
        var claims = new List<Claim>
        {
            new(SpcClaims.UserId, grant.User.UserId.ToString()),
            new(SpcClaims.SessionId, grant.SessionId.ToString()),
            new(SpcClaims.Plant, grant.PlantCode),
            new(SpcClaims.Name, grant.User.DisplayName),
            new(SpcClaims.Method, grant.Method == 1 ? "fpt" : "pin"),
        };
        if (grant.DeviceId is { } did)
            claims.Add(new Claim(SpcClaims.Device, did.ToString()));
        claims.AddRange(grant.User.Roles.Select(r => new Claim(SpcClaims.Role, r)));

        var token = new JwtSecurityToken(JwtOptions.Issuer, JwtOptions.Audience, claims, now.UtcDateTime, expires.UtcDateTime, _credentials);
        return new LoginResponse(new JwtSecurityTokenHandler().WriteToken(token), expires, grant.SessionId, grant.User, grant.MustChangePin);
    }
}

public static class ActorExtensions
{
    public static Actor ToActor(this ClaimsPrincipal user)
    {
        var did = user.FindFirst(SpcClaims.Device)?.Value;
        return new Actor(
            int.Parse(user.FindFirst(SpcClaims.UserId)!.Value),
            user.FindFirst(SpcClaims.Plant)!.Value,
            Guid.Parse(user.FindFirst(SpcClaims.SessionId)!.Value),
            did is null ? null : Guid.Parse(did),
            user.FindAll(SpcClaims.Role).Select(c => c.Value).ToHashSet());
    }
}

/// <summary>
/// 기기 인증: X-Device-Id / X-Device-Key 헤더. 엔드포인트 필터로 확인하고 DeviceActor 를 HttpContext 에 넣는다.
/// Required = false 면 헤더가 있을 때만 확인한다 (PIN 로그인은 웹·기기 둘 다 허용).
/// </summary>
public sealed class DeviceAuthFilter(bool required) : IEndpointFilter
{
    private const string ItemKey = "spc.device";

    public static DeviceActor? Get(HttpContext http) => http.Items.TryGetValue(ItemKey, out var d) ? (DeviceActor?)d : null;

    public static DeviceActor Require(HttpContext http) => Get(http) ?? throw new InvalidOperationException("Device filter missing.");

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var idHeader = http.Request.Headers[ApiHeaders.DeviceId].ToString();
        var keyHeader = http.Request.Headers[ApiHeaders.DeviceKey].ToString();

        if (idHeader.Length == 0 && keyHeader.Length == 0)
        {
            return required
                ? ApiProblems.Create(http, 401, ApiErrorCodes.DeviceUnknown, "This request must come from a registered device.")
                : await next(context);
        }

        if (!Guid.TryParse(idHeader, out var deviceId) || keyHeader.Length == 0)
            return ApiProblems.Create(http, 401, ApiErrorCodes.DeviceUnknown, "Device credentials are invalid.");

        var devices = http.RequestServices.GetRequiredService<DeviceService>();
        var device = await devices.AuthenticateAsync(deviceId, keyHeader, http.RequestAborted);
        if (device is null)
            return ApiProblems.Create(http, 401, ApiErrorCodes.DeviceUnknown, "Device is not registered or the key is wrong.");

        http.Items[ItemKey] = device;
        return await next(context);
    }
}

public static class ApiSecurityRegistration
{
    public static IServiceCollection AddSpcApiSecurity(this IServiceCollection services, IConfiguration config)
    {
        var jwt = config.GetSection(JwtOptions.Section).Get<JwtOptions>() ?? new JwtOptions();
        var key = jwt.GetKey();   // 키가 없으면 여기서 기동 실패 → 운영 설정 누락을 바로 알 수 있다
        services.AddSingleton(jwt);
        services.AddSingleton<TokenService>();

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(o =>
            {
                o.MapInboundClaims = false;
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = JwtOptions.Issuer,
                    ValidAudience = JwtOptions.Audience,
                    IssuerSigningKey = key,
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                    RoleClaimType = SpcClaims.Role,
                    NameClaimType = SpcClaims.Name,
                    ClockSkew = TimeSpan.FromMinutes(1),
                };
                o.Events = new JwtBearerEvents
                {
                    // 로그아웃·기기 차단·사용자 비활성화를 토큰 만료 전에도 즉시 반영
                    OnTokenValidated = async ctx =>
                    {
                        var sid = ctx.Principal?.FindFirst(SpcClaims.SessionId)?.Value;
                        var auth = ctx.HttpContext.RequestServices.GetRequiredService<AuthService>();
                        if (sid is null || !Guid.TryParse(sid, out var sessionId) || !await auth.IsSessionActiveAsync(sessionId, ctx.HttpContext.RequestAborted))
                            ctx.Fail("Session is no longer active.");
                    },
                };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(Policies.AnyUser, p => p.RequireAuthenticatedUser())
            .AddPolicy(Policies.Inspector, p => p.RequireRole(Roles.Inspector, Roles.QaManager, Roles.SysAdmin))
            .AddPolicy(Policies.Manager, p => p.RequireRole(Roles.QaManager, Roles.SysAdmin))
            .AddPolicy(Policies.Admin, p => p.RequireRole(Roles.SysAdmin));
        return services;
    }
}

/// <summary>RFC 7807 응답 + 확장 필드 code</summary>
public static class ApiProblems
{
    public static IResult Create(HttpContext http, int status, string code, string message, IDictionary<string, string[]>? errors = null)
    {
        var extensions = new Dictionary<string, object?> { ["code"] = code, ["traceId"] = http.TraceIdentifier };
        if (errors is not null)
            extensions["errors"] = errors;
        return Results.Problem(statusCode: status, title: message, extensions: extensions);
    }

    /// <summary>/api 경로의 ApiException → ProblemDetails. 그 밖의 예외는 내용 없이 500</summary>
    public static IApplicationBuilder UseSpcApiErrors(this IApplicationBuilder app)
        => app.UseWhen(c => c.Request.Path.StartsWithSegments("/api"), branch => branch.Use(async (http, next) =>
        {
            try
            {
                await next(http);
            }
            catch (ApiException ex) when (!http.Response.HasStarted)
            {
                await Create(http, ex.Status, ex.Code, ex.Message, ex.Errors).ExecuteAsync(http);
            }
            catch (Exception ex) when (!http.Response.HasStarted && ex is not OperationCanceledException)
            {
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("SEau.Spc.Api")
                    .LogError(ex, "Unhandled API error {Path}", http.Request.Path);
                await Create(http, 500, "server_error", "Unexpected server error.").ExecuteAsync(http);
            }
        }));
}
