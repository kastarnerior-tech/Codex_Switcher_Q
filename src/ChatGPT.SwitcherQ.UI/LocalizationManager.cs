using System.Windows;
using ChatGPT.SwitcherQ.Core;

namespace ChatGPT.SwitcherQ.UI;

public static class LocalizationManager
{
    private const string RuUri = "pack://application:,,,/ChatGPT.SwitcherQ.UI;component/Themes/Strings.ru.xaml";
    private const string EnUri = "pack://application:,,,/ChatGPT.SwitcherQ.UI;component/Themes/Strings.en.xaml";

    public static void ApplyLanguage(AppLanguage language)
    {
        Loc.Current = language;
        var app = Application.Current;
        if (app is null) return;

        var targetUri = new Uri(language == AppLanguage.En ? EnUri : RuUri);
        var dicts = app.Resources.MergedDictionaries;
        var existing = dicts.FirstOrDefault(d =>
            d.Source is not null &&
            (d.Source.OriginalString.Contains("Strings.ru.xaml", StringComparison.OrdinalIgnoreCase) ||
             d.Source.OriginalString.Contains("Strings.en.xaml", StringComparison.OrdinalIgnoreCase)));

        if (existing is not null && existing.Source == targetUri)
            return;

        var replacement = new ResourceDictionary { Source = targetUri };
        if (existing is not null)
        {
            var idx = dicts.IndexOf(existing);
            dicts[idx] = replacement;
        }
        else
        {
            dicts.Add(replacement);
        }
    }
}
