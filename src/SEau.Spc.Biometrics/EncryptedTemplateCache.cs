using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SEau.Spc.Biometrics;

/// <summary>
/// 기기 템플릿 캐시 암호화 키(32바이트) 공급자.
/// MAUI 에서는 Android Keystore 기반 SecureStorage 에 보관한다.
/// </summary>
public interface ITemplateKeyProvider
{
    Task<byte[]> GetOrCreateKeyAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// 서버에서 받은 활성 템플릿을 AES-256-GCM 으로 암호화해 파일 1개로 보관한다.
/// 파일 형식: [버전 1B][nonce 12B][tag 16B][암호문]. 위·변조 시 복호화가 실패하고 빈 캐시로 취급한다.
/// </summary>
public sealed class EncryptedTemplateCache(string filePath, ITemplateKeyProvider keyProvider) : ITemplateStore
{
    private const byte FormatVersion = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly byte[] AssociatedData = Encoding.UTF8.GetBytes("SEau.Spc.TemplateCache.v1");

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Snapshot? _loaded;

    public async Task<IReadOnlyList<EnrolledTemplate>> GetActiveAsync(CancellationToken cancellationToken = default)
        => (await LoadAsync(cancellationToken).ConfigureAwait(false)).Templates;

    public async Task<DateTimeOffset?> GetLastSyncedAtAsync(CancellationToken cancellationToken = default)
        => (await LoadAsync(cancellationToken).ConfigureAwait(false)).SyncedAt;

    /// <summary>서버 동기화 결과로 캐시 전체를 교체한다 (폐기된 템플릿은 목록에서 빠져 있어야 한다).</summary>
    public async Task ReplaceAsync(IEnumerable<EnrolledTemplate> templates, DateTimeOffset syncedAt, CancellationToken cancellationToken = default)
    {
        var snapshot = new Snapshot(syncedAt, templates.ToList());
        var plain = JsonSerializer.SerializeToUtf8Bytes(snapshot);
        var key = await keyProvider.GetOrCreateKeyAsync(cancellationToken).ConfigureAwait(false);

        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];
        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Encrypt(nonce, plain, cipher, tag, AssociatedData);
        }
        CryptographicOperations.ZeroMemory(plain);

        var buffer = new byte[1 + NonceSize + TagSize + cipher.Length];
        buffer[0] = FormatVersion;
        nonce.CopyTo(buffer, 1);
        tag.CopyTo(buffer, 1 + NonceSize);
        cipher.CopyTo(buffer, 1 + NonceSize + TagSize);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
            var temp = filePath + ".tmp";
            await File.WriteAllBytesAsync(temp, buffer, cancellationToken).ConfigureAwait(false);
            File.Move(temp, filePath, overwrite: true);
            _loaded = snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>기기 차단·로그아웃 시 캐시 삭제.</summary>
    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
            _loaded = Snapshot.Empty;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Snapshot> LoadAsync(CancellationToken ct)
    {
        if (_loaded is not null)
        {
            return _loaded;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_loaded is not null)
            {
                return _loaded;
            }

            _loaded = await ReadFileAsync(ct).ConfigureAwait(false);
            return _loaded;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Snapshot> ReadFileAsync(CancellationToken ct)
    {
        if (!File.Exists(filePath))
        {
            return Snapshot.Empty;
        }

        var buffer = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false);
        if (buffer.Length < 1 + NonceSize + TagSize || buffer[0] != FormatVersion)
        {
            return Snapshot.Empty;
        }

        var key = await keyProvider.GetOrCreateKeyAsync(ct).ConfigureAwait(false);
        var nonce = buffer.AsSpan(1, NonceSize);
        var tag = buffer.AsSpan(1 + NonceSize, TagSize);
        var cipher = buffer.AsSpan(1 + NonceSize + TagSize);
        var plain = new byte[cipher.Length];

        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, cipher, tag, plain, AssociatedData);
            return JsonSerializer.Deserialize<Snapshot>(plain) ?? Snapshot.Empty;
        }
        catch (AuthenticationTagMismatchException)
        {
            // 키가 바뀌었거나 파일이 변조됨 → 신뢰하지 않고 재동기화를 기다린다.
            return Snapshot.Empty;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private sealed record Snapshot(DateTimeOffset? SyncedAt, List<EnrolledTemplate> Templates)
    {
        public static readonly Snapshot Empty = new(null, []);
    }
}
