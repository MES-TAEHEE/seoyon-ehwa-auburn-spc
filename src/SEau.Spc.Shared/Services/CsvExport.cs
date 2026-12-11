using System.Globalization;
using System.Text;
using Microsoft.JSInterop;

namespace SEau.Spc.Shared.Services;

/// <summary>
/// 화면 표를 엑셀에서 바로 열리는 CSV 로 내려받는다 (UTF-8 BOM, 쉼표 구분, RFC 4180 따옴표 규칙).
/// 수식으로 해석될 수 있는 값(=, +, -, @ 로 시작하는 글자)은 앞에 ' 를 붙여 CSV 인젝션을 막는다.
/// </summary>
public sealed class CsvBuilder
{
    private readonly StringBuilder _sb = new();

    public CsvBuilder Line(params object?[] cells)
    {
        for (var i = 0; i < cells.Length; i++)
        {
            if (i > 0) _sb.Append(',');
            _sb.Append(Escape(cells[i]));
        }
        _sb.Append("\r\n");
        return this;
    }

    public CsvBuilder Blank() { _sb.Append("\r\n"); return this; }

    private static string Escape(object? v)
    {
        var s = v switch
        {
            null => "",
            decimal d => d.ToString(CultureInfo.InvariantCulture),
            double d => d.ToString(CultureInfo.InvariantCulture),
            DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTimeOffset t => SpcFormat.TimeFull(t),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => v.ToString() ?? "",
        };
        if (v is string && s.Length > 0 && s[0] is '=' or '+' or '-' or '@')
            s = "'" + s;
        return s.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    public override string ToString() => _sb.ToString();

    public ValueTask DownloadAsync(IJSRuntime js, string fileName) => js.InvokeVoidAsync("spc.download", fileName, ToString());
}
