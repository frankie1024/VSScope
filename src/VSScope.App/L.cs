using System.Globalization;

namespace VSScope.App;

public static class L
{
    private static bool _isZh = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

    public static bool IsZh => _isZh;

    public static event Action? LanguageChanged;

    public static void SetLanguage(string setting)
    {
        var next = setting switch
        {
            "zh" => true,
            "en" => false,
            _ => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
        };
        if (_isZh == next) return;
        _isZh = next;
        LanguageChanged?.Invoke();
    }

    public static string T(string zh, string en) => _isZh ? zh : en;
}
