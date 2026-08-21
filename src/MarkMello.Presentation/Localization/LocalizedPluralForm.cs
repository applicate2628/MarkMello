using MarkMello.Domain;

namespace MarkMello.Presentation.Localization;

/// <summary>
/// Which grammatical form a localized string needs for a given count.
/// </summary>
public enum PluralForm
{
    /// <summary>Russian «строка», English "line".</summary>
    One,

    /// <summary>Russian «строки». English folds this into <see cref="Many"/>.</summary>
    Few,

    /// <summary>Russian «строк», English "lines".</summary>
    Many,
}

/// <summary>
/// The single owner of plural-form selection for this shell's two languages.
///
/// <para>It exists because one <c>{0}</c>-substitution string cannot carry a count in
/// Russian: «1 строка» / «2 строки» / «5 строк» are three different words, and the
/// shipped document-health banner avoided the problem entirely by carrying no count at
/// all (see the comment above <c>DocumentHealthBannerNotice</c> in
/// <see cref="LocalizationService"/>). The review sheet inherits that rule — exactly one
/// of its strings takes a count, the elided-body line — so exactly one string needs
/// three forms, and this is where the choice between them is made.</para>
///
/// <para>The rule is per LANGUAGE, not shared: applying the Russian rule to English
/// would render "21 more line". English has two forms and selects on <c>n == 1</c>;
/// Russian has three and selects on the last digit, with the teens exempted.</para>
/// </summary>
public static class LocalizedPluralForm
{
    /// <summary>
    /// The form <paramref name="count"/> takes in <paramref name="language"/>.
    /// <see cref="AppLanguage.System"/> is treated as English — the same fallback
    /// <see cref="LocalizationService"/> uses for an unsupported system culture.
    /// </summary>
    public static PluralForm Select(AppLanguage language, int count)
    {
        var n = count < 0 ? -count : count;

        if (language != AppLanguage.Russian)
        {
            return n == 1 ? PluralForm.One : PluralForm.Many;
        }

        var lastTwo = n % 100;
        if (lastTwo is >= 11 and <= 14)
        {
            return PluralForm.Many;
        }

        return (n % 10) switch
        {
            1 => PluralForm.One,
            2 or 3 or 4 => PluralForm.Few,
            _ => PluralForm.Many,
        };
    }
}
