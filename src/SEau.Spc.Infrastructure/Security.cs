using System.Security.Cryptography;

namespace SEau.Spc.Infrastructure;

/// <summary>PIN·비밀번호 해시 (PBKDF2-SHA256). sec.UserCredential 에 저장하는 값을 만든다.</summary>
public static class PinHasher
{
    public const string Algorithm = "PBKDF2-SHA256";
    public const int DefaultIterations = 210_000;

    public static (byte[] Salt, byte[] Hash, int Iterations) Hash(string pin, int iterations = DefaultIterations)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(pin, salt, iterations, HashAlgorithmName.SHA256, 32);
        return (salt, hash, iterations);
    }

    public static bool Verify(string pin, byte[] salt, byte[] expectedHash, int iterations)
    {
        var hash = Rfc2898DeriveBytes.Pbkdf2(pin, salt, iterations, HashAlgorithmName.SHA256, expectedHash.Length);
        return CryptographicOperations.FixedTimeEquals(hash, expectedHash);
    }

    /// <summary>현장 PIN 규칙: 숫자 4~8자리, 같은 숫자 반복·연속 숫자 금지</summary>
    public static string? Validate(string? pin)
    {
        if (string.IsNullOrEmpty(pin) || pin.Length is < 4 or > 8 || !pin.All(char.IsAsciiDigit))
            return "PIN must be 4 to 8 digits.";
        if (pin.Distinct().Count() == 1)
            return "PIN cannot repeat a single digit.";
        var ascending = true;
        var descending = true;
        for (var i = 1; i < pin.Length; i++)
        {
            ascending &= pin[i] - pin[i - 1] == 1;
            descending &= pin[i] - pin[i - 1] == -1;
        }
        return ascending || descending ? "PIN cannot be a simple sequence." : null;
    }
}

/// <summary>기기 키: 32바이트 무작위 값(Base64Url). DB 에는 SHA-256 만 저장</summary>
public static class DeviceKeys
{
    public static (string Key, byte[] Hash) Create()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        var key = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (key, HashKey(key));
    }

    public static byte[] HashKey(string key) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key));
}

public sealed class TemplateProtectionOptions
{
    public const string Section = "Biometrics:TemplateProtection";

    /// <summary>새로 암호화할 때 쓰는 키 버전</summary>
    public int CurrentKeyVersion { get; set; } = 1;

    /// <summary>버전 → Base64 32바이트 키. 운영 키는 appsettings 가 아니라 비밀 저장소(환경 변수·Key Vault 등)에 둔다</summary>
    public Dictionary<string, string> Keys { get; set; } = [];
}

/// <summary>
/// 서버 보관용 지문 템플릿 암호화 (AES-256-GCM). 형식: [nonce 12][tag 16][ciphertext]
/// 키는 DB 밖에 두고, DB 에는 KeyVersion 만 남겨 키 교체를 추적한다.
/// </summary>
public sealed class TemplateProtector
{
    private static readonly byte[] AssociatedData = "SEau.Spc.Template.v1"u8.ToArray();
    private readonly Dictionary<int, byte[]> _keys;
    private readonly int _current;

    public TemplateProtector(TemplateProtectionOptions options)
    {
        _keys = options.Keys.ToDictionary(kv => int.Parse(kv.Key), kv => Convert.FromBase64String(kv.Value));
        _current = options.CurrentKeyVersion;
        if (_keys.Values.Any(k => k.Length != 32))
            throw new InvalidOperationException("Template protection keys must be 32 bytes.");
    }

    public bool IsConfigured => _keys.ContainsKey(_current);

    public (byte[] Cipher, int KeyVersion) Protect(byte[] plaintext)
    {
        if (!_keys.TryGetValue(_current, out var key))
            throw new InvalidOperationException("Template protection key is not configured.");
        var output = new byte[12 + 16 + plaintext.Length];
        var nonce = output.AsSpan(0, 12);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plaintext, output.AsSpan(28), output.AsSpan(12, 16), AssociatedData);
        return (output, _current);
    }

    public byte[] Unprotect(byte[] cipher, int keyVersion)
    {
        if (!_keys.TryGetValue(keyVersion, out var key))
            throw new InvalidOperationException($"Template key version {keyVersion} is not available.");
        if (cipher.Length < 28)
            throw new CryptographicException("Template cipher is too short.");
        var plain = new byte[cipher.Length - 28];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(cipher.AsSpan(0, 12), cipher.AsSpan(28), cipher.AsSpan(12, 16), plain, AssociatedData);
        return plain;
    }
}
