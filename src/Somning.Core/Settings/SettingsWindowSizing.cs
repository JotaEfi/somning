namespace Somning.Core.Settings;

public readonly record struct SettingsWindowSizeDecision(double Width, double? Height, bool UseManualSize);

public static class SettingsWindowSizing
{
    public const double MinWidth = 400;
    public const double MinHeight = 380;
    public const double DefaultWidth = 456;
    public const double CompactScreenHeightThreshold = 860;
    public const double WorkAreaMargin = 16;
    public const double CompactHeightRatio = 0.78;
    public const double CompactMaxHeight = 640;
    public const double CompactWidthRatio = 0.90;

    public static SettingsWindowSizeDecision ComputeInitialSize(
        double? savedWidth,
        double? savedHeight,
        double workWidth,
        double workHeight)
    {
        if (!double.IsFinite(workWidth) || workWidth <= 0)
            workWidth = 1920;
        if (!double.IsFinite(workHeight) || workHeight <= 0)
            workHeight = 1040;

        var maxW = Math.Max(MinWidth, workWidth - WorkAreaMargin);
        var maxH = Math.Max(MinHeight, workHeight - WorkAreaMargin);

        if (savedWidth is { } sw && savedHeight is { } sh
            && double.IsFinite(sw) && double.IsFinite(sh)
            && sw > 0 && sh > 0)
        {
            return new SettingsWindowSizeDecision(
                Math.Clamp(Math.Round(sw), MinWidth, maxW),
                Math.Clamp(Math.Round(sh), MinHeight, maxH),
                UseManualSize: true);
        }

        if (workHeight < CompactScreenHeightThreshold)
        {
            var w = Math.Clamp(Math.Min(DefaultWidth, Math.Round(workWidth * CompactWidthRatio)), MinWidth, maxW);
            var h = Math.Clamp(Math.Round(workHeight * CompactHeightRatio), MinHeight, Math.Min(maxH, CompactMaxHeight));
            return new SettingsWindowSizeDecision(w, h, UseManualSize: true);
        }

        return new SettingsWindowSizeDecision(
            Math.Clamp(DefaultWidth, MinWidth, maxW),
            null,
            UseManualSize: false);
    }
}
