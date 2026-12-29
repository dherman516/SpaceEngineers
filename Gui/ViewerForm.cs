// SE2SaveEditor.Gui - 3D move-preview window (issue #32).
//
// Native C# replacement for grid-viewer.html: info panel on the left, 3D canvas on
// the right, orbit/pan/zoom mouse controls mirroring the old page's conventions
// (left-drag orbits, right-drag or shift-drag pans, wheel zooms). Read-only -
// nothing in this window writes to a save.
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using SE2SaveEditor.Core;

namespace SE2SaveEditor.Gui;

internal sealed class ViewerForm : Form
{
    private readonly ViewerScene _scene;
    private readonly ViewerCamera _cam = new();
    private readonly ViewerToggles _toggles = new();
    private readonly bool _hasGhost;

    private Label _lblHud;
    private Label _lblStatus;
    private CanvasPanel _canvas;

    private bool _dragging, _panMode;
    private Point _lastMouse;

    public ViewerForm(GridGeometryBundle geo, WorldPos? ghostWorld, string statusText,
        IReadOnlyList<GridBoxRow> otherBoxes = null)
    {
        // Baked block models (issue #33): resolve each block definition to a mesh when the
        // game content cache is available; otherwise Build falls back to plain boxes.
        BlockModelLibrary models = null;
        try
        {
            var lib = new BlockModelLibrary();
            if (lib.Available) models = lib;
        }
        catch { models = null; }
        _scene = ViewerScene.Build(geo, ghostWorld, models);
        _hasGhost = ghostWorld.HasValue;

        // Collision boxes (issue #34): the ghost's OBB against every other grid's
        // OBB (position + orientation + extent box). Overlapping boxes are drawn
        // in warning red and the status line says so; the CLI move refuses them.
        var hits = new List<string>();
        int uncheckedNearby = 0;
        OBB? ghostObb = null;
        if (_hasGhost && _scene.HasBox)
            ghostObb = OBB.FromLocalBox(ghostWorld.Value,
                _scene.LoX, _scene.LoY, _scene.LoZ, _scene.HiX, _scene.HiY, _scene.HiZ,
                geo.Qx, geo.Qy, geo.Qz, geo.Qw);
        foreach (var r in otherBoxes ?? Array.Empty<GridBoxRow>())
        {
            if (!r.HasBox || !r.HasPosition) { uncheckedNearby++; continue; }
            var obb = OBB.FromLocalBox(r.Position,
                r.LoX, r.LoY, r.LoZ, r.HiX, r.HiY, r.HiZ, r.Qx, r.Qy, r.Qz, r.Qw);
            var box = new ViewerOtherBox { Name = r.Name, Index = r.Index };
            for (int k = 0; k < 8; k++)
            {
                double lx = (k & 1) == 0 ? r.LoX : r.HiX;
                double ly = (k & 2) == 0 ? r.LoY : r.HiY;
                double lz = (k & 4) == 0 ? r.LoZ : r.HiZ;
                SaveEngine.RotateByQuat(lx, ly, lz, r.Qx, r.Qy, r.Qz, r.Qw, out double rx, out double ry, out double rz);
                box.Corners[k * 3] = rx + r.Position.X - _scene.PlayerWorld.X;
                box.Corners[k * 3 + 1] = ry + r.Position.Y - _scene.PlayerWorld.Y;
                box.Corners[k * 3 + 2] = rz + r.Position.Z - _scene.PlayerWorld.Z;
            }
            foreach (var pair in ViewerScene.BoxEdgePairs)
                box.Edges.Add(new[]
                {
                    box.Corners[pair[0] * 3], box.Corners[pair[0] * 3 + 1], box.Corners[pair[0] * 3 + 2],
                    box.Corners[pair[1] * 3], box.Corners[pair[1] * 3 + 1], box.Corners[pair[1] * 3 + 2],
                });
            box.OverlapsGhost = ghostObb.HasValue && ghostObb.Value.Overlaps(obb);
            if (box.OverlapsGhost) hits.Add($"'{r.Name}' (#{r.Index})");
            _scene.OtherBoxes.Add(box);
        }
        _scene.GhostColliding = hits.Count > 0;

        string status = statusText ?? "";
        if (hits.Count > 0)
            status += Environment.NewLine + $"⚠ PREVIEW OVERLAPS {FmtHits(hits)} - this move would collide. " +
                      "The CLI move refuses it; --near-player skips the slot.";
        else if (ghostObb.HasValue && otherBoxes != null && otherBoxes.Count > 0)
            status += Environment.NewLine + $"✓ Preview is clear of {otherBoxes.Count} nearby grid box(es).";
        if (uncheckedNearby > 0)
            status += Environment.NewLine +
                      $"({uncheckedNearby} nearby grid(s) lack a readable box/position - not collision-checked.)";

        Text = $"Move preview - grid '{geo.GridName}' (#{geo.GridIndex})";
        Width = 1280;
        Height = 820;
        MinimumSize = new Size(980, 620);
        StartPosition = FormStartPosition.CenterParent;
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };

        // Root layout: TableLayoutPanel with explicit cells (no docking-order guessing).
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3 };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 330));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 88));

        // HUD line (same wording as the page).
        _lblHud = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(10, 0, 0, 0),
            Text = $"grid '{geo.GridName}' #{geo.GridIndex}  ·  {geo.Blocks.Count} blocks  ·  " +
                   $"player↔grid {ViewerRenderer.FmtDist(_scene.PlayerGridDist)}  ·  " +
                   (_hasGhost ? "preview active" : "no preview") +
                   (_scene.GhostColliding ? "  ·  ⚠ COLLIDES" : ""),
        };
        root.Controls.Add(_lblHud, 0, 0);
        root.SetColumnSpan(_lblHud, 2);

        // Status (boot message / preview details), bottom.
        _lblStatus = new Label
        {
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.FixedSingle,
            TextAlign = ContentAlignment.TopLeft,
            Padding = new Padding(8, 4, 0, 0),
            Text = status,
        };
        if (_scene.GhostColliding) _lblStatus.ForeColor = Color.FromArgb(248, 90, 90);
        root.Controls.Add(_lblStatus, 0, 2);
        root.SetColumnSpan(_lblStatus, 2);

        // Left column: info rows, toggles, buttons.
        var left = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(10, 8, 6, 8) };
        left.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 3; i++) left.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var info = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
        info.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92));
        info.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddInfoRow(info, "Name", geo.GridName);
        AddInfoRow(info, "Index", "#" + geo.GridIndex);
        AddInfoRow(info, "Owner", geo.Owner + (geo.IsPlayer ? " (player)" : ""));
        AddInfoRow(info, "Blocks", geo.Blocks.Count + (geo.UnknownSizeCount > 0 ? $" ({geo.UnknownSizeCount} unknown size)" : ""));
        AddInfoRow(info, "Position", FmtVec3(geo.Position.X, geo.Position.Y, geo.Position.Z));
        AddInfoRow(info, "Orientation", geo.HasOrientation
            ? $"({F3(geo.Qx)}, {F3(geo.Qy)}, {F3(geo.Qz)}, {F3(geo.Qw)})"
            : "none");
        if (_scene.OtherBoxes.Count > 0)
            AddInfoRow(info, "Nearby grids", $"{_scene.OtherBoxes.Count} shown, {hits.Count} overlapping");
        if (_scene.HasBox)
        {
            AddInfoRow(info, "Local box",
                $"({F(_scene.LoX)}, {F(_scene.LoY)}, {F(_scene.LoZ)}) .. ({F(_scene.HiX)}, {F(_scene.HiY)}, {F(_scene.HiZ)})");
            AddInfoRow(info, "World box",
                $"({F(_scene.WorldMinX)}, {F(_scene.WorldMinY)}, {F(_scene.WorldMinZ)}) .. ({F(_scene.WorldMaxX)}, {F(_scene.WorldMaxY)}, {F(_scene.WorldMaxZ)})");
            AddInfoRow(info, "World extent",
                $"({F(_scene.WorldMaxX - _scene.WorldMinX)}, {F(_scene.WorldMaxY - _scene.WorldMinY)}, {F(_scene.WorldMaxZ - _scene.WorldMinZ)})");
        }
        AddInfoRow(info, "Player", _scene.HasPlayer
            ? FmtVec3(_scene.PlayerWorld.X, _scene.PlayerWorld.Y, _scene.PlayerWorld.Z)
            : "not found - treated as origin");
        left.Controls.Add(info, 0, 0);

        var toggles = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0, 0, 0, 8) };
        var chkGrid = new CheckBox { Text = "Show grid", Checked = true, AutoSize = true };
        var chkModels = new CheckBox
        {
            Text = "Show block models (issue #33)",
            Checked = true,
            Enabled = _scene.MeshBlocks.Count > 0,
            AutoSize = true,
        };
        var chkGhost = new CheckBox { Text = "Show preview (ghost)", Checked = _hasGhost, Enabled = _hasGhost, AutoSize = true };
        var chkPlayer = new CheckBox { Text = "Show player marker", Checked = true, AutoSize = true };
        var chkLink = new CheckBox { Text = "Show player-grid link", Checked = true, AutoSize = true };
        var chkNearby = new CheckBox
        {
            Text = "Show nearby grids (collision boxes)",
            Checked = _scene.OtherBoxes.Count > 0,
            Enabled = _scene.OtherBoxes.Count > 0,
            AutoSize = true,
        };
        chkGrid.CheckedChanged += (_, _) => { _toggles.ShowGrid = chkGrid.Checked; _canvas?.Invalidate(); };
        chkModels.CheckedChanged += (_, _) => { _toggles.ShowBlockModels = chkModels.Checked; _canvas?.Invalidate(); };
        chkGhost.CheckedChanged += (_, _) => { _toggles.ShowGhost = chkGhost.Checked; _canvas?.Invalidate(); };
        chkPlayer.CheckedChanged += (_, _) => { _toggles.ShowPlayer = chkPlayer.Checked; _canvas?.Invalidate(); };
        chkLink.CheckedChanged += (_, _) => { _toggles.ShowLink = chkLink.Checked; _canvas?.Invalidate(); };
        chkNearby.CheckedChanged += (_, _) => { _toggles.ShowNearbyGrids = chkNearby.Checked; _canvas?.Invalidate(); };
        toggles.Controls.Add(chkGrid);
        toggles.Controls.Add(chkModels);
        toggles.Controls.Add(chkGhost);
        toggles.Controls.Add(chkPlayer);
        toggles.Controls.Add(chkLink);
        toggles.Controls.Add(chkNearby);
        left.Controls.Add(toggles, 0, 1);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        var btnFrameGrid = new Button { Text = "Frame grid", AutoSize = true };
        var btnFramePlayer = new Button { Text = "Frame player", AutoSize = true };
        var btnFramePreview = new Button { Text = "Frame preview", AutoSize = true, Enabled = _hasGhost };
        var btnReset = new Button { Text = "Reset view", AutoSize = true };
        var btnClose = new Button { Text = "Close", AutoSize = true };
        btnFrameGrid.Click += (_, _) => FrameOn(_scene.GridCenterScene, _scene.GridSpan);
        btnFramePlayer.Click += (_, _) => FrameOn(new WorldPos(0, 0, 0), 40);
        btnFramePreview.Click += (_, _) => { if (_scene.GhostWorld.HasValue) FrameOn(GhostScene(), _scene.GridSpan); };
        btnReset.Click += (_, _) => { _cam.Yaw = 0.7; _cam.Pitch = 0.5; FrameOn(_scene.GridCenterScene, _scene.GridSpan); };
        btnClose.Click += (_, _) => Close();
        buttons.Controls.Add(btnFrameGrid);
        buttons.Controls.Add(btnFramePlayer);
        buttons.Controls.Add(btnFramePreview);
        buttons.Controls.Add(btnReset);
        buttons.Controls.Add(btnClose);
        left.Controls.Add(buttons, 0, 2);
        root.Controls.Add(left, 0, 1);

        // Canvas (right column).
        _canvas = new CanvasPanel();
        _canvas.Paint += Canvas_Paint;
        _canvas.MouseDown += Canvas_MouseDown;
        _canvas.MouseMove += Canvas_MouseMove;
        _canvas.MouseUp += Canvas_MouseUp;
        _canvas.MouseLeave += (_, _) => { _dragging = false; };
        _canvas.MouseWheel += Canvas_MouseWheel;
        root.Controls.Add(_canvas, 1, 1);

        Controls.Add(root);

        // Boot: frame the grid, same as the page.
        FrameOn(_scene.GridCenterScene, _scene.GridSpan);
    }

    private void Canvas_Paint(object sender, PaintEventArgs e)
    {
        int w = _canvas.ClientSize.Width, h = _canvas.ClientSize.Height;
        if (w <= 0 || h <= 0) return;
        bool half = _dragging;   // half resolution while dragging, for speed on big grids
        int rw = half ? Math.Max(1, w / 2) : w;
        int rh = half ? Math.Max(1, h / 2) : h;
        using var bmp = ViewerRenderer.Render(_scene, _cam, _toggles, rw, rh);
        if (half && (rw != w || rh != h))
        {
            e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            e.Graphics.DrawImage(bmp, new Rectangle(0, 0, w, h));
        }
        else
        {
            e.Graphics.DrawImageUnscaled(bmp, 0, 0);
        }
    }

    private void Canvas_MouseDown(object sender, MouseEventArgs e)
    {
        _dragging = true;
        _panMode = e.Button == MouseButtons.Right ||
                    (e.Button == MouseButtons.Left && (ModifierKeys & Keys.Shift) == Keys.Shift);
        _lastMouse = e.Location;
        _canvas.Capture = true;
    }

    private void Canvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        int dx = e.X - _lastMouse.X, dy = e.Y - _lastMouse.Y;
        _lastMouse = e.Location;
        if (_panMode)
        {
            var (right, up, _, _) = ViewerRenderer.CameraBasis(_cam);
            double k = _cam.Dist * 0.0016;
            _cam.Focus = new WorldPos(
                _cam.Focus.X + (-dx * right.X + dy * up.X) * k,
                _cam.Focus.Y + (-dx * right.Y + dy * up.Y) * k,
                _cam.Focus.Z + (-dx * right.Z + dy * up.Z) * k);
        }
        else
        {
            _cam.Yaw -= dx * 0.008;
            _cam.Pitch = Math.Max(-1.5, Math.Min(1.5, _cam.Pitch + dy * 0.008));
        }
        _canvas.Invalidate();
    }

    private void Canvas_MouseUp(object sender, MouseEventArgs e)
    {
        _dragging = false;
        _canvas.Capture = false;
    }

    private void Canvas_MouseWheel(object sender, MouseEventArgs e)
    {
        // Scroll down = zoom out, as in the page.
        double f = e.Delta < 0 ? 1.12 : 1 / 1.12;
        _cam.Dist = Math.Max(2, Math.Min(5e7, _cam.Dist * f));
        _canvas.Invalidate();
    }

    private void FrameOn(WorldPos focusScene, double span)
    {
        _cam.Focus = focusScene;
        _cam.Dist = Math.Max(span * 1.6, 5);
        _canvas.Invalidate();
    }

    private WorldPos GhostScene() =>
        new WorldPos(_scene.GhostWorld.Value.X - _scene.PlayerWorld.X,
                     _scene.GhostWorld.Value.Y - _scene.PlayerWorld.Y,
                     _scene.GhostWorld.Value.Z - _scene.PlayerWorld.Z);

    private static void AddInfoRow(TableLayoutPanel info, string key, string value)
    {
        var k = new Label { Text = key, AutoSize = true, Margin = new Padding(3, 2, 6, 2) };
        var v = new Label { Text = value, AutoSize = true, MaximumSize = new Size(215, 0), Margin = new Padding(3, 2, 0, 2) };
        info.Controls.Add(k);
        info.Controls.Add(v);
    }

    // Invariant formatting everywhere, like the page's toFixed.
    private static string F(double v) => v.ToString("F1", CultureInfo.InvariantCulture);
    private static string F3(double v) => v.ToString("F3", CultureInfo.InvariantCulture);
    private static string FmtVec3(double x, double y, double z) => $"({F(x)}, {F(y)}, {F(z)})";

    // Collision-hit wording for the status line: up to 2 names, then "+N more".
    private static string FmtHits(List<string> hits) =>
        hits.Count <= 2 ? string.Join(", ", hits)
                        : string.Join(", ", hits.Take(2)) + $" and {hits.Count - 2} more";

    private sealed class CanvasPanel : Panel
    {
        public CanvasPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.FromArgb(13, 17, 23);
        }
    }
}