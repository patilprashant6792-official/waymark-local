namespace Waymark.Host.Components.Theme;

/// <summary>
/// The single source of colour and type for the whole product. WaymarkTheme feeds these to MudBlazor (which turns them
/// into --mud-palette-* variables), theme.css gives them --wm-* names, and the pairing pages build their inline CSS from
/// them. Change a value here and every surface follows.
/// </summary>
public static class DesignSystem
{
    /// <summary>The sans stack. Inter is used when installed; Segoe UI Variable is the native Windows fallback, system-ui and -apple-system the macOS one.</summary>
    public static readonly string[] SansFamily = ["Inter", "Segoe UI Variable Text", "Segoe UI", "system-ui", "-apple-system", "sans-serif"];

    public const string MonoFamily = "\"Cascadia Mono\", ui-monospace, \"SF Mono\", Menlo, Consolas, monospace";

    /// <summary>The dark palette is the product default.</summary>
    public static class Dark
    {
        public const string Background = "#0D0D0D";
        public const string Surface = "#141414";
        public const string SurfaceRaised = "#1A1A1A";
        public const string Line = "#262626";
        // 3:1 against the background, so form fields keep a visible boundary.
        public const string LineInput = "#666666";
        public const string Text = "#ECECEC";
        public const string TextMuted = "#A3A3A3";
        // 4.5:1 on the background: hints stay readable.
        public const string TextHint = "#8A8A8A";
        public const string Primary = "#ECECEC";
        public const string PrimaryText = "#0D0D0D";
        public const string Ok = "#4ADE80";
        public const string Warn = "#FBBF24";
        public const string Error = "#F87171";
        public const string Info = "#7AA7FF";
        // Secret detection and redaction only: not a warning (amber) and not an error, so a hidden secret never reads as a failure.
        public const string Shield = "#C084FC";

        // Tool families (ToolGroup), for the mark at the start of a Home line and on the Tools page: identity only, never a state. Five hues
        // picked for the dark surface so every pair stays apart for normal vision (OKLab ΔE >= 19.6) and colour-blind vision (>= 10.4), each
        // at least 4.3:1 on the surface; the icon shape and the tool name carry the family too. The way in uses TextHint. Agents (pale lime) was
        // added later and checked against the five (CAM02-UCS ΔE 25 normal, 15.6 colour-blind, 13.6:1 on the surface). Connectors (violet) came
        // last, checked against all six (OKLab ΔE 21.8 normal, 10.1 colour-blind, 5.7:1): pinks look right but fall together with Memory or Code.
        public const string GroupCode = "#4284C5";
        public const string GroupMemory = "#D9ABFB";
        public const string GroupFiles = "#DB9D4F";
        public const string GroupPackages = "#39C3AE";
        public const string GroupCommands = "#B95F7D";
        public const string GroupAgents = "#C8E68C";
        public const string GroupConnectors = "#EB33FF";

        // The owner's own agents on the Team page, beside Waymark's (GroupAgents) and an app's (GroupConnectors). No tool family: a round mark goes with
        // it, so the three never differ by colour alone. 9.8:1 on the surface.
        public const string OwnAgents = "#6CC7F5";
    }

    public static class Light
    {
        public const string Background = "#F7F7F8";
        public const string Surface = "#FFFFFF";
        public const string SurfaceRaised = "#F0F0F1";
        public const string Line = "#E4E4E7";
        public const string LineInput = "#80808A";
        public const string Text = "#0D0D0D";
        public const string TextMuted = "#52525B";
        public const string TextHint = "#6B6B75";
        public const string Primary = "#0D0D0D";
        public const string PrimaryText = "#FFFFFF";
        public const string Ok = "#15803D";
        public const string Warn = "#B45309";
        public const string Error = "#B91C1C";
        public const string Info = "#1D4ED8";
        public const string Shield = "#7E22CE";

        // The same families stepped for the light surface: normal ΔE >= 19.1, colour-blind >= 10.1, each at least 3.4:1 on white. Agents (olive)
        // was added later and checked against the five and the hint grey: normal ΔE 31, colour-blind 17.6, 9.9:1 on white. Connectors (deep
        // violet) came last, checked against all of them: OKLab ΔE 19.0 normal, 10.7 colour-blind, 14.9:1.
        public const string GroupCode = "#085491";
        public const string GroupMemory = "#8C76C6";
        public const string GroupFiles = "#B7752B";
        public const string GroupPackages = "#109D7B";
        public const string GroupCommands = "#853050";
        public const string GroupAgents = "#3C4800";
        public const string GroupConnectors = "#3D006B";

        // The owner's own agents, stepped for the light surface: 6.4:1 on white.
        public const string OwnAgents = "#00658F";
    }
}
