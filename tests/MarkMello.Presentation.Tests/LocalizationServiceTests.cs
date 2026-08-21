using MarkMello.Domain;
using MarkMello.Presentation.Localization;
using System.Reflection;

namespace MarkMello.Presentation.Tests;

public sealed class LocalizationServiceTests
{
    [Fact]
    public void EnglishAndRussianDictionariesExposeSameKeys()
    {
        var english = GetDictionary("English");
        var russian = GetDictionary("Russian");

        Assert.Empty(english.Keys.Except(russian.Keys));
        Assert.Empty(russian.Keys.Except(english.Keys));
    }


    /// <summary>
    /// The document-health surface reports; it does not repair. Two things must hold
    /// in the strings themselves, because a string is where the promise is actually
    /// made to the reader.
    /// <para>
    /// First, the retired keys must be GONE rather than reused: "DocumentHealthBanner"
    /// asserted a count of "broken formula(s)" and "DocumentHealthApply" labelled a
    /// button that overwrote the file. Keeping either identifier alive with new text
    /// would leave a stale meaning attached to a live name.
    /// </para>
    /// <para>
    /// Second, no user-visible string on this surface may claim a proven defect or
    /// offer a repair. The check finds a FORMAT MISMATCH — a verifiable fact about
    /// delimiters — and the words "broken", "fix", "repair" and "defect" all assert
    /// more than it knows. They stay internal to the analyzer.
    /// </para>
    /// </summary>
    [Fact]
    public void DocumentHealthStringsReportAFormatMismatchAndOfferNoRepair()
    {
        var english = GetDictionary("English");
        var russian = GetDictionary("Russian");

        foreach (var dictionary in new[] { english, russian })
        {
            Assert.DoesNotContain("DocumentHealthBanner", dictionary.Keys);
            Assert.DoesNotContain("DocumentHealthApply", dictionary.Keys);
            Assert.Contains("DocumentHealthBannerNotice", dictionary.Keys);
            Assert.Contains("DocumentHealthBannerTooltip", dictionary.Keys);
            Assert.Contains("DocumentHealthDismiss", dictionary.Keys);
        }

        string[] verdictWords = ["broken", "fix", "repair", "defect", "битых", "почин", "исправ"];
        foreach (var dictionary in new[] { english, russian })
        {
            foreach (var entry in dictionary)
            {
                if (!entry.Key.StartsWith("DocumentHealth", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (var word in verdictWords)
                {
                    Assert.DoesNotContain(word, entry.Value, StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        // The delimiters are the most useful token in the sentence: a reader can
        // pattern-match them against their own source without translating jargon,
        // so they must survive translation untranslated.
        foreach (var dictionary in new[] { english, russian })
        {
            Assert.Contains(@"\[", dictionary["DocumentHealthBannerNotice"], StringComparison.Ordinal);
            Assert.Contains("$$", dictionary["DocumentHealthBannerNotice"], StringComparison.Ordinal);
        }

        // Count-free by construction: no "{0}" means no per-language plural
        // agreement to get wrong (Russian needs three forms a single
        // "{0}"-substitution string cannot express).
        foreach (var dictionary in new[] { english, russian })
        {
            Assert.DoesNotContain("{0}", dictionary["DocumentHealthBannerNotice"], StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The review sheet inherits the banner's count-free rule, and this is where that rule
    /// can be caught at authoring time rather than by a reader seeing «5 формула».
    /// <para>
    /// EXACTLY ONE key on this surface may take a <c>{0}</c>: the elided-body line, whose
    /// count is unavoidable because it says how much of the block is not shown. Every other
    /// number reaches the reader as a numeral appended OUTSIDE a localized string, e.g.
    /// "Replace (12)" / «Заменить (12)», where neither language asks for agreement. The
    /// counted key therefore carries three Russian forms; shipping it as one key would
    /// re-open the agreement problem the previous increment closed by removing the count
    /// from the banner entirely.
    /// </para>
    /// </summary>
    [Fact]
    public void NoReviewSheetStringTakesACountExceptTheElidedBodyLine()
    {
        var english = GetDictionary("English");
        var russian = GetDictionary("Russian");

        string[] countedKeys =
        [
            "DocumentHealthReviewMoreLinesOne",
            "DocumentHealthReviewMoreLinesFew",
            "DocumentHealthReviewMoreLinesMany",
        ];

        foreach (var dictionary in new[] { english, russian })
        {
            foreach (var key in countedKeys)
            {
                Assert.Contains(key, dictionary.Keys);
                Assert.Contains("{0}", dictionary[key], StringComparison.Ordinal);
            }

            foreach (var entry in dictionary)
            {
                if (!entry.Key.StartsWith("DocumentHealthReview", StringComparison.Ordinal)
                    || countedKeys.Contains(entry.Key))
                {
                    continue;
                }

                Assert.DoesNotContain("{0}", entry.Value, StringComparison.Ordinal);
            }
        }

        // The three Russian forms must actually differ, or they are one key wearing three
        // names and the selector below them is decorative.
        var forms = countedKeys.Select(key => russian[key]).ToArray();
        Assert.Equal(3, forms.Distinct(StringComparer.Ordinal).Count());

        // The residue sentence is count-free BY DESIGN, not by accident: it is the one
        // place a count would have to sit inside a sentence, and the reader can already
        // see which boxes they unchecked.
        foreach (var dictionary in new[] { english, russian })
        {
            Assert.DoesNotContain("{0}", dictionary["DocumentHealthReviewResidue"], StringComparison.Ordinal);
            // The literal delimiters are the useful token and must survive translation.
            Assert.Contains(@"\[", dictionary["DocumentHealthReviewTitle"], StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SetLanguageRaisesIndexerNotificationsForActiveBindings()
    {
        var localization = new LocalizationService(AppLanguage.English);
        var names = new List<string?>();
        localization.PropertyChanged += (_, e) => names.Add(e.PropertyName);

        localization.SetLanguage(AppLanguage.Russian);

        Assert.Contains(nameof(ILocalizationService.SelectedLanguage), names);
        Assert.Contains(nameof(ILocalizationService.EffectiveLanguage), names);
        Assert.Contains(nameof(ILocalizationService.Culture), names);
        Assert.Contains("Item", names);
        Assert.Contains("Item[]", names);
        Assert.Contains(string.Empty, names);
        Assert.Equal("Тихое место для чтения Markdown.", localization["WelcomeTagline"]);
    }

    private static IReadOnlyDictionary<string, string> GetDictionary(string fieldName)
    {
        var field = typeof(LocalizationService).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Static);
        if (field is null)
        {
            throw new InvalidOperationException($"Localization dictionary '{fieldName}' was not found.");
        }

        var value = field.GetValue(null);
        return Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(value);
    }
}
