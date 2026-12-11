using System.Text;
using SEau.Spc.Shared.Services;

namespace SEau.Spc.Api.Tests;

/// <summary>
/// 설비 QR 라벨 생성기 검증: 인코더와 따로 짠 최소 디코더로 읽어 본다.
/// 형식 정보(BCH) → 마스크 해제 → 지그재그 읽기 → 블록 분리 → Reed–Solomon 신드롬 0 확인 → 바이트 모드 내용 비교.
/// </summary>
public sealed class QrCodeTests
{
    [Theory]
    [InlineData("SEAU:M:S1-IM-01")]                       // 버전 1
    [InlineData("SEAU:M:S2-IM-06")]
    [InlineData("SEAU:M:VERY-LONG-MACHINE-CODE-0001")]    // 버전 3
    [InlineData("SEAU:M:ABCDEFGHIJKLMNOPQRSTUVWXYZ-0123456789-abcdefghijklmnopqrstuvwxyz")]   // 블록 2개 이상
    [InlineData("SEAU:M:" + "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789")]   // 버전 7 이상
    public void Encoded_label_decodes_back(string text)
    {
        var qr = QrCode.Encode(text);
        Assert.Equal(text, Decode(qr));
    }

    // ---------------------------------------------------------------- 독립 디코더 (M 레벨 전용)

    private static readonly int[] EccPerBlock = [0, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26];
    private static readonly int[] Blocks = [0, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5];

    private static string Decode(QrCode qr)
    {
        var size = qr.Size;
        var version = (size - 17) / 4;

        // 형식 정보: 왼쪽 위 사본을 읽어 BCH 로 검증
        var raw = 0;
        int[][] at = [[8, 0], [8, 1], [8, 2], [8, 3], [8, 4], [8, 5], [8, 7], [8, 8], [7, 8], [5, 8], [4, 8], [3, 8], [2, 8], [1, 8], [0, 8]];
        for (var i = 0; i < 15; i++)
            if (qr[at[i][0], at[i][1]])
                raw |= 1 << i;
        var format = raw ^ 0x5412;
        Assert.Equal(0, Bch(format, 0x537, 10));
        Assert.Equal(0, format >> 13);           // 상위 2비트 00 = 오류 정정 M
        var mask = (format >> 10) & 7;

        // 두 번째 사본도 같아야 한다
        var raw2 = 0;
        for (var i = 0; i < 8; i++)
            if (qr[size - 1 - i, 8]) raw2 |= 1 << i;
        for (var i = 8; i < 15; i++)
            if (qr[8, size - 15 + i]) raw2 |= 1 << i;
        Assert.Equal(raw, raw2);
        Assert.True(qr[8, size - 8]);            // 고정 검정 모듈

        var reserved = Reserved(size, version);
        var bits = new List<bool>();
        for (var right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            var upward = ((right + 1) & 2) == 0;
            for (var v = 0; v < size; v++)
            {
                var y = upward ? size - 1 - v : v;
                for (var j = 0; j < 2; j++)
                {
                    var x = right - j;
                    if (reserved[y, x]) continue;
                    bits.Add(qr[x, y] ^ MaskBit(mask, x, y));
                }
            }
        }
        var total = bits.Count / 8;
        var cw = new byte[total];
        for (var i = 0; i < total * 8; i++)
            if (bits[i]) cw[i >> 3] |= (byte)(0x80 >> (i & 7));

        // 블록 분리 (짧은 블록 먼저)
        int nb = Blocks[version], ecc = EccPerBlock[version];
        var shortLen = total / nb;
        var numShort = nb - total % nb;
        var blocks = Enumerable.Range(0, nb).Select(b => new List<byte>()).ToArray();
        var k = 0;
        var dataLen = shortLen - ecc;
        for (var i = 0; i <= dataLen; i++)
            for (var b = 0; b < nb; b++)
                if (i < dataLen || b >= numShort)
                    blocks[b].Add(cw[k++]);
        for (var i = 0; i < ecc; i++)
            for (var b = 0; b < nb; b++)
                blocks[b].Add(cw[k++]);
        Assert.Equal(total, k);

        var data = new List<byte>();
        foreach (var block in blocks)
        {
            for (var s = 0; s < ecc; s++)
                Assert.Equal(0, Syndrome(block, Exp(s)));
            data.AddRange(block.Take(block.Count - ecc));
        }

        // 바이트 모드
        var stream = data.SelectMany(b => Enumerable.Range(0, 8).Select(i => ((b >> (7 - i)) & 1) == 1)).ToList();
        var p = 0;
        int Read(int n) { var v = 0; for (var i = 0; i < n; i++) v = (v << 1) | (stream[p++] ? 1 : 0); return v; }
        Assert.Equal(0b0100, Read(4));
        var len = Read(version <= 9 ? 8 : 16);
        var bytes = new byte[len];
        for (var i = 0; i < len; i++) bytes[i] = (byte)Read(8);
        return Encoding.UTF8.GetString(bytes);
    }

    private static int Bch(int value, int poly, int degree)
    {
        var v = value;
        for (var i = 14; i >= degree; i--)
            if (((v >> i) & 1) != 0)
                v ^= poly << (i - degree);
        return v;
    }

    private static bool MaskBit(int mask, int x, int y) => mask switch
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

    /// <summary>데이터가 아닌 칸: 파인더+구분선, 타이밍, 정렬 패턴, 형식·버전 정보, 고정 검정 모듈</summary>
    private static bool[,] Reserved(int size, int version)
    {
        var r = new bool[size, size];
        void Box(int x0, int y0, int w, int h)
        {
            for (var y = Math.Max(0, y0); y < Math.Min(size, y0 + h); y++)
                for (var x = Math.Max(0, x0); x < Math.Min(size, x0 + w); x++)
                    r[y, x] = true;
        }
        Box(0, 0, 9, 9);
        Box(size - 8, 0, 8, 9);
        Box(0, size - 8, 9, 8);
        Box(6, 0, 1, size);
        Box(0, 6, size, 1);
        if (version >= 2)
        {
            // 표준 표 (버전 2~10)
            int[][] table = [[], [], [6, 18], [6, 22], [6, 26], [6, 30], [6, 34], [6, 22, 38], [6, 24, 42], [6, 26, 46], [6, 28, 50]];
            var pos = table[version];
            foreach (var cy in pos)
                foreach (var cx in pos)
                    if (!((cx == 6 && cy == 6) || (cx == 6 && cy == pos[^1]) || (cx == pos[^1] && cy == 6)))
                        Box(cx - 2, cy - 2, 5, 5);
        }
        if (version >= 7)
        {
            Box(size - 11, 0, 3, 6);
            Box(0, size - 11, 6, 3);
        }
        return r;
    }

    private static int Syndrome(List<byte> block, int alpha)
    {
        var s = 0;
        foreach (var b in block)
            s = Mul(s, alpha) ^ b;
        return s;
    }

    private static int Exp(int n)
    {
        var v = 1;
        for (var i = 0; i < n; i++) v = Mul(v, 2);
        return v;
    }

    private static int Mul(int a, int b)
    {
        var r = 0;
        while (b > 0)
        {
            if ((b & 1) != 0) r ^= a;
            a <<= 1;
            if ((a & 0x100) != 0) a ^= 0x11D;
            b >>= 1;
        }
        return r;
    }
}
