using System.Globalization;
using EnhancedSnap.Core.Diagnostics;

namespace EnhancedSnap.Core.Settings;

/// <summary>The last restored Settings window width and height in effective pixels; no screen coordinates are stored.</summary>
public readonly record struct SettingsWindowSize(int Width, int Height)
{
    public const int MinimumWidth = 520;
    public const int MinimumHeight = 480;
    private const int MaximumDimension = 16384;
    public static SettingsWindowSize Default => new(1080, 780);

    public bool IsValid => Width is >= MinimumWidth and <= MaximumDimension &&
        Height is >= MinimumHeight and <= MaximumDimension;

    public static SettingsWindowSize FromPhysical(int width, int height, uint dpi) =>
        new((int)Math.Round(width * 96.0 / Math.Max(96u, dpi)),
            (int)Math.Round(height * 96.0 / Math.Max(96u, dpi)));

    public (int Width, int Height) FitForDisplay(uint dpi, int workWidth, int workHeight)
    {
        double scale = Math.Max(96u, dpi) / 96.0;
        // Preserve the size at a different DPI but never place the window outside the work area.
        return (Math.Min((int)Math.Round(Width * scale), Math.Max(1, workWidth - 48)),
            Math.Min((int)Math.Round(Height * scale), Math.Max(1, workHeight - 48)));
    }

    public static SettingsWindowSize Parse(string content)
    {
        string[] fields = content.Trim().Split(',');
        if (fields.Length == 2 &&
            int.TryParse(fields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int width) &&
            int.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int height))
        {
            var size = new SettingsWindowSize(width, height);
            if (size.IsValid)
            {
                return size;
            }
        }

        return Default;
    }

    private static string PathName => Path.Combine(AppInfo.DataDirectory, "settings-window-size.txt");

    public static SettingsWindowSize Load()
    {
        try
        {
            return File.Exists(PathName) ? Parse(File.ReadAllText(PathName)) : Default;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read settings window size: {ex.Message}");
            return Default;
        }
    }

    public bool Save()
    {
        if (!IsValid)
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(AppInfo.DataDirectory);
            string temp = PathName + ".tmp";
            File.WriteAllText(temp, FormattableString.Invariant($"{Width},{Height}"));
            File.Move(temp, PathName, overwrite: true);
            Log.Info($"Settings window size saved: {Width}x{Height} epx");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not save settings window size: {ex.Message}");
            return false;
        }
    }
}
