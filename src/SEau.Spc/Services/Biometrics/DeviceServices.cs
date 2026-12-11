using System.Security.Cryptography;
using System.Text.Json;
using SEau.Spc.Biometrics;

namespace SEau.Spc.Services.Biometrics;

/// <summary>
/// 기기 식별자. 최초 실행 시 생성해 보관한다.
/// 서버 기기 등록(sec.Device) API 가 생기면 서버가 발급한 ID 로 교체한다.
/// </summary>
public static class DeviceIdentity
{
    private const string Key = "seau.spc.device-id";

    public static string GetOrCreate()
    {
        var id = Preferences.Default.Get(Key, string.Empty);
        if (string.IsNullOrEmpty(id))
        {
            id = Guid.NewGuid().ToString();
            Preferences.Default.Set(Key, id);
        }
        return id;
    }
}

/// <summary>템플릿 캐시 암호화 키를 SecureStorage(Android Keystore / Windows DPAPI)에 보관한다.</summary>
public sealed class SecureStorageKeyProvider : ITemplateKeyProvider
{
    private const string Key = "seau.spc.template-cache-key";
    private byte[]? _key;

    public async Task<byte[]> GetOrCreateKeyAsync(CancellationToken cancellationToken = default)
    {
        if (_key is not null)
        {
            return _key;
        }

        var stored = await SecureStorage.Default.GetAsync(Key);
        if (!string.IsNullOrEmpty(stored))
        {
            _key = Convert.FromBase64String(stored);
            return _key;
        }

        _key = RandomNumberGenerator.GetBytes(32);
        await SecureStorage.Default.SetAsync(Key, Convert.ToBase64String(_key));
        return _key;
    }
}

/// <summary>
/// 연결된 지문 스캐너 관리. 등록된 Provider 들(USB, BLE, 시뮬레이터)에서 장치를 찾아 1대를 활성으로 둔다.
/// </summary>
public sealed class ReaderManager(IEnumerable<IFingerprintReaderProvider> providers) : IActiveReaderAccessor
{
    public IFingerprintReader? Current { get; private set; }

    public IReadOnlyList<ReaderInfo> Discovered { get; private set; } = [];

    /// <summary>장치를 다시 검색하고, 현재 장치가 없으면 첫 번째 장치를 활성으로 정한다.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        var found = new List<(IFingerprintReaderProvider Provider, ReaderInfo Info)>();
        foreach (var provider in providers)
        {
            try
            {
                foreach (var info in await provider.DiscoverAsync(cancellationToken))
                {
                    found.Add((provider, info));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                System.Diagnostics.Debug.WriteLine($"[ReaderManager] {provider.Transport} discovery failed: {ex.Message}");
            }
        }

        Discovered = found.Select(f => f.Info).ToList();

        if (Current is not null && Discovered.Any(d => d.ReaderId == Current.Info.ReaderId))
        {
            return;
        }

        if (Current is not null)
        {
            await Current.DisposeAsync();
            Current = null;
        }

        if (found.Count > 0)
        {
            Current = found[0].Provider.Create(found[0].Info);
        }
    }

    /// <summary>시뮬레이터 등 이미 만들어진 리더를 직접 지정 (디버그용).</summary>
    public void Use(IFingerprintReader reader) => Current = reader;
}

/// <summary>
/// 인증 이벤트를 앱 데이터 폴더에 JSON Lines 로 쌓는다.
/// 서버 업로드(오프라인 큐 → REST API)는 다음 단계에서 이 파일을 읽어 전송·삭제한다.
/// </summary>
public sealed class LocalAuthEventQueue : IAuthEventSink
{
    private readonly string _path = Path.Combine(FileSystem.AppDataDirectory, "queue", "auth-events.jsonl");
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task WriteAsync(AuthEvent authEvent, CancellationToken cancellationToken = default)
    {
        var line = JsonSerializer.Serialize(authEvent) + Environment.NewLine;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await File.AppendAllTextAsync(_path, line, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }
}
