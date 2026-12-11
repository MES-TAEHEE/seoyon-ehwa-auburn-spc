using System.Globalization;
using MudBlazor;
using SEau.Spc.Contracts;

namespace SEau.Spc.Shared.Services;

/// <summary>화면 공통 표기: 시각(공장 현지), 숫자, 코드 → 이름, 신호등</summary>
public static class SpcFormat
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>화면 시각은 공장 현지 시간으로 통일 (오번 = Central Time). 브라우저 시간대와 무관</summary>
    public static TimeZoneInfo PlantZone { get; set; } = FindZone("America/Chicago", "Central Standard Time");

    private static TimeZoneInfo FindZone(params string[] ids)
    {
        foreach (var id in ids)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
        }
        return TimeZoneInfo.Utc;
    }

    public static DateTimeOffset Local(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, PlantZone);

    public static string Time(DateTimeOffset? t) => t is null ? "—" : Local(t.Value).ToString("MM-dd HH:mm", Inv);

    public static string TimeFull(DateTimeOffset? t) => t is null ? "—" : Local(t.Value).ToString("yyyy-MM-dd HH:mm", Inv);

    public static string Date(DateOnly d) => d.ToString("yyyy-MM-dd", Inv);

    /// <summary>"3 min ago" 처럼 지금부터 얼마 전인지 (기기·설비 마지막 신호)</summary>
    public static string Ago(DateTimeOffset? t)
    {
        if (t is null)
            return "never";
        var d = DateTimeOffset.UtcNow - t.Value;
        return d.TotalSeconds < 60 ? "just now"
            : d.TotalMinutes < 60 ? $"{(int)d.TotalMinutes} min ago"
            : d.TotalHours < 24 ? $"{(int)d.TotalHours} h ago"
            : d.TotalDays < 60 ? $"{(int)d.TotalDays} d ago"
            : Local(t.Value).ToString("yyyy-MM-dd", Inv);
    }

    public static string RoleShort(string role) => role switch
    {
        Roles.Inspector => "Inspector",
        Roles.QaManager => "QA manager",
        Roles.SysAdmin => "Admin",
        Roles.Viewer => "Viewer",
        Roles.Kiosk => "TV kiosk",
        _ => role,
    };

    /// <summary>공장 현지 기준 오늘 0시 (UTC 오프셋 포함)</summary>
    public static DateTimeOffset LocalMidnight(int daysAgo = 0)
    {
        var local = Local(DateTimeOffset.UtcNow).Date.AddDays(-daysAgo);
        return new DateTimeOffset(local, PlantZone.GetUtcOffset(local));
    }

    public static string Num(decimal? v, int decimals = 3)
        => v is null ? "—" : v.Value.ToString("N" + Math.Clamp(decimals, 0, 6), Inv);

    public static string Num(double v, int decimals = 3) => v.ToString("N" + Math.Clamp(decimals, 0, 6), Inv);

    public static string Ratio(decimal? v) => v is null ? "—" : v.Value.ToString("0.00", Inv);

    public static string Count(int v) => v.ToString("N0", Inv);

    public static string RoleName(string role) => role switch
    {
        Roles.Inspector => "Inspector",
        Roles.QaManager => "QA manager",
        Roles.SysAdmin => "System admin",
        _ => role,
    };

    public static string ProductionTypeName(string type) => type switch
    {
        ProductionTypes.Mass => "Mass",
        ProductionTypes.First => "First article",
        ProductionTypes.Last => "Last article",
        ProductionTypes.MoldChange => "Mold change",
        ProductionTypes.Test => "Test shot",
        _ => type,
    };

    public static string ChartTypeName(string chartType) => chartType switch
    {
        "XBAR_R" => "X̄-R",
        "XBAR_S" => "X̄-S",
        "I_MR" => "I-MR",
        _ => chartType,
    };

    /// <summary>관리도 위쪽(평균·개별값)과 아래쪽(산포) 이름</summary>
    public static (string X, string Dispersion) ChartAxisNames(string chartType) => chartType switch
    {
        "XBAR_S" => ("X̄", "S"),
        "I_MR" => ("I", "MR"),
        _ => ("X̄", "R"),
    };

    public static string ViolationName(string v) => v switch
    {
        "BeyondLimits" => "Outside control limits",
        "DispersionBeyondLimits" => "Dispersion above UCL",
        "RunSameSide" => "8 in a row on one side",
        "Trend" => "6 in a row trending",
        "TwoOfThreeBeyond2Sigma" => "2 of 3 beyond 2σ",
        "FourOfFiveBeyond1Sigma" => "4 of 5 beyond 1σ",
        _ => v,
    };

    public static bool IsOutOfControl(IEnumerable<string> violations)
        => violations.Any(v => v is "BeyondLimits" or "DispersionBeyondLimits");

    // ---------- 신호등 (FR-DB-05: 색 + 아이콘 + 글자) ----------

    public static Color StatusColor(string status) => status switch
    {
        "GOOD" => Color.Success,
        "WARNING" => Color.Warning,
        "CRITICAL" => Color.Error,
        _ => Color.Default,
    };

    public static string StatusIcon(string status) => status switch
    {
        "GOOD" => Icons.Material.Filled.CheckCircle,
        "WARNING" => Icons.Material.Filled.Warning,
        "CRITICAL" => Icons.Material.Filled.Error,
        _ => Icons.Material.Filled.HelpOutline,
    };

    public static string StatusText(string status) => status switch
    {
        "GOOD" => "Good",
        "WARNING" => "Watch",
        "CRITICAL" => "Below target",
        _ => "Not enough data",
    };

    public static Color SeverityColor(string severity) => severity switch
    {
        "CRITICAL" => Color.Error,
        "WARNING" => Color.Warning,
        _ => Color.Info,
    };

    public static string SeverityIcon(string severity) => severity switch
    {
        "CRITICAL" => Icons.Material.Filled.Error,
        "WARNING" => Icons.Material.Filled.Warning,
        _ => Icons.Material.Filled.Info,
    };

    public static string AlarmStatusText(string status) => status switch
    {
        AlarmStatuses.Open => "Open",
        AlarmStatuses.Ack => "Acknowledged",
        AlarmStatuses.Closed => "Closed",
        _ => status,
    };

    public static Color AlarmStatusColor(string status) => status switch
    {
        AlarmStatuses.Open => Color.Error,
        AlarmStatuses.Ack => Color.Warning,
        _ => Color.Default,
    };
}
