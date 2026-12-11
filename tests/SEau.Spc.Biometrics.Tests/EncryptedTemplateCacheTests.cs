using System.Security.Cryptography;
using SEau.Spc.Biometrics;

namespace SEau.Spc.Biometrics.Tests;

public sealed class EncryptedTemplateCacheTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "seau-spc-tests", Guid.NewGuid().ToString("N"));

    private sealed class FixedKey(byte[] key) : ITemplateKeyProvider
    {
        public Task<byte[]> GetOrCreateKeyAsync(CancellationToken cancellationToken = default) => Task.FromResult(key);
    }

    private static EnrolledTemplate Sample(int userId) => new(
        Guid.NewGuid(), userId, $"E{userId:000}", $"Inspector {userId}",
        new FingerprintTemplate([1, 2, 3, (byte)userId], TemplateFormat.Iso19794_2, 77, FingerPosition.LeftIndex));

    private string FilePath => Path.Combine(_dir, "templates.bin");

    [Fact]
    public async Task Round_trips_templates_through_encrypted_file()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var syncedAt = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        var writer = new EncryptedTemplateCache(FilePath, new FixedKey(key));
        await writer.ReplaceAsync([Sample(1), Sample(2)], syncedAt);

        var reader = new EncryptedTemplateCache(FilePath, new FixedKey(key));
        var loaded = await reader.GetActiveAsync();

        Assert.Equal(2, loaded.Count);
        Assert.Equal("Inspector 2", loaded[1].DisplayName);
        Assert.Equal(new byte[] { 1, 2, 3, 2 }, loaded[1].Template.Data);
        Assert.Equal(syncedAt, await reader.GetLastSyncedAtAsync());
    }

    [Fact]
    public async Task File_does_not_contain_plaintext()
    {
        var cache = new EncryptedTemplateCache(FilePath, new FixedKey(RandomNumberGenerator.GetBytes(32)));
        await cache.ReplaceAsync([Sample(1)], DateTimeOffset.UtcNow);

        var raw = await File.ReadAllTextAsync(FilePath);
        Assert.DoesNotContain("Inspector", raw);
        Assert.DoesNotContain("E001", raw);
    }

    [Fact]
    public async Task Wrong_key_yields_empty_cache()
    {
        var writer = new EncryptedTemplateCache(FilePath, new FixedKey(RandomNumberGenerator.GetBytes(32)));
        await writer.ReplaceAsync([Sample(1)], DateTimeOffset.UtcNow);

        var reader = new EncryptedTemplateCache(FilePath, new FixedKey(RandomNumberGenerator.GetBytes(32)));

        Assert.Empty(await reader.GetActiveAsync());
        Assert.Null(await reader.GetLastSyncedAtAsync());
    }

    [Fact]
    public async Task Tampered_file_yields_empty_cache()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var writer = new EncryptedTemplateCache(FilePath, new FixedKey(key));
        await writer.ReplaceAsync([Sample(1)], DateTimeOffset.UtcNow);

        var bytes = await File.ReadAllBytesAsync(FilePath);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(FilePath, bytes);

        var reader = new EncryptedTemplateCache(FilePath, new FixedKey(key));
        Assert.Empty(await reader.GetActiveAsync());
    }

    [Fact]
    public async Task Clear_removes_file_and_templates()
    {
        var cache = new EncryptedTemplateCache(FilePath, new FixedKey(RandomNumberGenerator.GetBytes(32)));
        await cache.ReplaceAsync([Sample(1)], DateTimeOffset.UtcNow);

        await cache.ClearAsync();

        Assert.False(File.Exists(FilePath));
        Assert.Empty(await cache.GetActiveAsync());
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }
}
