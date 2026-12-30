namespace RolloutBay.Application.Appearance;

public sealed record PaletteColor(string Key, string Light, string Dark, SystemColorRole HighContrast);

/// <summary>The Windows contrast theme color that replaces a palette color.</summary>
public enum SystemColorRole
{
    Window,
    WindowText,
    Highlight,
    HighlightText,
    HotTrack
}

/// <summary>Every color of the interface. The tests check that text stays readable in both themes.</summary>
public static class ThemePalette
{
    public static IReadOnlyList<PaletteColor> Colors { get; } =
    [
        new("CanvasBrush", "#F3F3F3", "#202020", SystemColorRole.Window),
        new("NavHoverBrush", "#E9E9E9", "#2D2D2D", SystemColorRole.Window),
        new("NavSelectedBrush", "#DFE8FC", "#33405C", SystemColorRole.Window),
        new("CardSurfaceBrush", "#FFFFFF", "#2B2B2B", SystemColorRole.Window),
        new("SurfaceElevatedBrush", "#F7F7F7", "#323232", SystemColorRole.Window),
        new("InputSurfaceBrush", "#FFFFFF", "#1F1F1F", SystemColorRole.Window),
        new("SegmentedTrackBrush", "#E9E9E9", "#1A1A1A", SystemColorRole.Window),
        new("CardBorderBrush", "#DCDCDC", "#404040", SystemColorRole.WindowText),
        new("SubtleDividerBrush", "#E6E6E6", "#383838", SystemColorRole.WindowText),
        new("ControlBorderBrush", "#868686", "#9A9A9A", SystemColorRole.WindowText),
        new("TextPrimaryBrush", "#1B1B1B", "#FFFFFF", SystemColorRole.WindowText),
        new("TextSecondaryBrush", "#3D3D3D", "#DEDEDE", SystemColorRole.WindowText),
        new("TextMutedBrush", "#5C5C5C", "#C5C5C5", SystemColorRole.WindowText),
        new("AccentBlueBrush", "#2563EB", "#7DABFF", SystemColorRole.Highlight),
        new("AccentBlueHoverBrush", "#1D4ED8", "#94BAFF", SystemColorRole.Highlight),
        new("OnAccentBrush", "#FFFFFF", "#0B1B3A", SystemColorRole.HighlightText),
        new("AccentTextBrush", "#2563EB", "#7DABFF", SystemColorRole.HotTrack),
        new("BadgeBgBrush", "#E8F0FE", "#26344F", SystemColorRole.Window),
        new("BadgeTextBrush", "#1D4ED8", "#B4CEFF", SystemColorRole.WindowText),
        new("NeutralBadgeSurfaceBrush", "#EFEFEF", "#383838", SystemColorRole.Window),
        new("NeutralBadgeBorderBrush", "#D0D0D0", "#4F4F4F", SystemColorRole.WindowText),
        new("NeutralBadgeTextBrush", "#3D3D3D", "#DEDEDE", SystemColorRole.WindowText),
        new("SuccessGreenBrush", "#0F6B3C", "#6CCB8E", SystemColorRole.WindowText),
        new("SuccessSurfaceBrush", "#EAF6EE", "#1E3527", SystemColorRole.Window),
        new("SuccessBorderBrush", "#7DB795", "#3F7D57", SystemColorRole.WindowText),
        new("WarningAmberBrush", "#8A4B00", "#F5C16C", SystemColorRole.WindowText),
        new("WarningSurfaceBrush", "#FFF4E0", "#3A2D14", SystemColorRole.Window),
        new("WarningBorderBrush", "#D9A95B", "#8F6A2A", SystemColorRole.WindowText),
        new("WarningTextBrush", "#6B3A00", "#FBE3B5", SystemColorRole.WindowText),
        new("DangerRedBrush", "#B3261E", "#FF9C94", SystemColorRole.WindowText),
        new("DangerSurfaceBrush", "#FDECEA", "#442322", SystemColorRole.Window),
        new("DangerBorderBrush", "#D9827C", "#8F4A45", SystemColorRole.WindowText),
        new("DangerTextBrush", "#7A1A14", "#FFDAD6", SystemColorRole.WindowText),
        new("OnStatusBrush", "#FFFFFF", "#1B1B1B", SystemColorRole.Window),
    ];
}
