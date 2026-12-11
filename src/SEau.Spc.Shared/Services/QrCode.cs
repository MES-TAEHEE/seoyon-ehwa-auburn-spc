using System.Globalization;
using System.Text;

namespace SEau.Spc.Shared.Services;

/// <summary>
/// 설비 QR 라벨용 QR 코드 생성기 (ISO/IEC 18004). 바이트 모드, 오류 정정 M(약 15% 손상 복구), 버전 1~10 자동.
/// 설비 QR 내용은 "SEAU:M:S1-IM-01" 처럼 짧으므로 이 범위면 충분하다 (버전 10-M = 213 바이트).
/// 알고리즘은 널리 쓰이는 공개 구현(Project Nayuki QR Code generator)과 같은 순서를 따른다.
/// </summary>
public sealed class QrCode
{
    // 버전 1~10, 오류 정정 M
    private static readonly int[] EccPerBlock = [-1, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26];
    private static readonly int[] Blocks = [-1, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5];
    private const int FormatEccM = 0; // L=1, M=0, Q=3, H=2

    public int Version { get; }
    public int Size { get; }
    private readonly bool[,] _modules;   // [y, x] true = 검정
    private readonly bool[,] _function;

    public bool this[int x, int y] => x >= 0 && y >= 0 && x < Size && y < Size && _modules[y, x];

    private QrCode(int version)
    {
        Version = version;
        Size = version * 4 + 17;
        _modules = new bool[Size, Size];
        _function = new bool[Size, Size];
    }

    public static QrCode Encode(string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        var version = 1;
        for (; version <= 10; version++)
        {
            var countBits = version <= 9 ? 8 : 16;
            if (4 + countBits + data.Length * 8 <= DataCodewords(version) * 8)
                break;
        }
        if (version > 10)
            throw new ArgumentException("Text too long for a machine label QR code.", nameof(text));

        // 비트열: 모드(0100) + 길이 + 데이터 + 종료(최대 4비트) + 바이트 정렬 + 패딩(EC 11)
        var bits = new List<bool>();
        void Append(int value, int length)
        {
            for (var i = length - 1; i >= 0; i--)
                bits.Add(((value >> i) & 1) != 0);
        }
        Append(0b0100, 4);
        Append(data.Length, version <= 9 ? 8 : 16);
        foreach (var b in data)
            Append(b, 8);
        var capacity = DataCodewords(version) * 8;
        Append(0, Math.Min(4, capacity - bits.Count));
        Append(0, (8 - bits.Count % 8) % 8);
        for (var pad = 0xEC; bits.Count < capacity; pad ^= 0xEC ^ 0x11)
            Append(pad, 8);

        var codewords = new byte[bits.Count / 8];
        for (var i = 0; i < bits.Count; i++)
            if (bits[i])
                codewords[i >> 3] |= (byte)(1 << (7 - (i & 7)));

        var qr = new QrCode(version);
        qr.DrawFunctionPatterns();
        qr.DrawCodewords(qr.AddEccAndInterleave(codewords));

        var best = 0;
        var bestPenalty = int.MaxValue;
        for (var mask = 0; mask < 8; mask++)
        {
            qr.ApplyMask(mask);
            qr.DrawFormatBits(mask);
            var penalty = qr.Penalty();
            if (penalty < bestPenalty)
            {
                best = mask;
                bestPenalty = penalty;
            }
            qr.ApplyMask(mask); // XOR 이므로 한 번 더 적용하면 원래대로
        }
        qr.ApplyMask(best);
        qr.DrawFormatBits(best);
        return qr;
    }

    /// <summary>SVG 마크업. 여백(quiet zone) 4칸 포함, 크기는 CSS 로 정한다</summary>
    public string ToSvg(int border = 4, string dark = "#000", string light = "#fff")
    {
        var sb = new StringBuilder();
        var dim = Size + border * 2;
        sb.Append(CultureInfo.InvariantCulture,
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {dim} {dim}\" shape-rendering=\"crispEdges\" role=\"img\">");
        sb.Append(CultureInfo.InvariantCulture, $"<rect width=\"{dim}\" height=\"{dim}\" fill=\"{light}\"/><path fill=\"{dark}\" d=\"");
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
                if (_modules[y, x])
                    sb.Append(CultureInfo.InvariantCulture, $"M{x + border},{y + border}h1v1h-1z");
        sb.Append("\"/></svg>");
        return sb.ToString();
    }

    // ---------------------------------------------------------------- 고정 패턴

    private void DrawFunctionPatterns()
    {
        for (var i = 0; i < Size; i++)
        {
            SetFunction(6, i, i % 2 == 0);
            SetFunction(i, 6, i % 2 == 0);
        }
        DrawFinder(3, 3);
        DrawFinder(Size - 4, 3);
        DrawFinder(3, Size - 4);

        var align = AlignmentPositions();
        var n = align.Length;
        for (var i = 0; i < n; i++)
            for (var j = 0; j < n; j++)
                if (!((i == 0 && j == 0) || (i == 0 && j == n - 1) || (i == n - 1 && j == 0)))
                    DrawAlignment(align[i], align[j]);

        DrawFormatBits(0);
        DrawVersion();
    }

    private void DrawFinder(int x, int y)
    {
        for (var dy = -4; dy <= 4; dy++)
            for (var dx = -4; dx <= 4; dx++)
            {
                var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                int xx = x + dx, yy = y + dy;
                if (xx >= 0 && xx < Size && yy >= 0 && yy < Size)
                    SetFunction(xx, yy, dist != 2 && dist != 4);
            }
    }

    private void DrawAlignment(int x, int y)
    {
        for (var dy = -2; dy <= 2; dy++)
            for (var dx = -2; dx <= 2; dx++)
                SetFunction(x + dx, y + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
    }

    private void DrawFormatBits(int mask)
    {
        var data = (FormatEccM << 3) | mask;
        var rem = data;
        for (var i = 0; i < 10; i++)
            rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        var bits = ((data << 10) | rem) ^ 0x5412;

        for (var i = 0; i <= 5; i++)
            SetFunction(8, i, Bit(bits, i));
        SetFunction(8, 7, Bit(bits, 6));
        SetFunction(8, 8, Bit(bits, 7));
        SetFunction(7, 8, Bit(bits, 8));
        for (var i = 9; i < 15; i++)
            SetFunction(14 - i, 8, Bit(bits, i));

        for (var i = 0; i < 8; i++)
            SetFunction(Size - 1 - i, 8, Bit(bits, i));
        for (var i = 8; i < 15; i++)
            SetFunction(8, Size - 15 + i, Bit(bits, i));
        SetFunction(8, Size - 8, true);
    }

    private void DrawVersion()
    {
        if (Version < 7)
            return;
        var rem = Version;
        for (var i = 0; i < 12; i++)
            rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
        var bits = (Version << 12) | rem;
        for (var i = 0; i < 18; i++)
        {
            var bit = Bit(bits, i);
            int a = Size - 11 + i % 3, b = i / 3;
            SetFunction(a, b, bit);
            SetFunction(b, a, bit);
        }
    }

    private int[] AlignmentPositions()
    {
        if (Version == 1)
            return [];
        var num = Version / 7 + 2;
        var step = (Version * 8 + num * 3 + 5) / (num * 4 - 4) * 2;
        var result = new int[num];
        result[0] = 6;
        for (int i = num - 1, pos = Size - 7; i >= 1; i--, pos -= step)
            result[i] = pos;
        return result;
    }

    private void SetFunction(int x, int y, bool dark)
    {
        _modules[y, x] = dark;
        _function[y, x] = true;
    }

    // ---------------------------------------------------------------- 데이터 + 오류 정정

    private static int RawDataModules(int ver)
    {
        var result = (16 * ver + 128) * ver + 64;
        if (ver >= 2)
        {
            var numAlign = ver / 7 + 2;
            result -= (25 * numAlign - 10) * numAlign - 55;
            if (ver >= 7)
                result -= 36;
        }
        return result;
    }

    private static int DataCodewords(int ver) => RawDataModules(ver) / 8 - EccPerBlock[ver] * Blocks[ver];

    private byte[] AddEccAndInterleave(byte[] data)
    {
        int numBlocks = Blocks[Version], eccLen = EccPerBlock[Version];
        var raw = RawDataModules(Version) / 8;
        var numShort = numBlocks - raw % numBlocks;
        var shortLen = raw / numBlocks;

        var divisor = RsDivisor(eccLen);
        var blocks = new List<byte[]>();
        for (int i = 0, k = 0; i < numBlocks; i++)
        {
            var len = shortLen - eccLen + (i < numShort ? 0 : 1);
            var dat = data[k..(k + len)];
            k += len;
            var ecc = RsRemainder(dat, divisor);
            var block = new byte[shortLen + 1];
            Array.Copy(dat, block, dat.Length);
            // 짧은 블록은 데이터 뒤 1칸을 비워 둔다 (인터리브 때 건너뜀)
            Array.Copy(ecc, 0, block, shortLen + 1 - eccLen, eccLen);
            blocks.Add(block);
        }

        var result = new List<byte>(raw);
        for (var i = 0; i < shortLen + 1; i++)
            for (var j = 0; j < blocks.Count; j++)
                if (i != shortLen - eccLen || j >= numShort)
                    result.Add(blocks[j][i]);
        return result.ToArray();
    }

    private static byte[] RsDivisor(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        var root = 1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < degree; j++)
            {
                result[j] = Mul(result[j], root);
                if (j + 1 < degree)
                    result[j] ^= result[j + 1];
            }
            root = Mul(root, 0x02);
        }
        return result;
    }

    private static byte[] RsRemainder(byte[] data, byte[] divisor)
    {
        var result = new byte[divisor.Length];
        foreach (var b in data)
        {
            var factor = b ^ result[0];
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (var i = 0; i < result.Length; i++)
                result[i] ^= Mul(divisor[i], factor);
        }
        return result;
    }

    private static byte Mul(int x, int y)
    {
        var z = 0;
        for (var i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }

    private void DrawCodewords(byte[] data)
    {
        var i = 0;
        for (var right = Size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
                right = 5;
            for (var vert = 0; vert < Size; vert++)
            {
                for (var j = 0; j < 2; j++)
                {
                    var x = right - j;
                    var upward = ((right + 1) & 2) == 0;
                    var y = upward ? Size - 1 - vert : vert;
                    if (!_function[y, x] && i < data.Length * 8)
                    {
                        _modules[y, x] = Bit(data[i >> 3], 7 - (i & 7));
                        i++;
                    }
                }
            }
        }
    }

    private void ApplyMask(int mask)
    {
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
            {
                var invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (x / 3 + y / 2) % 2 == 0,
                    5 => x * y % 2 + x * y % 3 == 0,
                    6 => (x * y % 2 + x * y % 3) % 2 == 0,
                    _ => ((x + y) % 2 + x * y % 3) % 2 == 0,
                };
                if (invert && !_function[y, x])
                    _modules[y, x] = !_modules[y, x];
            }
    }

    /// <summary>마스크 선택용 벌점 (규칙 1: 같은 색 5칸 이상 연속, 2: 2×2 덩어리, 3: 파인더 닮은꼴, 4: 흑백 비율)</summary>
    private int Penalty()
    {
        var result = 0;
        for (var pass = 0; pass < 2; pass++)
        {
            for (var a = 0; a < Size; a++)
            {
                var run = 0;
                var prev = false;
                var line = new bool[Size];
                for (var b = 0; b < Size; b++)
                {
                    var v = pass == 0 ? _modules[a, b] : _modules[b, a];
                    line[b] = v;
                    if (b > 0 && v == prev)
                    {
                        run++;
                        if (run == 5) result += 3;
                        else if (run > 5) result++;
                    }
                    else
                    {
                        run = 1;
                        prev = v;
                    }
                }
                for (var b = 0; b + 6 < Size; b++)
                {
                    if (line[b] && !line[b + 1] && line[b + 2] && line[b + 3] && line[b + 4] && !line[b + 5] && line[b + 6])
                    {
                        var before = b >= 4 && !line[b - 1] && !line[b - 2] && !line[b - 3] && !line[b - 4];
                        var after = b + 10 < Size && !line[b + 7] && !line[b + 8] && !line[b + 9] && !line[b + 10];
                        if (before || after || b < 4 || b + 10 >= Size)
                            result += 40;
                    }
                }
            }
        }
        var dark = 0;
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
            {
                if (_modules[y, x])
                    dark++;
                if (x + 1 < Size && y + 1 < Size)
                {
                    var c = _modules[y, x];
                    if (c == _modules[y, x + 1] && c == _modules[y + 1, x] && c == _modules[y + 1, x + 1])
                        result += 3;
                }
            }
        var total = Size * Size;
        var k = (Math.Abs(dark * 20 - total * 10) + total - 1) / total - 1;
        return result + Math.Max(0, k) * 10;
    }

    private static bool Bit(int x, int i) => ((x >> i) & 1) != 0;
}
