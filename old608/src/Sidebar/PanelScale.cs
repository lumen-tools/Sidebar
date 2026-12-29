namespace Sidebar;

/// <summary>How large the panel is drawn: 1 is its design size, 440 pixels wide.</summary>
internal static class PanelScale
{
    public const double DesignWidth = 440;
    private const double DesignHeight = 1080;

    // Below this many pixels per inch text is large enough at 100 %. Handhelds have 210 to 320.
    private const double ReadableDensity = 180;

    /// <summary>
    /// The largest of three: Windows' own scaling, the share of the screen it has at 1080p (keeps 1440p and 4K as large as
    /// they were), and what a small, dense screen needs to be read (720p, 800p, 1080p and 1200p handhelds, whatever Windows
    /// is set to). What no longer fits is scrolled.
    /// </summary>
    /// <param name="density">Pixels per inch as the screen reports them; 0 if it does not.</param>
    public static double For(int screenWidth, int screenHeight, double windows, double density)
    {
        // Some televisions and projectors report nonsense.
        var readable = Readable(density);
        var size = Math.Max(Math.Max(windows, screenHeight / DesignHeight), readable);
        // At most half the screen's width, and always room for a few rows.
        var most = Math.Min(screenWidth * 0.5 / DesignWidth, screenHeight / 480.0);
        return Math.Max(Math.Min(size, most), 0.5);
    }

    private static double Readable(double density) => density is > 60 and < 500 ? Math.Min(density / ReadableDensity, 2) : 0;

    /// <summary>
    /// How large Live Meter is drawn: 1 at 1080p and the same share of every larger screen, more on a small, dense one.
    /// Windows' scaling does not count (everyone sets it as they like). The same rule as in Live Meter itself (screenScale).
    /// </summary>
    public static double ForMeter(int screenWidth, int screenHeight, double density) =>
        Math.Clamp(Math.Max(Math.Min(screenWidth, screenHeight) / DesignHeight, Readable(density)), 1, 4);
}
