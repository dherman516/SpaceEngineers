// SE2SaveEditor.Gui - 3D blueprint window (issue #37 stage 3).
//
// Renders a blueprint's grid.json.vrb through the shared ViewerRenderer (issue #32)
// with a grid-origin (paste-anchor) marker, so you can see whether the geometry
// sits on the origin - pasting then places it at the aim point - or is offset,
// which is what makes a pasted ship land away from where you aimed (issue #28).
// Read-only: nothing in this window writes to a blueprint; editing is the CLI's
// job ('blueprints reanchor' / 'blueprints replace-thrusters').
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Windows.Forms;
using SE2SaveEditor.Core;

namespace SE2SaveEditor.Gui;

internal sealed class BlueprintViewerForm : Form
{
    private readonly BlueprintInfo _bp;
    private readonly List<BlueprintGridRow> _rows;

    private ViewerScene _scene;
    private readonly ViewerCamera _cam = new();
    private readonly ViewerToggles _toggles = new()
    {
        ShowGhost = false,      // blueprints have no move-preview ghost
        ShowPlayer = false,     // blueprints have no player identity
        ShowLink = false,
    };

    private Label _lblHud;
    private Label _lblStatus;
    private CanvasPanel _canvas;
    private ComboBox _cboGrids;
    private TableLayoutPanel _info;
    private Button _btnFrameGrid;
    private Button _btnFrameOrigin;

    private bool _dragging, _panMode;
    private Point _lastMouse;

    /// <summary>Throws (FileNotFoundException, InvalidOperationException, ...) when the
    /// blueprint cannot be viewed; the caller shows the message.</summary>
    public BlueprintViewerForm(BlueprintInfo bp)
    {
        _bp = bp ?? throw new ArgumentNullException(nameof(bp));
        if (!bp.HasGridFile || string.IsNullOrEmpty(bp.GridFile))
            throw new InvalidOperationException($"Blueprint '{bp.Name}' has no grid.json.vrb - nothing to view.");

        _rows = BlueprintEngine.DescribeBlueprintGrids(bp);
        if (_rows.Count == 0)
            throw new InvalidOperationException($"Blueprint '{bp.Name}' loaded, but no grids were found in its bundle.");

        Text = $"Blueprint - '{bp.Title}' ({_rows.Count} grids)";
        Width = 1280;
        Height = 820;
        MinimumSize = new Size(980, 620);
        StartPosition = FormStartPosition.CenterParent;
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };

        // Root layout: same grid as ViewerForm (HUD / canvas+info / status).
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3 };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 330));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 88));

        _lblHud = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(10, 0, 0, 0),
            Text = $"blueprint '{bp.Title}'",
        };
        root.Controls.Add(_lblHud, 0, 0);
        root.SetColumnSpan(_lblHud, 2);

        _lblStatus = new Label
        {
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.FixedSingle,
            TextAlign = ContentAlignment.TopLeft,
            Padding = new Padding(8, 4, 0, 0),
            Text = "Loading...",
        };
        root.Controls.Add(_lblStatus, 0, 2);
        root.SetColumnSpan(_lblStatus, 2);

        // Left column: grid selector, info rows, toggles, buttons.
        var left = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(10, 8, 6, 8) };
        left.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 4; i++) left.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var gridPicker = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 8) };
        var lblGrid = new Label { Text = "Grid:", AutoSize = true, Margin = new Padding(3, 7, 6, 3) };
        _cboGrids = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 268 };
        for (int i = 0; i < _rows.Count; i++)
        {
            var r = _rows[i];
            _cboGrids.Items.Add($"{r.Index}  {Trunc(r.Name, 22)}  {r.Blocks} blk  {r.Pcu} PCU  off {F(r.OriginOffset)} m");
        }
        _cboGrids.SelectedIndexChanged += (_, _) => SelectGrid(_cboGrids.SelectedIndex);
        gridPicker.Controls.Add(lblGrid);
        gridPicker.Controls.Add(_cboGrids);
        left.Controls.Add(gridPicker, 0, 0);

        _info = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
        _info.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92));
        _info.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        left.Controls.Add(_info, 0, 1);

        var toggles = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0, 0, 0, 8) };
        var chkGrid = new CheckBox { Text = "Show grid", Checked = true, AutoSize = true };
        var chkOrigin = new CheckBox { Text = "Show grid-origin marker (paste anchor)", Checked = true, AutoSize = true };
        chkGrid.CheckedChanged += (_, _) => { _toggles.ShowGrid = chkGrid.Checked; _canvas?.Invalidate(); };
        chkOrigin.CheckedChanged += (_, _) => { _toggles.ShowOriginMarker = chkOrigin.Checked; _canvas?.Invalidate(); };
        toggles.Controls.Add(chkGrid);
        toggles.Controls.Add(chkOrigin);
        left.Controls.Add(toggles, 0, 2);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        _btnFrameGrid = new Button { Text = "Frame grid", AutoSize = true };
        _btnFrameOrigin = new Button { Text = "Frame origin", AutoSize = true };
        var btnReset = new Button { Text = "Reset view", AutoSize = true };
        var btnClose = new Button { Text = "Close", AutoSize = true };
        _btnFrameGrid.Click += (_, _) => { if (_scene != null) FrameOn(_scene.GridCenterScene, _scene.GridSpan); };
        _btnFrameOrigin.Click += (_, _) =>
        {
            if (_scene?.OriginMarkerWorld.HasValue == true)
                FrameOn(_scene.OriginMarkerWorld.Value, Math.Max(_scene.GridSpan, 10));
        };
        btnReset.Click += (_, _) =>
        {
            _cam.Yaw = 0.7; _cam.Pitch = 0.5;
            if (_scene != null) FrameOn(_scene.GridCenterScene, _scene.GridSpan);
        };
        btnClose.Click += (_, _) => Close();
        buttons.Controls.Add(_btnFrameGrid);
        buttons.Controls.Add(_btnFrameOrigin);
        buttons.Controls.Add(btnReset);
        buttons.Controls.Add(btnClose);
        left.Controls.Add(buttons, 0, 3);
        root.Controls.Add(left, 0, 1);

        // Canvas (right column), same mouse conventions as ViewerForm.
        _canvas = new CanvasPanel();
        _canvas.Paint += Canvas_Paint;
        _canvas.MouseDown += Canvas_MouseDown;
        _canvas.MouseMove += Canvas_MouseMove;
        _canvas.MouseUp += Canvas_MouseUp;
        _canvas.MouseLeave += (_, _) => { _dragging = false; };
        _canvas.MouseWheel += Canvas_MouseWheel;
        root.Controls.Add(_canvas, 1, 1);

        Controls.Add(root);

        _cboGrids.SelectedIndex = 0;   // fires SelectGrid, which builds the scene and frames
    }

    private void SelectGrid(int idx)
    {
        if (idx < 0 || idx >= _rows.Count) return;
        var row = _rows[idx];
        var geo = BlueprintEngine.LoadBlueprintGridGeometry(_bp, row.Index);
        if (!geo.Ok)
        {
            _scene = null;
            _lblHud.Text = $"blueprint '{_bp.Title}' · grid {idx} · load failed";
            _lblStatus.Text = $"Grid {idx}: {geo.Error}";
            _canvas?.Invalidate();
            return;
        }

        _scene = ViewerScene.Build(geo, null);
        // Scene space = world - player; blueprints have no player, so scene == world.
        // The marker sits where the grid's local (0,0,0) is: its stored world position.
        _scene.OriginMarkerWorld = new WorldPos(
            geo.Position.X - _scene.PlayerWorld.X,
            geo.Position.Y - _scene.PlayerWorld.Y,
            geo.Position.Z - _scene.PlayerWorld.Z);

        FillInfo(geo, row);
        _btnFrameGrid.Enabled = true;
        _btnFrameOrigin.Enabled = _scene.HasBox;
        FrameOn(_scene.GridCenterScene, _scene.GridSpan);
    }

    private void FillInfo(GridGeometryBundle geo, BlueprintGridRow row)
    {
        _info.Controls.Clear();
        AddInfoRow(_info, "Name", Trunc(row.Name, 30));
        AddInfoRow(_info, "Index", "#" + row.Index);
        AddInfoRow(_info, "Blocks", row.Blocks + (geo.UnknownSizeCount > 0 ? $" ({geo.UnknownSizeCount} unknown size)" : ""));
        AddInfoRow(_info, "PCU", row.Pcu.ToString(CultureInfo.InvariantCulture));
        AddInfoRow(_info, "Position", FmtVec3(geo.Position.X, geo.Position.Y, geo.Position.Z));
        AddInfoRow(_info, "Orientation", geo.HasOrientation
            ? $"({F3(geo.Qx)}, {F3(geo.Qy)}, {F3(geo.Qz)}, {F3(geo.Qw)})"
            : "none");
        if (_scene != null && _scene.HasBox)
        {
            AddInfoRow(_info, "Local box",
                $"({F(_scene.LoX)}, {F(_scene.LoY)}, {F(_scene.LoZ)}) .. ({F(_scene.HiX)}, {F(_scene.HiY)}, {F(_scene.HiZ)})");
            AddInfoRow(_info, "World box",
                $"({F(_scene.WorldMinX)}, {F(_scene.WorldMinY)}, {F(_scene.WorldMinZ)}) .. ({F(_scene.WorldMaxX)}, {F(_scene.WorldMaxY)}, {F(_scene.WorldMaxZ)})");
            AddInfoRow(_info, "World extent",
                $"({F(_scene.WorldMaxX - _scene.WorldMinX)}, {F(_scene.WorldMaxY - _scene.WorldMinY)}, {F(_scene.WorldMaxZ - _scene.WorldMinZ)})");
        }
        AddInfoRow(_info, "Origin offset", F(row.OriginOffset) + " m");
        AddInfoRow(_info, "Anchored", row.OriginOffset <= 0.05
            ? "yes - geometry sits on the origin"
            : $"no - {F(row.OriginOffset)} m off");

        var sb = new StringBuilder();
        sb.Append($"Grid '{row.Name}' #{row.Index} ({row.Blocks} blocks, {row.Pcu} PCU). ");
        if (row.OriginOffset <= 0.05)
            sb.Append("Geometry sits on the grid origin - pasting places it at the aim point. ");
        else
            sb.Append($"Geometry is {F(row.OriginOffset)} m from the grid origin - pasting lands it that far from the aim point. " +
                      $"Fix with 'blueprints reanchor \"{_bp.Name}\"' (CLI). ");
        if (!row.HasOrientation) sb.Append("Orientation unknown - shown unrotated. ");
        if (geo.UnknownSizeCount > 0)
            sb.Append($"{geo.UnknownSizeCount} blocks have unknown size and are drawn as 1 m cubes. ");
        _lblStatus.Text = sb.ToString();
        _lblHud.Text = $"blueprint '{_bp.Title}' · grid {row.Index} · {row.Blocks} blocks · origin-offset {F(row.OriginOffset)} m";
    }

    private void Canvas_Paint(object sender, PaintEventArgs e)
    {
        int w = _canvas.ClientSize.Width, h = _canvas.ClientSize.Height;
        if (w <= 0 || h <= 0) return;
        if (_scene == null)
        {
            e.Graphics.Clear(Color.FromArgb(13, 17, 23));
            return;
        }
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

    private static void AddInfoRow(TableLayoutPanel info, string key, string value)
    {
        var k = new Label { Text = key, AutoSize = true, Margin = new Padding(3, 2, 6, 2) };
        var v = new Label { Text = value, AutoSize = true, MaximumSize = new Size(215, 0), Margin = new Padding(3, 2, 0, 2) };
        info.Controls.Add(k);
        info.Controls.Add(v);
    }

    private static string Trunc(string s, int max) =>
        s.Length <= max ? s : s.Substring(0, max - 1) + "…";

    // Invariant formatting everywhere, like the page's toFixed.
    private static string F(double v) => v.ToString("F1", CultureInfo.InvariantCulture);
    private static string F3(double v) => v.ToString("F3", CultureInfo.InvariantCulture);
    private static string FmtVec3(double x, double y, double z) => $"({F(x)}, {F(y)}, {F(z)})";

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