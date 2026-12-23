using Axiom.Core.ComputerUse.X11;

namespace Axiom.Core.ComputerUse.Wayland;

/// <summary>
/// Where the window in front is on GNOME, put together from two halves: programs say how large their windows are and which
/// one has the keyboard, GNOME Shell says where it draws windows, but not whose they are. The window in front is the
/// topmost drawn one of its size. A point counts as inside it only when nothing else can get the click: no other window or
/// part of the shell lies over it, and where the window may only have its see-through shadow, no window lies under it.
/// </summary>
internal sealed class FrontPlace
{
    // Shadows around a window belong to its picture but let clicks through. The largest known are about 60 wide.
    private const int Shadow = 64, BothShadows = 140;

    private readonly IReadOnlyList<AtSpi.StagePart> _stage;
    private readonly int _index;
    private readonly HashSet<int> _menus;

    private FrontPlace(DesktopWindow window, IReadOnlyList<AtSpi.StagePart> stage, int index, HashSet<int> menus)
        => (Window, _stage, _index, _menus) = (window, stage, index, menus);

    public DesktopWindow Window { get; }

    /// <summary>Whether no window at all is drawn above it.</summary>
    public bool OnTop => !_stage.Skip(_index + 1).Any(part => part.Kind == AtSpi.StageKind.Window);

    private static bool Same((int Width, int Height) size, Area area) => Math.Abs(size.Width - area.Width) <= 1 && Math.Abs(size.Height - area.Height) <= 1;

    // GTK 4 leaves the shadow out of the size it tells.
    private static bool WithShadow((int Width, int Height) size, Area area)
        => area.Width - size.Width is >= 0 and <= BothShadows && area.Height - size.Height is >= 0 and <= BothShadows;

    /// <summary>Whether the shell surely draws no window that could be this one. False when its size is not known.</summary>
    public static bool NotDrawn(AtSpi.TopLevel frame, IReadOnlyList<AtSpi.StagePart> stage)
        => frame.Size is { Width: > 0, Height: > 0 } size && !stage.Any(part => part.Kind == AtSpi.StageKind.Window && (Same(size, part.Area) || WithShadow(size, part.Area)));

    /// <param name="mine">The window in front as its program describes it.</param>
    /// <param name="stage">Bottom to top.</param>
    public static FrontPlace? Find(DesktopWindow front, AtSpi.TopLevel mine, IReadOnlyList<AtSpi.TopLevel> frames, IReadOnlyList<AtSpi.StagePart> stage)
    {
        if (mine.Size is not { Width: > 0, Height: > 0 } size)
            return null;
        List<int> windows = Enumerable.Range(0, stage.Count).Where(i => stage[i].Kind == AtSpi.StageKind.Window).Reverse().ToList();
        int index = windows.FindIndex(i => Same(size, stage[i].Area));
        if (index < 0)
        {
            // Near sizes are weaker evidence: then it has to be the only one.
            List<int> near = windows.Where(i => WithShadow(size, stage[i].Area)).ToList();
            if (near.Count != 1)
                return null;
            index = windows.IndexOf(near[0]);
        }
        // What lies over it can only be its own menus, which programs with GTK 3 or Qt name as windows of their own.
        List<(int Width, int Height)> own = frames.Where(frame => frame.ProcessId == mine.ProcessId && frame.Id != mine.Id && frame.Showing).Select(frame => frame.Size).ToList();
        var menus = windows.Take(index).Where(i => own.Count(menu => Same(menu, stage[i].Area)) == 1 && windows.Count(other => Same((stage[i].Area.Width, stage[i].Area.Height), stage[other].Area)) == 1).ToHashSet();
        return new FrontPlace(front, stage, windows[index], menus);
    }

    public bool Has(int x, int y)
    {
        for (int i = _stage.Count - 1; i > _index; i--)
        {
            if (!_stage[i].Area.Contains(x, y))
                continue;
            if (!_menus.Contains(i))
                return false;
            if (!AtRim(_stage[i].Area, x, y))
                return true;
        }
        Area area = _stage[_index].Area;
        if (!area.Contains(x, y))
            return false;
        // At the rim the click may go through the shadow to what lies below. The desktop background is harmless.
        return !AtRim(area, x, y) || !_stage.Take(_index).Any(part => part.Kind != AtSpi.StageKind.Background && part.Area.Contains(x, y));
    }

    // An edge at the end of the screen or at the shell's bar has no shadow: the window is maximised or tiled there.
    private bool AtRim(Area area, int x, int y)
    {
        List<Area> screens = _stage.Where(part => part.Kind == AtSpi.StageKind.Background).Select(part => part.Area).ToList();
        List<Area> bars = _stage.Where(part => part.Kind == AtSpi.StageKind.Shell).Select(part => part.Area).ToList();
        bool left = screens.Any(s => s.X == area.X) || bars.Any(b => b.X + b.Width == area.X), top = screens.Any(s => s.Y == area.Y) || bars.Any(b => b.Y + b.Height == area.Y);
        int right = area.X + area.Width, bottom = area.Y + area.Height;
        bool atRight = screens.Any(s => s.X + s.Width == right) || bars.Any(b => b.X == right), atBottom = screens.Any(s => s.Y + s.Height == bottom) || bars.Any(b => b.Y == bottom);
        return !left && x < area.X + Shadow || !top && y < area.Y + Shadow || !atRight && x >= right - Shadow || !atBottom && y >= bottom - Shadow;
    }
}
