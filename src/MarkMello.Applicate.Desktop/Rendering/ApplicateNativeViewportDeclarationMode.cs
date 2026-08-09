namespace MarkMello.Applicate.Desktop.Rendering;

/// <summary>
/// Opt-out gate for the declared target viewport geometry (decision
/// <c>work-items/decisions/2026-08-10-webview2-native-geometry-ownership.md</c>,
/// component C2).
///
/// <para>With the gate ENABLED the host declares the geometry the WebView slot
/// will be revealed at and carries it to Chromium for the whole document build,
/// so the build geometry equals the reveal geometry. With it DISABLED the host
/// falls back to the shipped behaviour exactly: nothing sizes the native tree
/// until <c>SetNativeWebViewVisibility(true)</c> at commit, and the first
/// presented frame is the stale 1024x768 warm-up surface
/// (<c>work-items/bugs/2026-08-09-startup-presents-a-stale-composited-frame.md</c>).</para>
///
/// <para>Default: ENABLED. The opt-out exists because the declaration writes
/// native window geometry through <c>SetWindowPos</c> over Chromium's internal
/// window tree, which Microsoft documents as changeable. It is also the
/// injection point the phase's verification requires: with
/// <c>MARKMELLO_NATIVE_VIEWPORT_DECLARATION=0</c> (or <c>false</c>/<c>no</c>/
/// <c>off</c>) the declaration never arrives, and the reveal must still
/// happen.</para>
///
/// <para>Parsed once, mirroring the directly testable precedent in
/// <see cref="ApplicateRendererShellMode"/> and
/// <see cref="ApplicateModeTogglePriorityBoostMode"/>.</para>
/// </summary>
public static class ApplicateNativeViewportDeclarationMode
{
    public const string EnvironmentVariableName = "MARKMELLO_NATIVE_VIEWPORT_DECLARATION";

    private static readonly Lazy<bool> _isEnabled = new(ReadCurrent);

    public static bool IsEnabled => _isEnabled.Value;

    internal static bool ReadCurrent()
        => ReadFromEnvironment(Environment.GetEnvironmentVariable(EnvironmentVariableName));

    internal static bool ReadFromEnvironment(string? envValue)
    {
        // Default: TRUE. Only the four explicit false forms disable; unknown
        // non-empty values stay enabled.
        if (string.IsNullOrWhiteSpace(envValue))
        {
            return true;
        }

        return envValue.Trim().ToLowerInvariant() switch
        {
            "0" or "false" or "no" or "off" => false,
            _ => true,
        };
    }
}
