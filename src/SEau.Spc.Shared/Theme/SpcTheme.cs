using MudBlazor;

namespace SEau.Spc.Shared.Theme;

/// <summary>
/// 앱·웹 공통 테마 1벌. 업무 시스템다운 차분한 모양: 남색 머리줄, 흰 바탕, 회색 테두리, 거의 각진 모서리, 버튼 글자는 대문자로 바꾸지 않음.
/// 신호등 색은 SPC 판정과 같은 의미로만 쓴다.
/// </summary>
public static class SpcTheme
{
    public const string CompanyName = "Seoyon E-hwa Auburn";
    public const string ProductName = "Statistical Process Control";

    public const string Good = "#2E7D32";     // 녹: 정상
    public const string Warning = "#D98200";  // 황: 경계
    public const string Critical = "#C62828"; // 적: 이탈·미달

    private static readonly string[] FontStack =
        ["Segoe UI", "Malgun Gothic", "Noto Sans KR", "Arial", "Helvetica", "sans-serif"];

    public static MudTheme Create() => new()
    {
        PaletteLight = new PaletteLight
        {
            Primary = "#1F3A60",
            Secondary = "#4A5D73",
            Tertiary = "#6B7B8C",
            Info = "#2F5F8F",
            AppbarBackground = "#1F3A60",
            AppbarText = "#FFFFFF",
            Background = "#EEF0F3",
            Surface = "#FFFFFF",
            DrawerBackground = "#F7F8FA",
            DrawerText = "#1E2733",
            LinesDefault = "#D3D8DF",
            LinesInputs = "#B9C0CA",
            TableLines = "#E1E5EA",
            Success = Good,
            Warning = Warning,
            Error = Critical,
            TextPrimary = "#1E2733",
            TextSecondary = "#56616E",
        },
        PaletteDark = new PaletteDark
        {
            Primary = "#8FB2DA",
            Secondary = "#A3B1C2",
            AppbarBackground = "#141C27",
            Background = "#0F141B",
            Surface = "#18202B",
            DrawerBackground = "#141B24",
            LinesDefault = "#2C3643",
            Success = "#43A047",
            Warning = "#F0A030",
            Error = "#EF5350",
        },
        Typography = new Typography
        {
            Default = new DefaultTypography { FontFamily = FontStack, FontSize = ".875rem", LetterSpacing = "normal" },
            H4 = new H4Typography { FontFamily = FontStack, FontSize = "1.6rem", FontWeight = "600", LetterSpacing = "normal" },
            H5 = new H5Typography { FontFamily = FontStack, FontSize = "1.3rem", FontWeight = "600", LetterSpacing = "normal" },
            H6 = new H6Typography { FontFamily = FontStack, FontSize = "1.05rem", FontWeight = "600", LetterSpacing = "normal" },
            Button = new ButtonTypography { FontFamily = FontStack, FontWeight = "600", TextTransform = "none", LetterSpacing = "normal" },
        },
        LayoutProperties = new LayoutProperties
        {
            DefaultBorderRadius = "3px",
            AppbarHeight = "56px",
        },
    };
}
