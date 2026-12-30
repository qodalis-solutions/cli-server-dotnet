namespace Qodalis.Server.Plugin.Site;

/// <summary>The limits of a theme package (the engine's <c>PACKAGE_LIMITS</c>).</summary>
public static partial class SiteThemePackage
{
    public const int PackedBytes = 20 * 1024 * 1024;
    public const int UnpackedBytes = 40 * 1024 * 1024;
    public const int MaxFiles = 400;
    public const int FileBytes = 5 * 1024 * 1024;
    public const int TextFileBytes = 512 * 1024;
    public const int MaxCss = 8;
    public const int MaxJs = 8;
    public const int MaxScreenshots = 9;
    public const int PathLength = 160;
}
