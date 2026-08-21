using System.Diagnostics;
using System.Reflection;
using Xunit;

namespace MarkMello.Applicate.Tests;

// Guard for work-items/bugs/2026-08-02-modetoggle-marks-vanish-in-release.md.
//
// [Conditional("DEBUG")] deletes the CALLS, not the definition. A Release
// build therefore still contains the method and its string literals, so
// searching the shipped assembly for a mark's text returns a confident false
// positive while the mark is in fact never emitted. One lane already lost a
// direct measurement to that, so this guard pins the current set and makes a
// new member of it fail loudly at the moment the attribute is added.
//
// No Release build is needed: ConditionalAttribute lives in metadata on the
// definition, so it is visible to reflection in any configuration.
public sealed class ConditionalCompilationGuardTests
{
    // The assemblies this guard actually reads. Every src project except
    // MarkMello.Desktop -- the upstream single-file entry exe (assembly name
    // "MarkMello", one Program.cs) that no test project references and this
    // fork does not ship. It is NOT covered.
    private static readonly string[] CoveredAssemblies =
    [
        "MarkMello.Applicate",
        "MarkMello.Application",
        "MarkMello.Domain",
        "MarkMello.Infrastructure",
        "MarkMello.Presentation",
    ];

    // Pins the src layout the coverage claim above is based on, so a new
    // project cannot join the tree and be silently unscanned.
    private static readonly string[] KnownSrcProjects =
    [
        "MarkMello.Applicate.Desktop",
        "MarkMello.Application",
        "MarkMello.Desktop",
        "MarkMello.Domain",
        "MarkMello.Infrastructure",
        "MarkMello.Presentation",
    ];

    // Today's state, with the reason next to each entry. This list records
    // what is stripped; it does not endorse it. Adding an entry to silence a
    // failure without recording the consequence defeats the guard.
    private static readonly string[] Allowlist =
    [
        // Many call sites across MarkMello.Applicate.Desktop, stderr. Carried
        // the attribute since birth. Whether that is deliberate (hot path,
        // string interpolation) or vestigial scaffolding is unsettled and
        // belongs to the owner, not to a lane. (Snapshot 2026-08-21: 60 in
        // src/. A dated reading, not an anchor and not asserted -- this guard
        // pins the SET of conditional members, never one member's call count.)
        "MarkMello.Applicate.Desktop.Diagnostics.ApplicateTrace.ModeToggle(DEBUG)",
        // 1 call site, stdout. Release still fills the timing snapshot, but
        // the audit found no production consumer of that snapshot at all.
        "MarkMello.Infrastructure.Diagnostics.StopwatchStartupMetrics.WriteDebugLine(DEBUG)",
    ];

    private const BindingFlags AllDeclared = BindingFlags.Public | BindingFlags.NonPublic
        | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    [Fact]
    public void EveryConditionallyCompiledMethodIsOnTheAllowlist()
    {
        var srcProjects = Directory
            .GetDirectories(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src"))
            .Select(path => Path.GetFileName(path)!)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.True(
            KnownSrcProjects.SequenceEqual(srcProjects, StringComparer.Ordinal),
            $"src/ layout changed, so this guard's coverage claim is stale. It scans "
            + $"[{string.Join(", ", CoveredAssemblies)}] and nothing else. Found projects: "
            + $"[{string.Join(", ", srcProjects)}]. Add the new project's assembly to "
            + "CoveredAssemblies, or record here why it is deliberately unscanned.");

        var found = CoveredAssemblies
            .Select(Assembly.Load)
            .SelectMany(assembly => assembly.GetTypes())
            .SelectMany(type => type.GetMethods(AllDeclared))
            .SelectMany(method => method
                .GetCustomAttributes<ConditionalAttribute>(inherit: false)
                .Select(attribute => $"{method.DeclaringType!.FullName}.{method.Name}({attribute.ConditionString})"))
            .Order(StringComparer.Ordinal)
            .ToArray();

        var added = found.Except(Allowlist, StringComparer.Ordinal).ToArray();
        var removed = Allowlist.Except(found, StringComparer.Ordinal).ToArray();

        Assert.True(
            added.Length == 0 && removed.Length == 0,
            $"The set of conditionally-compiled methods drifted from the allowlist in "
            + $"[{string.Join(", ", CoveredAssemblies)}].\n\n"
            + $"NEWLY CONDITIONAL:\n  {string.Join("\n  ", added.DefaultIfEmpty("(none)"))}\n"
            + "Every call to these is DELETED BY THE COMPILER from any build that does not define the "
            + "symbol -- which is every Release build, and Release is what the measurement lanes build "
            + "and measure. The marks will not survive; the lanes will not see them. Worse, the method "
            + "and its string literals REMAIN in the Release binary, so grepping the shipped assembly "
            + "for a mark's text will confirm instrumentation that is never called. If this is intended, "
            + "add it to Allowlist WITH the reason. If the mark must reach a Release trace, put it on an "
            + "always-on emitter (ApplicateTrace.Diag / DiagMs) instead.\n\n"
            + $"NO LONGER CONDITIONAL:\n  {string.Join("\n  ", removed.DefaultIfEmpty("(none)"))}\n"
            + "These now survive Release. If that was the intent, delete the allowlist entry.\n\n"
            + "Background: work-items/bugs/2026-08-02-modetoggle-marks-vanish-in-release.md");
    }
}
