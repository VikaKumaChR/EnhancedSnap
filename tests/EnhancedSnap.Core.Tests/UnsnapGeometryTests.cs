using EnhancedSnap.Core.Geometry;

namespace EnhancedSnap.Core.Tests;

public class UnsnapGeometryTests
{
    [Fact]
    public void A_delivered_move_start_can_be_translated_without_losing_the_saved_size()
    {
        var snapped = RectI.FromSize(0, 0, 960, 720);
        var moved = snapped.Offset(30, 22);
        Assert.False(moved.NearlyEquals(snapped, 2));
        Assert.True(UnsnapGeometry.CanRestore(moved, snapped, false));
    }

    [Fact]
    public void A_stale_ungrouped_record_does_not_restore_an_unrelated_resized_window()
    {
        var snapped = RectI.FromSize(0, 0, 960, 720);
        var resized = RectI.FromSize(40, 20, 1200, 800);
        Assert.False(UnsnapGeometry.CanRestore(resized, snapped, false));
        Assert.True(UnsnapGeometry.CanRestore(resized, snapped, true));
        Assert.False(UnsnapGeometry.CanRestore(default, snapped, true));
    }

    [Fact]
    public void Continue_dragging_keeps_the_original_mouse_anchor()
    {
        var snapped = RectI.FromSize(100, 100, 1000, 800);
        var grabbed = new PointI(350, 115);
        var cursor = new PointI(700, 500);
        var restored = UnsnapGeometry.FrameUnderCursor(snapped, grabbed, cursor, 600, 400);
        Assert.Equal(RectI.FromSize(450, 485, 600, 400), restored);
        Assert.Equal(600, restored.Width);
        Assert.Equal(400, restored.Height);
    }

    [Fact]
    public void Right_side_grab_preserves_distance_from_right_edge()
    {
        var snapped = RectI.FromSize(100, 100, 1000, 800);
        var grabbed = new PointI(955, 116); // 144 physical pixels from the rightmost pixel
        var cursor = new PointI(700, 500);
        var restored = UnsnapGeometry.FrameUnderCursor(snapped, grabbed, cursor, 600, 400);
        Assert.Equal(144, restored.Right - 1 - cursor.X);
        Assert.Equal(16, cursor.Y - restored.Top);
    }

    [Theory]
    [InlineData(350, 600, 250)] // left anchor, shrinking
    [InlineData(955, 600, 455)] // right anchor, shrinking
    [InlineData(600, 600, 300)] // center region, shrinking
    [InlineData(350, 1400, 250)] // left anchor, growing
    [InlineData(955, 1400, 1255)] // right anchor, growing
    public void Keeps_the_nearest_edge_or_centers_a_disappearing_middle(int grabX, int width, int offset)
    {
        var snapped = RectI.FromSize(100, 100, 1000, 800);
        var cursor = new PointI(-120, 50); // a monitor left of the primary monitor
        var restored = UnsnapGeometry.FrameUnderCursor(snapped, new PointI(grabX, 117), cursor, width, 400);
        Assert.Equal(offset, cursor.X - restored.Left);
        Assert.Equal(17, cursor.Y - restored.Top);
        Assert.True(restored.Contains(cursor));
    }

    [Fact]
    public void Subsequent_motion_translates_the_restored_frame_without_reanchoring()
    {
        var snapped = RectI.FromSize(100, 100, 1000, 800);
        var grabbed = new PointI(955, 116);
        var first = UnsnapGeometry.FrameUnderCursor(snapped, grabbed, new PointI(700, 500), 600, 400);
        var again = UnsnapGeometry.FrameUnderCursor(snapped, grabbed, new PointI(730, 527), 600, 400);
        Assert.Equal(first.Offset(30, 27), again);
    }
    [Fact]
    public void Delayed_move_start_uses_actual_button_down_y_not_later_pointer_position()
    {
        var pressed = RectI.FromSize(100, 100, 1000, 800);
        var point = new PointI(350, 112); // exact 12px title-bar grip
        var moveFrame = pressed.Offset(30, 5);
        var deliveredCursor = new PointI(380, 143); // asynchronous callback saw 38px
        var anchor = UnsnapGeometry.PreserveVerticalGrab(moveFrame, deliveredCursor, pressed, point);
        Assert.Equal(12, anchor.Y - moveFrame.Top);
        Assert.Equal(deliveredCursor.X, anchor.X);
        var restored = UnsnapGeometry.FrameUnderCursor(moveFrame, anchor, new PointI(700, 500), 600, 400);
        Assert.Equal(488, restored.Top);
    }
}
