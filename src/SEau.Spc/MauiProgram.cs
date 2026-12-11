using Microsoft.Extensions.Logging;
using MudBlazor.Services;
using SEau.Spc.Biometrics;
using SEau.Spc.Biometrics.Simulation;
using SEau.Spc.Services;
using SEau.Spc.Services.Biometrics;
using SEau.Spc.Shared.Services;

namespace SEau.Spc;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
            });

        builder.Services.AddMauiBlazorWebView();
        builder.Services.AddMudServices();

        // Shared 화면이 쓰는 호스트별 서비스
        builder.Services.AddSingleton<IFormFactor, FormFactor>();
        builder.Services.AddSingleton<UserSession>();
        builder.Services.AddSingleton<IPinAuthenticator, NotConnectedPinAuthenticator>();
        // TODO(앱 API 연결 단계): REST 클라이언트(ISpcData)·토큰 저장·오프라인 큐로 교체
        builder.Services.AddSingleton<ISessionPersistence, NoSessionPersistence>();
        builder.Services.AddSingleton<ISpcData, NotConnectedSpcData>();
        builder.Services.AddSingleton<ILiveUpdates, NoLiveUpdates>();

        AddBiometrics(builder.Services);

#if DEBUG
        builder.Services.AddBlazorWebViewDeveloperTools();
        builder.Logging.AddDebug();
#endif

        return builder.Build();
    }

    private static void AddBiometrics(IServiceCollection services)
    {
        services.AddSingleton(new BiometricAuthOptions { DeviceId = DeviceIdentity.GetOrCreate() });
        services.AddSingleton<ITemplateKeyProvider, SecureStorageKeyProvider>();
        services.AddSingleton(sp => new EncryptedTemplateCache(
            Path.Combine(FileSystem.AppDataDirectory, "biometrics", "templates.bin"),
            sp.GetRequiredService<ITemplateKeyProvider>()));
        services.AddSingleton<IAuthEventSink, LocalAuthEventQueue>();

#if ANDROID
        services.AddSingleton<SEau.Spc.Platforms.Droid.Biometrics.UsbFingerprintOptions>();
        services.AddSingleton<IFingerprintReaderProvider, SEau.Spc.Platforms.Droid.Biometrics.AndroidUsbFingerprintReaderProvider>();
#endif
        services.AddSingleton<IActiveReaderAccessor>(sp => sp.GetRequiredService<ReaderManager>());

#if DEBUG
        // 개발·시연: 가상 스캐너 + 비교용 매처 + 데모 검사원 2명. 운영(Release) 빌드에는 포함되지 않는다.
        services.AddSingleton<IFingerprintMatcher, ExactMatchMatcher>();
        services.AddSingleton<ITemplateStore>(sp =>
        {
            var demoTime = DateTimeOffset.UtcNow;
            return new InMemoryTemplateStore(
            [
                new(Guid.NewGuid(), 1001, "E1001", "Kim Minsu", new FingerprintTemplate([0x10, 0x01], TemplateFormat.Iso19794_2, 85, FingerPosition.RightIndex)),
                new(Guid.NewGuid(), 1002, "E1002", "Jordan Smith", new FingerprintTemplate([0x10, 0x02], TemplateFormat.Iso19794_2, 82, FingerPosition.RightIndex)),
            ], demoTime);
        });
        services.AddSingleton(sp =>
        {
            var manager = new ReaderManager(sp.GetServices<IFingerprintReaderProvider>());
            manager.Use(new SimulatedFingerprintReader());
            return manager;
        });
        services.AddSingleton<BiometricAuthService>();
#else
        // TODO(벤더 확정 후): 벤더 매처(IFingerprintMatcher)와 BiometricAuthService 등록.
        // 그 전까지 Release 빌드는 지문 서비스를 켜지 않으므로 로그인 화면은 PIN 만 표시한다.
        services.AddSingleton<ReaderManager>();
        services.AddSingleton<ITemplateStore>(sp => sp.GetRequiredService<EncryptedTemplateCache>());
#endif
    }
}
