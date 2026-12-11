using MudBlazor.Services;
using SEau.Spc.Infrastructure;
using SEau.Spc.Shared.Services;
using SEau.Spc.Web.Api;
using SEau.Spc.Web.Components;
using SEau.Spc.Web.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddMudServices();
builder.Services.AddProblemDetails();

// ---------- 데이터·업무 서비스 ----------
var spc = builder.Configuration.GetSection(SpcOptions.Section).Get<SpcOptions>() ?? new SpcOptions();
var connectionString = builder.Configuration.GetConnectionString("SpcDb") ?? spc.ConnectionString;
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("ConnectionStrings:SpcDb is not configured.");

builder.Services.AddSingleton(spc);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(new SqlConnectionFactory(connectionString));
builder.Services.AddSingleton(new TemplateProtector(
    builder.Configuration.GetSection(TemplateProtectionOptions.Section).Get<TemplateProtectionOptions>() ?? new TemplateProtectionOptions()));
builder.Services.AddSingleton<PlantCalendar>();
builder.Services.AddSingleton<AuthService>();
builder.Services.AddSingleton<DeviceService>();
builder.Services.AddSingleton<BiometricService>();
builder.Services.AddSingleton<MasterDataService>();
builder.Services.AddSingleton<AdminService>();
builder.Services.AddSingleton<InspectionService>();
builder.Services.AddSingleton<DevSeeder>();
builder.Services.AddSingleton<SpcService>();
builder.Services.AddSingleton<DashboardService>();
builder.Services.AddSingleton<AnalyticsService>();
builder.Services.AddSingleton<LiveUpdates>();
builder.Services.AddSingleton<ILiveUpdates>(sp => sp.GetRequiredService<LiveUpdates>());

// ---------- 알람 ----------
var alarmOptions = builder.Configuration.GetSection(AlarmOptions.Section).Get<AlarmOptions>() ?? new AlarmOptions();
builder.Services.AddSingleton(alarmOptions);
builder.Services.AddSingleton<AlarmService>();
builder.Services.AddSingleton<INotificationSender, SmtpEmailSender>();
builder.Services.AddHttpClient("teams", c => c.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddSingleton<INotificationSender>(sp =>
    new TeamsWebhookSender(sp.GetRequiredService<IHttpClientFactory>().CreateClient("teams"), alarmOptions));
builder.Services.AddSingleton<NotificationDispatcher>();
if (alarmOptions.WorkersEnabled)
{
    builder.Services.AddHostedService<NotificationWorker>();
    builder.Services.AddHostedService<DailyAlarmWorker>();
}

builder.Services.AddSpcApiSecurity(builder.Configuration);

// ---------- 데모 공장 (개발 환경 전용): 사출 호기 14대가 실제로 돌아가는 것처럼 검사·불량·알람을 계속 만든다 ----------
if (builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Demo:Enabled"))
{
    builder.Services.AddSingleton<SEau.Spc.Infrastructure.Demo.DemoPlant>();
    builder.Services.AddHostedService<DemoPlantWorker>();
}

// ---------- Shared 화면이 쓰는 호스트별 서비스 ----------
// 웹은 지문 서비스를 등록하지 않는다 → 로그인 화면은 사번 + PIN 만 표시
builder.Services.AddSingleton<IFormFactor, FormFactor>();
builder.Services.AddScoped<UserSession>();
builder.Services.AddSingleton<IPinAuthenticator, WebPinAuthenticator>();
builder.Services.AddScoped<ISessionPersistence, WebSessionPersistence>();
builder.Services.AddScoped<ISpcData, InProcessSpcData>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}
else
{
    if (app.Configuration.GetSection("DevSeed:Pins").Get<Dictionary<string, string>>() is { Count: > 0 } pins)
    {
        // 데모 사용자 PIN (개발 DB 전용)
        await app.Services.GetRequiredService<DevSeeder>().SeedPinsAsync(spc.PlantCode, pins, CancellationToken.None);
    }

}

app.UseHttpsRedirection();
app.UseSpcApiErrors();

app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapSpcApi();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .AddAdditionalAssemblies(typeof(SEau.Spc.Shared._Imports).Assembly);

app.Run();

/// <summary>통합 테스트(WebApplicationFactory)용</summary>
public partial class Program;
