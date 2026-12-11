namespace EnhancedSnap.Core.Layouts;

/// <summary>Top drag bar tint: clear enough to see the live acrylic backdrop, opaque when it is not available.</summary>
public static class SnapBarAppearance
{
    public const float BackdropOpacity = 0.30f;

    public static byte TintAlpha(bool acrylic, bool dark) =>
        !acrylic ? (byte)255 : dark ? (byte)165 : (byte)140;
}
