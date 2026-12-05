using System.Drawing.Drawing2D;

namespace CELMapViewer;

/// <summary>
/// Room layout with the Room tool: several rooms selected with Ctrl+click move together, moved rooms snap to the
/// edges of nearby rooms, and resizing a room carries the rooms that touch the moved edge along. Alt turns
/// snapping, pushing and the overlap check off (free placement, as before).
/// </summary>
public sealed partial class MapCanvas
{
    /// <summary>Rooms selected together with the Room tool (Ctrl+click). Usually empty or one room.</summary>
    public readonly HashSet<Room> RoomSet = new();
    public bool SnapRooms = true, PushRooms = true;
    public event Action<string>? Status;

    private List<Room> _moveGroup = new();
    private Point _moveDelta;
    private List<(Room Room, Point To)> _pushPlan = new();
    private string? _blocked;

    private int SnapThreshold => Math.Max(8, (int)(12 / Zoom));
    private bool FreeLayout => (ModifierKeys & Keys.Alt) != 0;

    /// <summary>Ctrl+click toggles a room in the set; a plain click starts dragging it (with the set when it is in it).</summary>
    private bool RoomSetClick(Room room)
    {
        if ((ModifierKeys & Keys.Control) != 0)
        {
            if (RoomSet.Count == 0 && Selected is { El: null } cur && cur.Room != room) RoomSet.Add(cur.Room);
            if (!RoomSet.Remove(room)) RoomSet.Add(room);
            Select(RoomSet.Count > 0 ? Selection.OfRoom(RoomSet.Contains(room) ? room : RoomSet.Last()) : null);
            Status?.Invoke(RoomSet.Count > 1 ? $"{RoomSet.Count} rooms selected; drag one to move them together." : "");
            return true;
        }
        if (!RoomSet.Contains(room)) { RoomSet.Clear(); RoomSet.Add(room); }
        _moveGroup = RoomSet.Count > 1 ? RoomSet.ToList() : new List<Room> { room };
        _moveDelta = Point.Empty;
        _blocked = null;
        return false;
    }

    private void UpdateRoomMove(PointF w)
    {
        int dx = MapModel.Snap8(w.X - _dragStartWorld.X), dy = MapModel.Snap8(w.Y - _dragStartWorld.Y);
        var group = _moveGroup.Select(r => r.Bounds).ToList();
        var union = group.Aggregate(Rectangle.Union);
        var others = Rooms.Where(r => !_moveGroup.Contains(r)).Select(r => r.Bounds).ToList();
        if (SnapRooms && !FreeLayout)
        {
            var moved = union; moved.Offset(dx, dy);
            var at = WorldLayout.SnapToEdges(moved, others, SnapThreshold);
            dx = MapModel.Snap8(at.X - union.X); dy = MapModel.Snap8(at.Y - union.Y);
        }
        _moveDelta = new Point(dx, dy);
        _roomPreview = union; _roomPreview.Offset(dx, dy);
        _blocked = null;
        if (!FreeLayout)
            foreach (var r in _moveGroup)
            {
                var nb = r.Bounds; nb.Offset(dx, dy);
                if (NewOverlap(r.Bounds, nb, _moveGroup) is { } hit) { _blocked = $"{r.Name} would overlap {hit.Name} (hold Alt to place it anyway)."; break; }
            }
    }

    private void UpdateRoomResize(Rectangle nb)
    {
        _roomPreview = nb;
        _pushPlan = new();
        _blocked = null;
        if (FreeLayout || _dragRoom == null) return;
        var plan = PushRooms ? PushPlan(Rooms, _dragRoom, nb) : new();
        var moving = plan.Select(p => p.Room).Append(_dragRoom).ToList();
        if (NewOverlap(_dragRoom.Bounds, nb, moving) is { } hit) { _blocked = $"{_dragRoom.Name} would overlap {hit.Name} (hold Alt to resize anyway)."; return; }
        foreach (var (r, to) in plan)
        {
            var moved = new Rectangle(to, r.Bounds.Size);
            string? hit2 = NewOverlap(r.Bounds, moved, moving)?.Name
                           ?? (moved.IntersectsWith(nb) && !r.Bounds.IntersectsWith(_dragRoom.Bounds) ? _dragRoom.Name : null);
            if (hit2 != null)
            {
                _blocked = $"Pushing {r.Name} would make it overlap {hit2} (hold Alt to resize without pushing).";
                return;
            }
        }
        _pushPlan = plan;
    }

    /// <summary>A room (not in <paramref name="moving"/>) that <paramref name="to"/> overlaps and <paramref name="from"/> did not.</summary>
    private Room? NewOverlap(Rectangle from, Rectangle to, ICollection<Room> moving) =>
        Rooms.FirstOrDefault(o => !moving.Contains(o) && o.Bounds.IntersectsWith(to) && !o.Bounds.IntersectsWith(from));

    private bool CommitRoomMove()
    {
        if (_blocked != null) { Status?.Invoke(_blocked); return false; }
        if (_moveDelta == Point.Empty) return false;
        BeforeEdit?.Invoke();
        foreach (var r in _moveGroup)
        {
            r.El.Set("x", r.X + _moveDelta.X);
            r.El.Set("y", r.Y + _moveDelta.Y);
        }
        Edited?.Invoke();
        RoomsChanged?.Invoke();
        return true;
    }

    private bool CommitRoomResize(Room room)
    {
        if (_blocked != null) { Status?.Invoke(_blocked); return false; }
        BeforeEdit?.Invoke();
        MapModel.ResizeRoom(room, _roomPreview);
        foreach (var (r, to) in _pushPlan) { r.El.Set("x", to.X); r.El.Set("y", to.Y); }
        if (_pushPlan.Count > 0) Status?.Invoke($"Moved {_pushPlan.Count} touching room(s) with the edge (hold Alt to resize without pushing).");
        Edited?.Invoke();
        RoomsChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// Rooms that move when <paramref name="room"/> is resized to <paramref name="nb"/>: everything touching a moved
    /// edge from outside, and whatever touches those further out in the same direction, shifts with the edge.
    /// </summary>
    public static List<(Room Room, Point To)> PushPlan(IReadOnlyList<Room> rooms, Room room, Rectangle nb)
    {
        var o = room.Bounds;
        var shift = new Dictionary<Room, Point>();
        void Push(int side, int d)
        {
            if (d == 0) return;
            var seen = new HashSet<Room> { room };
            var queue = new Queue<Rectangle>();
            queue.Enqueue(o);
            while (queue.Count > 0)
            {
                var a = queue.Dequeue();
                foreach (var r in rooms)
                {
                    if (seen.Contains(r) || !Flush(a, r.Bounds, side)) continue;
                    seen.Add(r);
                    queue.Enqueue(r.Bounds);
                    var s = shift.GetValueOrDefault(r);
                    shift[r] = side is 1 or 4 ? new Point(s.X + d, s.Y) : new Point(s.X, s.Y + d);
                }
            }
        }
        Push(1, nb.Left - o.Left);
        Push(4, nb.Right - o.Right);
        Push(2, nb.Top - o.Top);
        Push(8, nb.Bottom - o.Bottom);
        return shift.Where(kv => kv.Value != Point.Empty).Select(kv => (kv.Key, new Point(kv.Key.X + kv.Value.X, kv.Key.Y + kv.Value.Y))).ToList();

        static bool Flush(Rectangle a, Rectangle b, int side) => side switch
        {
            1 => b.Right == a.Left && b.Top < a.Bottom && b.Bottom > a.Top,
            4 => b.Left == a.Right && b.Top < a.Bottom && b.Bottom > a.Top,
            2 => b.Bottom == a.Top && b.Left < a.Right && b.Right > a.Left,
            _ => b.Top == a.Bottom && b.Left < a.Right && b.Right > a.Left,
        };
    }

    private void DrawLayoutPreview(Graphics g)
    {
        var ok = Color.FromArgb(120, 200, 255);
        var bad = Color.FromArgb(255, 110, 110);
        var col = _blocked != null ? bad : ok;
        using var b = new SolidBrush(Color.FromArgb(50, col));
        using var p = new Pen(Color.FromArgb(220, col), 2 / Zoom) { DashStyle = DashStyle.Dash };
        if (_drag == Drag.RoomMove)
            foreach (var r in _moveGroup)
            {
                var nb = r.Bounds; nb.Offset(_moveDelta);
                g.FillRectangle(b, nb);
                g.DrawRectangle(p, nb);
            }
        else
        {
            g.FillRectangle(b, _roomPreview);
            g.DrawRectangle(p, _roomPreview);
            using var pb = new SolidBrush(Color.FromArgb(35, col));
            using var pp = new Pen(Color.FromArgb(160, col), 1 / Zoom) { DashStyle = DashStyle.Dot };
            foreach (var (r, to) in _pushPlan)
            {
                var nb = new Rectangle(to, r.Bounds.Size);
                g.FillRectangle(pb, nb);
                g.DrawRectangle(pp, nb);
            }
        }
        // passages the dragged rooms will have
        if (_blocked == null && Zoom > 0.05f)
        {
            var moved = _drag == Drag.RoomMove
                ? _moveGroup.ToDictionary(r => r, r => { var nb = r.Bounds; nb.Offset(_moveDelta); return nb; })
                : _pushPlan.ToDictionary(x => x.Room, x => new Rectangle(x.To, x.Room.Bounds.Size));
            if (_drag == Drag.RoomResize && _dragRoom != null) moved[_dragRoom] = _roomPreview;
            using var gap = new Pen(Color.FromArgb(230, 255, 255, 255), 4 / Zoom);
            foreach (var (r, nb) in moved)
                foreach (var other in Rooms)
                {
                    if (other == r) continue;
                    var ob = moved.TryGetValue(other, out var m) ? m : other.Bounds;
                    if (WorldLayout.Contact(nb, ob) is { } c) g.DrawLine(gap, c.Gap.Left, c.Gap.Top, c.Gap.Right, c.Gap.Bottom);
                }
        }
    }

    private void DrawRoomSet(Graphics g)
    {
        if (RoomSet.Count < 2) return;
        using var p = new Pen(Themes.Current.RoomSelect, 2 / Zoom) { DashStyle = DashStyle.Dash };
        foreach (var r in RoomSet) g.DrawRectangle(p, r.Bounds);
    }

    /// <summary>Zooms to the rooms selected together, or the selected room.</summary>
    public void FrameSelection()
    {
        var rooms = RoomSet.Count > 1 ? RoomSet.ToList() : Selected?.Room is { } r ? new List<Room> { r } : new();
        if (rooms.Count == 0) { FitAll(); return; }
        var u = rooms.Select(x => x.Bounds).Aggregate(Rectangle.Union);
        u.Inflate(32, 32);
        FitRect(u);
    }
}
