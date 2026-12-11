namespace EnhancedSnap.Core.Geometry;

// During an asynchronous move-start notification, position may already differ from the snapped frame.
// A known group member is still ours; for an ungrouped record require matching dimensions to avoid
// restoring an unrelated stale record when another tool resized the window.
public static class UnsnapGeometry
{
    public static bool CanRestore(RectI current, RectI snapped, bool belongsToGroup, int tolerance = 12) =>
        !current.IsEmpty && !snapped.IsEmpty && (belongsToGroup ||
            (Math.Abs(current.Width - snapped.Width) <= tolerance &&
             Math.Abs(current.Height - snapped.Height) <= tolerance));

    /// <summary>Use the mouse-down's exact Y offset, even when the move-start event arrives late.</summary>
    public static PointI PreserveVerticalGrab(RectI moveStartFrame, PointI moveStartCursor, RectI pressFrame, PointI pressPoint)
        => new(moveStartCursor.X, moveStartFrame.Top + Math.Clamp(pressPoint.Y - pressFrame.Top, 0, Math.Max(0, pressFrame.Height - 1)));

    /// <summary>
    /// Preserve the grab distance from the nearer title-bar edge, not a percentage of the
    /// snapped width. When the original grab lies in the middle of an area that disappears
    /// on shrink, fall back to the restored center. Keep the vertical pixel offset as well.
    /// </summary>
    public static RectI FrameUnderCursor(RectI snapped, PointI grabbed, PointI cursor, int width, int height)
    {
        int horizontalOffset = Math.Max(0, width / 2);
        if (snapped.Width > 0 && width > 0)
        {
            int fromLeft = Math.Clamp(grabbed.X - snapped.Left, 0, snapped.Width - 1);
            int fromRight = snapped.Width - 1 - fromLeft;
            int half = (width - 1) / 2;
            horizontalOffset = fromLeft <= fromRight
                ? Math.Min(fromLeft, half)
                : width - 1 - Math.Min(fromRight, half);
        }

        int verticalOffset = Math.Clamp(grabbed.Y - snapped.Top, 0, Math.Max(0, height - 1));
        return RectI.FromSize(cursor.X - horizontalOffset, cursor.Y - verticalOffset, width, height);
    }
}
