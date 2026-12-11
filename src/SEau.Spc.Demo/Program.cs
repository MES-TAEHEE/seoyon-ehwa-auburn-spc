using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.JSInterop;
using MudBlazor.Services;
using SEau.Spc.Demo.Data;
using SEau.Spc.Demo.Host;
using SEau.Spc.Demo.Services;
using SEau.Spc.Shared.Services;

// 브라우저 전용 데모 (GitHub Pages). 서버의 Program.cs 와 같은 화면·서비스 구성을 메모리 DB 로 띄운다.
// 미국 공장 화면: 보는 사람의 브라우저 언어와 관계없이 날짜·숫자 형식을 en-US 로 맞춘다
var culture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = culture;
System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = culture;
System.Globalization.CultureInfo.CurrentCulture = culture;
System.Globalization.CultureInfo.CurrentUICulture = culture;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<SEau.Spc.Shared.Routes>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddMudServices();
builder.Services.AddSingleton(new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });

// ---------- 데이터·업무 서비스 (메모리 DB) ----------
builder.Services.AddSingleton<DemoDb>();
builder.Services.AddSingleton<SpcOptions>();
builder.Services.AddSingleton<AlarmOptions>();
builder.Services.AddSingleton<DemoClock>();
builder.Services.AddSingleton<PlantCalendar>();
builder.Services.AddSingleton<AuthService>();
builder.Services.AddSingleton<DeviceService>();
builder.Services.AddSingleton<MasterDataService>();
builder.Services.AddSingleton<AdminService>();
builder.Services.AddSingleton<InspectionService>();
builder.Services.AddSingleton<SpcService>();
builder.Services.AddSingleton<DashboardService>();
builder.Services.AddSingleton<AnalyticsService>();
builder.Services.AddSingleton<AlarmService>();
builder.Services.AddSingleton<DemoPlantSim>();
builder.Services.AddSingleton<DemoBootstrap>();
builder.Services.AddSingleton<LiveUpdates>();
builder.Services.AddSingleton<ILiveUpdates>(sp => sp.GetRequiredService<LiveUpdates>());

// ---------- Shared 화면이 쓰는 호스트별 서비스 ----------
builder.Services.AddSingleton<IFormFactor, FormFactor>();
builder.Services.AddScoped<UserSession>();
builder.Services.AddScoped<IPinAuthenticator, DemoPinAuthenticator>();
builder.Services.AddScoped<ISessionPersistence, DemoSessionPersistence>();
builder.Services.AddScoped<ISpcData, BrowserSpcData>();

var host = builder.Build();
// 시험용 ?fastforward=일수 (스냅샷이 오래된 경우 재현)
var search = await host.Services.GetRequiredService<Microsoft.JSInterop.IJSRuntime>().InvokeAsync<string>("eval", "location.search");
var ff = System.Web.HttpUtility.ParseQueryString(search ?? "")["fastforward"];
if (double.TryParse(ff, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var days))
    host.Services.GetRequiredService<DemoClock>().Offset = TimeSpan.FromDays(days);
var demo = host.Services.GetRequiredService<DemoBootstrap>();
await demo.StartAsync();
_ = demo.RunAsync();
await host.RunAsync();
