using MarkMello.Domain;

namespace MarkMello.Domain.Tests;

public sealed class MarkdownIndentedCodeTrackerTests
{
    [Theory]
    [MemberData(nameof(Cases))]
    public void ClassifiesTheAcceptedR45LineCorpus(string name, string[] lines, bool[] expected)
    {
        _ = name;
        var tracker = new MarkdownIndentedCodeTracker();

        var actual = lines.Select(tracker.IsInsideCodeBlock).ToArray();

        Assert.Equal(expected, actual);
    }

    public static IEnumerable<object[]> Cases()
    {
        yield return Case("R45-C1", ["    $$", "    E = mc^2", "    $$"], [true, true, true]);
        yield return Case("R45-C2", ["- foo", "", "      $$", "      E = mc^2", "      $$"], [false, false, true, true, true]);
        yield return Case("R45-C3", ["- item", "", "    $W_{ij}$"], [false, false, false]);
        yield return Case("R45-C4", ["- foo", "", "  $$", "  E = mc^2", "  $$"], [false, false, false, false, false]);
        yield return Case("R45-C5", ["123. item", "", "         code", "     - nested", "", "           nested code"], [false, false, true, false, false, true]);
        yield return Case("R45-C6", ["- item", "", "\t  code"], [false, false, true]);
        yield return Case("R45-C8", ["- item", "", "outside", "", "    code"], [false, false, false, false, true]);
        yield return Case("R45-C9-document", ["", "    - $x$", "    * $x$", "    1x. $x$", "    1234567890. $x$"], [false, true, true, true, true]);
        yield return Case("R45-C9-list", ["- item", "", "      - $x$", "      * $x$", "      1x. $x$", "      1234567890. $x$"], [false, false, true, true, true, true]);
        yield return Case("R45-C10", ["- parent", "", "  - child $x$", "", "        code", "  * sibling $x$", "  1. ordered $x$"], [false, false, false, false, true, false, false]);
        yield return Case("R45-C11", ["paragraph", "2. child $x$", "", "    $x$"], [false, false, false, true]);
        yield return Case("R45-C12-bullet", ["paragraph", "-", "", "    $x$"], [false, false, false, true]);
        yield return Case("R45-C12-ordered", ["paragraph", "2.", "", "    $x$"], [false, false, false, true]);
        yield return Case("R45-C13", ["paragraph", "- child $x$", "", "    $x$", "", "      $x$"], [false, false, false, false, false, true]);
        yield return Case("R45-C14", ["- item", "# heading", "", "    $x$"], [false, false, false, true]);
        yield return Case("R45-C15", ["    code", "", "    code"], [true, true, true]);
        yield return Case("R45-C16", ["paragraph", "1. item $x$", "", "      $x$", "", "       $x$"], [false, false, false, false, false, true]);
        yield return Case("R45-C17", ["paragraph", "ordinary lazy continuation", "2. lazy ordered $x$", "", "    $x$"], [false, false, false, false, true]);
        yield return Case("R45-C18", ["- item", "> quote", "", "outside", "", "    $x$"], [false, false, false, false, false, true]);
    }

    private static object[] Case(string name, string[] lines, bool[] expected) => [name, lines, expected];
}
