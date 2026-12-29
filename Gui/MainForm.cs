// SE2SaveEditor.Gui — main window.
//
// Thin UI over the Core library: save picker, grid list, selection/move controls,
// action buttons (dry-run pre-pass + confirmation dialog before any real write),
// and a log pane fed by CoreEnv.Info / CoreEnv.Error.
//
// Hard rules honored here:
//  - Every real write goes through a dry-run preview first, then a confirmation dialog
//    that shows the exact planned changes and the .backups location.
//  - The ownership guard is surfaced in the UI: only player grids are modified (hard
//    coded rule). Small non-player debris is never deleted; the debris check only reports
//    how many grids the rule refused.
//  - Nothing in this window writes to a save without an explicit confirmation.
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;
using SE2SaveEditor.Core;

namespace SE2SaveEditor.Gui;

internal sealed class MainForm : Form
{
    private List<string> _saves = new();
    private string _currentSave;
    private bool _loadingCombo;
    private bool _busy;
    private string _autoLoadPath;
    private readonly List<(string msg, bool isError)> _pendingLogs = new();

    // Top panel
    private ComboBox _cboSaves;
    private ComboBox _cboSubsaves;
    private List<SubsaveRow> _subsaves = new();
    private string _currentMasterFile;   // null/empty = the save's current savegame.vrb
    private Button _btnRefreshSaves;
    private Button _btnBrowse;
    private Label _lblSavePath;
    private Label _lblPlayerInfo;
    private Label _lblDebugFlag;
    private Label _lblGuard;

    // Middle: selection / move controls + grid list
    private RadioButton _rbAll, _rbBeyond, _rbBelow, _rbName, _rbIds, _rbSelection;
    private RadioButton _rbMoveFixed, _rbMoveSpread;
    private TextBox _txtValue;
    private TextBox _txtIds;
    private TextBox _txtNames;
    private TextBox _txtMoveX, _txtMoveY, _txtMoveZ, _txtMoveRadius;
    private CheckBox _chkDebris;
    private CheckBox _chkPlayerOnly;   // grid list: show only player-owned rows (default ON)
    private TextBox _txtDebrisPcu;
    private CheckBox _chkDryRun;
    private ListView _lvGrids;
    private SplitContainer _split;
    private bool[] _colVisible;              // per-column visibility for the grid list (issue #9)
    private List<GridRow> _gridRows = new();
    private GridListView _lastView;            // last loaded view, for the count label
    private int _sortColumn = -1;          // -1 = natural order (index)
    private bool _sortAscending = true;
    private Button _btnRefreshGrids;
    private Button _btnDelete;
    private Button _btnMove;
    private Button _btnVisualize;
    private Button _btnPowerOff;
    private Button _btnDetectorsOff;
    private Button _btnClearDebug;

    // Bottom: action bar + log
    private RichTextBox _txtLog;
    private Label _lblStatus;
    private Button _btnOpenLog;
    private readonly List<Control> _busyButtons = new();

    public MainForm()
    {
        Text = $"SE2 Save Editor v{BuildInfo.Version} (offline)";
        Width = 1240;
        Height = 800;
        MinimumSize = new Size(980, 600);
        StartPosition = FormStartPosition.CenterScreen;

        // Route Core output into the log pane (thread-safe via BeginInvoke).
        CoreEnv.Info = s => AppendLog(s, false);
        CoreEnv.Error = s => AppendLog(s, true);

        BuildUi();
        RefreshSaves();

        AppendLog($"SE2 Save Editor GUI v{BuildInfo.Version}. Select a save, pick an action, then Dry-run first when unsure.", false);
        AppendLog("Ownership guard: only grids owned by your player character are ever modified.", false);
        AppendLog("Hard coded rule: only player-owned grids are ever modified. Non-player debris is NEVER deleted — the debris check only reports refused grids.", false);
    }

    /// <summary>
    /// Called from Program.Main before Application.Run. The path is only remembered here;
    /// the actual (read-only) grid load happens in OnShown once the window handle exists.
    /// </summary>
    public void AutoLoadSave(string path)
    {
        _autoLoadPath = path;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);

        // The grid list needs room: pin the splitter so the left controls panel is
        // only as wide as its content instead of the 50% default.
        ApplyDefaultSplit();

        // Flush any log lines buffered while the handle did not exist yet.
        foreach (var (msg, isError) in _pendingLogs)
            WriteLogLine(msg, isError);
        _pendingLogs.Clear();

        if (!string.IsNullOrEmpty(_autoLoadPath))
        {
            var path = _autoLoadPath;
            _autoLoadPath = null;
            SetCurrentSave(path);   // read-only: lists grids, writes nothing
        }
        else
        {
            LoadGridsForCurrent();
        }
    }

    // Pins the middle splitter so the left controls panel is only as wide as its
    // content instead of the SplitContainer's 50% default, giving the grid list the
    // most room. FixedPanel.Panel1 keeps this width while the window resizes.
    // The default sits one pixel past the right edge of the widest left-panel
    // control (the option group boxes), so no dead space is left over.
    private void ApplyDefaultSplit()
    {
        if (_split == null || !_split.IsHandleCreated) return;

        // Measure the widest child of the left controls panel.
        int contentRight = 0;
        if (_split.Panel1.Controls.Count > 0)
        {
            var leftPanel = _split.Panel1.Controls[0];
            foreach (Control c in leftPanel.Controls)
                if (c.Right > contentRight) contentRight = c.Right;
        }
        // One pixel past the boxes; fall back to 460 if measurement fails.
        int desired = contentRight > 0 ? contentRight + 1 : 460;

        int min = _split.Panel1MinSize;
        int max = _split.Width - _split.SplitterWidth - _split.Panel2MinSize;
        if (max < min) max = min;
        int distance = desired;
        if (distance < min) distance = min;
        if (distance > max) distance = max;
        if (_split.SplitterDistance != distance) _split.SplitterDistance = distance;
    }

    private void LoadGridsForCurrent()
    {
        if (_currentSave == null && _saves.Count > 0)
            _currentSave = _saves[0];
        if (_currentSave != null)
            RefreshGrids();
    }

    // ---------------------------------------------------------------- UI construction

    private void BuildUi()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));        // top: save picker + info
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));   // middle: controls + grid list
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 170f));  // bottom: log + action buttons + status
        Controls.Add(root);

        root.Controls.Add(BuildTopPanel(), 0, 0);
        root.Controls.Add(BuildMiddlePanel(), 0, 1);
        root.Controls.Add(BuildBottomPanel(), 0, 2);
    }

    private Control BuildTopPanel()
    {
        var p = new Panel { Height = 128, Dock = DockStyle.Top, Padding = new Padding(8, 6, 8, 4) };

        var lblSave = new Label { Text = "Save:", AutoSize = true, Location = new Point(8, 12) };

        _cboSaves = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Location = new Point(52, 8),
            Width = 260,
        };
        _cboSaves.SelectedIndexChanged += CboSaves_SelectedIndexChanged;

        var lblSub = new Label { Text = "Sub-save:", AutoSize = true, Location = new Point(324, 12) };

        _cboSubsaves = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Location = new Point(390, 8),
            Width = 350,
        };
        _cboSubsaves.SelectedIndexChanged += CboSubsaves_SelectedIndexChanged;
        p.Controls.Add(lblSub);
        p.Controls.Add(_cboSubsaves);

        _btnRefreshSaves = new Button { Text = "Refresh list", Location = new Point(750, 7), AutoSize = true };
        _btnRefreshSaves.Click += (_, _) => { RefreshSaves(); LoadGridsForCurrent(); };

        _btnBrowse = new Button { Text = "Browse...", Location = new Point(846, 7), AutoSize = true };
        _btnBrowse.Click += BtnBrowse_Click;

        var btnBlueprints = new Button { Text = "Blueprints...", Location = new Point(940, 7), AutoSize = true };
        btnBlueprints.Click += (_, _) => OpenBlueprints();

        _lblSavePath = new Label
        {
            AutoSize = false,
            Location = new Point(8, 40),
            Width = 1180,
            Height = 18,
            AutoEllipsis = true,
            Text = "No save selected.",
        };

        _lblPlayerInfo = new Label
        {
            AutoSize = false,
            Location = new Point(8, 62),
            Width = 1180,
            Height = 18,
            AutoEllipsis = true,
            Text = "Player identity: (load a save)",
        };

        _lblDebugFlag = new Label
        {
            AutoSize = false,
            Location = new Point(8, 84),
            Width = 1180,
            Height = 18,
            AutoEllipsis = true,
            Text = "Debug-menu flag: (load a save)",
        };

        _lblGuard = new Label
        {
            AutoSize = false,
            Location = new Point(8, 106),
            Width = 1180,
            Height = 18,
            AutoEllipsis = true,
            ForeColor = Color.DarkSlateBlue,
            Text = "Guard (hard coded): only player-owned grids are modified; move/power-off/detectors-off never change entity ids, so session references stay valid; delete renumbers ids and rewrites sessioncomponents.vrb in lockstep; non-player debris is never deleted.",
        };

        p.Controls.Add(lblSave);
        p.Controls.Add(_cboSaves);
        p.Controls.Add(_btnRefreshSaves);
        p.Controls.Add(_btnBrowse);
        p.Controls.Add(btnBlueprints);
        p.Controls.Add(_lblSavePath);
        p.Controls.Add(_lblPlayerInfo);
        p.Controls.Add(_lblDebugFlag);
        p.Controls.Add(_lblGuard);
        return p;
    }

    /// <summary>Open the read-only blueprint picker (issue #37 stage 3): list the
    /// game's blueprint folders and open the 3D blueprint view for one of them.</summary>
    private void OpenBlueprints()
    {
        try
        {
            using var form = new BlueprintListForm();
            form.ShowDialog(this);
        }
        catch (Exception ex)
        {
            AppendLog($"Blueprints: {ex.Message}", true);
        }
    }

    private Control BuildMiddlePanel()
    {
        var split = _split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            SplitterWidth = 6,
            FixedPanel = FixedPanel.Panel1,
        };

        // ---- Left: selection + move + debris options
        var left = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8) };

        var grpSelection = new GroupBox
        {
            Text = "Select grids",
            Location = new Point(8, 8),
            Size = new Size(300, 228),
        };

        _rbAll = new RadioButton { Text = "All grids", Location = new Point(12, 22), AutoSize = true, Checked = true };
        _rbBeyond = new RadioButton { Text = "Beyond distance (km)", Location = new Point(12, 44), AutoSize = true };
        _rbBelow = new RadioButton { Text = "Below block count", Location = new Point(12, 66), AutoSize = true };
        _rbIds = new RadioButton { Text = "By object ID(s)", Location = new Point(12, 88), AutoSize = true };
        var lblIdsHint = new Label
        {
            Text = "(builder # from the list, or debug name)",
            Location = new Point(112, 90),
            AutoSize = true,
            ForeColor = Color.DimGray,
        };
        _rbSelection = new RadioButton { Text = "Selected row(s) in grid list", Location = new Point(12, 134), AutoSize = true };
        _rbName = new RadioButton { Text = "By name fragment(s)", Location = new Point(12, 156), AutoSize = true };

        _txtValue = new TextBox { Location = new Point(196, 42), Width = 92 };
        _txtIds = new TextBox { Location = new Point(12, 110), Width = 276 };
        _txtNames = new TextBox { Location = new Point(12, 178), Width = 276 };
        var lblNamesHint = new Label
        {
            Text = "Name fragments (comma separated):",
            Location = new Point(12, 202),
            AutoSize = true,
            ForeColor = Color.DimGray,
        };

        grpSelection.Controls.Add(_rbAll);
        grpSelection.Controls.Add(_rbBeyond);
        grpSelection.Controls.Add(_rbBelow);
        grpSelection.Controls.Add(_rbIds);
        grpSelection.Controls.Add(lblIdsHint);
        grpSelection.Controls.Add(_rbSelection);
        grpSelection.Controls.Add(_rbName);
        grpSelection.Controls.Add(_txtValue);
        grpSelection.Controls.Add(_txtIds);
        grpSelection.Controls.Add(_txtNames);
        grpSelection.Controls.Add(lblNamesHint);

        var grpMove = new GroupBox
        {
            Text = "Move target (for Move action)",
            Location = new Point(8, 244),
            Size = new Size(300, 122),
        };

        _rbMoveFixed = new RadioButton { Text = "To fixed coordinates:", Location = new Point(12, 22), AutoSize = true };
        _rbMoveSpread = new RadioButton { Text = "Spread around player (radius m):", Location = new Point(12, 72), AutoSize = true, Checked = true };

        _txtMoveX = new TextBox { Location = new Point(12, 44), Width = 60 };
        _txtMoveY = new TextBox { Location = new Point(80, 44), Width = 60 };
        _txtMoveZ = new TextBox { Location = new Point(148, 44), Width = 60 };
        _txtMoveRadius = new TextBox { Location = new Point(12, 94), Width = 80 };
        var lblXyz = new Label { Text = "X / Y / Z", Location = new Point(216, 46), AutoSize = true, ForeColor = Color.DimGray };
        var lblRadius = new Label { Text = "meters (fan placement)", Location = new Point(100, 96), AutoSize = true, ForeColor = Color.DimGray };

        grpMove.Controls.Add(_rbMoveFixed);
        grpMove.Controls.Add(_rbMoveSpread);
        grpMove.Controls.Add(_txtMoveX);
        grpMove.Controls.Add(_txtMoveY);
        grpMove.Controls.Add(_txtMoveZ);
        grpMove.Controls.Add(_txtMoveRadius);
        grpMove.Controls.Add(lblXyz);
        grpMove.Controls.Add(lblRadius);

        var grpDebris = new GroupBox
        {
            Text = "Debris actions",
            Location = new Point(8, 370),
            Size = new Size(300, 74),
        };

        _chkDebris = new CheckBox
        {
            Text = "Report refused debris (never deleted)",
            Location = new Point(12, 20),
            AutoSize = true,
        };

        // Debris PCU threshold (configurable 1..99, default 10). Sits on its own row
        // under the checkbox inside the Debris actions box; validated in BuildOptions.
        var lblDebrisPcu = new Label
        {
            Text = "PCU <",
            Location = new Point(12, 48),
            AutoSize = true,
            ForeColor = Color.DimGray,
        };
        _txtDebrisPcu = new TextBox { Location = new Point(56, 44), Width = 44, Text = "10" };
        var lblDebrisPcuHint = new Label
        {
            Text = "(1–99, default 10)",
            Location = new Point(104, 48),
            AutoSize = true,
            ForeColor = Color.DimGray,
        };

        grpDebris.Controls.Add(_chkDebris);
        grpDebris.Controls.Add(lblDebrisPcu);
        grpDebris.Controls.Add(_txtDebrisPcu);
        grpDebris.Controls.Add(lblDebrisPcuHint);

        _chkDryRun = new CheckBox
        {
            Text = "Dry run (preview only, writes nothing)",
            Location = new Point(10, 450),
            AutoSize = true,
            ForeColor = Color.DarkGreen,
        };

        // Action buttons are laid out in the flat row under the log window
        // (see BuildBottomPanel); they are only created here.
        _btnRefreshGrids = new Button { Text = "Refresh grid list", Size = new Size(140, 30) };
        _btnRefreshGrids.Click += (_, _) => RefreshGrids();

        _btnDelete = new Button { Text = "Delete grids", Size = new Size(150, 30) };
        _btnDelete.Click += (_, _) => RequestAction("delete");

        _btnMove = new Button { Text = "Move grids", Size = new Size(140, 30) };
        _btnMove.Click += (_, _) => RequestAction("move");

        _btnVisualize = new Button { Text = "3D preview", Size = new Size(120, 30) };
        _btnVisualize.Click += (_, _) => VisualizeSelectedGrid();

        _btnPowerOff = new Button { Text = "Power off", Size = new Size(150, 30) };
        _btnPowerOff.Click += (_, _) => RequestAction("power-off");

        _btnDetectorsOff = new Button { Text = "Detectors off", Size = new Size(140, 30) };
        _btnDetectorsOff.Click += (_, _) => RequestAction("detectors-off");

        _btnClearDebug = new Button { Text = "Clear debug flag", Size = new Size(150, 30) };
        _btnClearDebug.Click += (_, _) => RequestAction("clear-debug-flag");

        _busyButtons.Add(_btnRefreshGrids);
        _busyButtons.Add(_btnDelete);
        _busyButtons.Add(_btnMove);
        _busyButtons.Add(_btnVisualize);
        _busyButtons.Add(_btnPowerOff);
        _busyButtons.Add(_btnDetectorsOff);
        _busyButtons.Add(_btnClearDebug);
        _busyButtons.Add(_btnRefreshSaves);
        _busyButtons.Add(_btnBrowse);
        _busyButtons.Add(_cboSaves);
        _busyButtons.Add(_cboSubsaves);

        left.Controls.Add(grpSelection);
        left.Controls.Add(grpMove);
        left.Controls.Add(grpDebris);
        left.Controls.Add(_chkDryRun);
        // Safety net: if the control column is taller than the pane (small window),
        // a scrollbar appears so no control is ever unreachable.
        left.AutoScroll = true;

        // ---- Right: grid list
        var right = new Panel { Dock = DockStyle.Fill, Padding = new Padding(4) };

        _lvGrids = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            MultiSelect = false,
            HideSelection = false,
        };
        for (int i = 0; i < GridColumnNames.Length; i++)
            _lvGrids.Columns.Add(GridColumnNames[i], GridColumnWidths[i]);
        _colVisible = new bool[GridColumnNames.Length];
        Array.Fill(_colVisible, true);
        BuildColumnMenu();
        _lvGrids.DoubleClick += LvGrids_DoubleClick;
        _lvGrids.ColumnClick += LvGrids_ColumnClick;
        _lvGrids.SelectedIndexChanged += (_, _) =>
        {
            // Clicking a row makes "Selected row(s)" the active selection mode so
            // action buttons operate on that row (issue #1). Refreshes clear the
            // selection first, so this only fires on genuine user clicks.
            if (_lvGrids.SelectedItems.Count > 0)
                _rbSelection.Checked = true;
        };

        _chkPlayerOnly = new CheckBox
        {
            Text = "Show player-owned only",
            Checked = true,
            Dock = DockStyle.Top,
            Height = 26,
        };
        _chkPlayerOnly.CheckedChanged += (_, _) => { UpdatePlayerInfoLabel(); ApplySort(); };

        right.Controls.Add(_lvGrids);
        right.Controls.Add(_chkPlayerOnly);

        split.Panel1.Controls.Add(left);
        split.Panel2.Controls.Add(right);
        return split;
    }

    private Control BuildBottomPanel()
    {
        var p = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        p.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));   // log
        p.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f));   // flat action-button row
        p.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));   // status bar

        _txtLog = new RichTextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            BackColor = Color.White,
            Font = new Font("Consolas", 9f),
            WordWrap = false,
        };

        // Flat horizontal row of action buttons under the log window (issue #9).
        var buttonBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Padding = new Padding(8, 4, 8, 2),
        };
        buttonBar.Controls.Add(_btnRefreshGrids);
        buttonBar.Controls.Add(_btnDelete);
        buttonBar.Controls.Add(_btnMove);
        buttonBar.Controls.Add(_btnVisualize);
        buttonBar.Controls.Add(_btnPowerOff);
        buttonBar.Controls.Add(_btnDetectorsOff);
        buttonBar.Controls.Add(_btnClearDebug);

        var statusBar = new Panel { Dock = DockStyle.Fill };
        _btnOpenLog = new Button
        {
            Text = "Open edit log",
            AutoSize = false,
            Width = 120,
            Height = 22,
            Dock = DockStyle.Right,
        };
        _btnOpenLog.Click += BtnOpenLog_Click;
        _lblStatus = new Label
        {
            Dock = DockStyle.Fill,
            Text = "Ready",
            AutoEllipsis = true,
            ForeColor = Color.DimGray,
            Padding = new Padding(6, 4, 0, 0),
        };
        statusBar.Controls.Add(_lblStatus);
        statusBar.Controls.Add(_btnOpenLog);

        p.Controls.Add(_txtLog, 0, 0);
        p.Controls.Add(buttonBar, 0, 1);
        p.Controls.Add(statusBar, 0, 2);
        return p;
    }

    // ---------------------------------------------------------------- save picker

    private void RefreshSaves()
    {
        try
        {
            _saves = SaveEngine.ListInstalledSaves();
        }
        catch (Exception ex)
        {
            CoreEnv.Error("Could not list saves: " + ex.Message);
            _saves = new List<string>();
        }

        _loadingCombo = true;
        _cboSaves.Items.Clear();
        foreach (var s in _saves)
            _cboSaves.Items.Add(Path.GetFileName(s));
        _loadingCombo = false;

        if (_saves.Count == 0)
        {
            _currentSave = null;
            _currentMasterFile = null;
            _subsaves = new List<SubsaveRow>();
            _loadingCombo = true;
            _cboSubsaves.Items.Clear();
            _loadingCombo = false;
            _lblSavePath.Text = "No save selected.";
            AppendLog($"No installed saves found under {SaveEngine.SaveGamesRoot}. Use Browse... to pick a folder manually.", false);
            return;
        }

        AppendLog($"Found {_saves.Count} installed save(s).", false);
        // Keep the current selection if it is still present, otherwise select the first save.
        // Grid loading is NOT done here (it may run before the window handle exists);
        // OnShown / the Refresh-list button drive the initial load via LoadGridsForCurrent().
        int idx = _currentSave != null
            ? _saves.FindIndex(s => string.Equals(s, _currentSave, StringComparison.OrdinalIgnoreCase))
            : -1;
        if (idx < 0) idx = 0;
        _loadingCombo = true;
        _cboSaves.SelectedIndex = idx;
        _loadingCombo = false;
        _currentSave = _saves[idx];
        _lblSavePath.Text = _currentSave;
        RefreshSubsaves();
    }

    private void CboSaves_SelectedIndexChanged(object sender, EventArgs e)
    {
        if (_loadingCombo) return;
        int idx = _cboSaves.SelectedIndex;
        if (idx < 0 || idx >= _saves.Count) return;
        SetCurrentSave(_saves[idx]);
    }

    /// <summary>Fill the sub-save picker for the current save: current master first,
    /// then autosave slots, then .backups copies (each newest first).</summary>
    private void RefreshSubsaves()
    {
        _subsaves = new List<SubsaveRow>();
        _currentMasterFile = null;

        _loadingCombo = true;
        _cboSubsaves.Items.Clear();
        _loadingCombo = false;

        if (string.IsNullOrEmpty(_currentSave)) return;

        try
        {
            _subsaves = SaveEngine.ListSubsaves(_currentSave);
        }
        catch (Exception ex)
        {
            CoreEnv.Error("Could not list sub-saves: " + ex.Message);
            _subsaves = new List<SubsaveRow>();
        }

        _loadingCombo = true;
        foreach (var r in _subsaves)
            _cboSubsaves.Items.Add(r.Label);
        if (_subsaves.Count > 0) _cboSubsaves.SelectedIndex = 0;
        _loadingCombo = false;

        // SelectionChanged is suppressed while loading, so when the top row is NOT the master
        // (e.g. a folder whose current savegame.vrb is missing) the target must be set explicitly.
        if (_subsaves.Count > 0 && !_subsaves[0].IsCurrent)
            _currentMasterFile = _subsaves[0].Path;

        UpdateSubSaveLabel();
    }

    private void CboSubsaves_SelectedIndexChanged(object sender, EventArgs e)
    {
        if (_loadingCombo) return;
        int idx = _cboSubsaves.SelectedIndex;
        if (idx < 0 || idx >= _subsaves.Count) return;
        var row = _subsaves[idx];
        _currentMasterFile = row.IsCurrent ? null : row.Path;
        UpdateSubSaveLabel();
        EditLog.Record(_currentSave, $"sub-save target selected: {(row.IsCurrent ? "current master (savegame.vrb)" : row.Path)}");
        RefreshGrids();
    }

    private void UpdateSubSaveLabel()
    {
        if (string.IsNullOrEmpty(_currentSave)) return;
        _lblSavePath.Text = string.IsNullOrEmpty(_currentMasterFile)
            ? _currentSave
            : $"{_currentSave}   ->   editing {SaveEngine.MasterPath(_currentSave, _currentMasterFile)}";
    }

    private void BtnOpenLog_Click(object sender, EventArgs e)
    {
        if (string.IsNullOrEmpty(_currentSave))
        {
            AppendLog("Select a save first.", true);
            return;
        }
        string log = EditLog.PathFor(_currentSave);
        try
        {
            if (!File.Exists(log))
                AppendLog($"No edit log yet for this save ({log}); it appears after the first recorded operation.", false);
            Process.Start(new ProcessStartInfo(log) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendLog("Could not open the edit log: " + ex.Message, true);
        }
    }

    private void BtnBrowse_Click(object sender, EventArgs e)
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Pick a save folder (savegame.vrb, or autosave slots inside .autosaves)",
            ShowNewFolderButton = false,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        if (!SaveEngine.HasAnySaveTarget(dlg.SelectedPath))
        {
            AppendLog("That folder contains no save data (no savegame.vrb and no autosave slots) — not a save folder.", true);
            return;
        }
        SetCurrentSave(dlg.SelectedPath);
    }

    private void SetCurrentSave(string path)
    {
        _currentSave = path;
        _lblSavePath.Text = path;

        _loadingCombo = true;
        int idx = _saves.FindIndex(s => string.Equals(s, path, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) _cboSaves.SelectedIndex = idx;
        _loadingCombo = false;

        RefreshSubsaves();
        RefreshGrids();
        EditLog.Record(_currentSave, $"save opened: {_currentSave}");
    }

    // ---------------------------------------------------------------- grid list

    private void RefreshGrids()
    {
        if (string.IsNullOrEmpty(_currentSave)) return;
        RunBusy("Loading grids...", () =>
        {
            var view = SaveEngine.ListGrids(_currentSave, _currentMasterFile);
            if (IsHandleCreated) BeginInvoke(new Action<GridListView>(ApplyGridView), view);
            else ApplyGridView(view);
        });
    }

    private void ApplyGridView(GridListView view)
    {
        _lvGrids.Items.Clear();

        if (!view.Ok)
        {
            _gridRows.Clear();
            _lastView = null;
            _lblPlayerInfo.Text = "Could not load this save.";
            _lblDebugFlag.Text = "Debug-menu flag: unknown";
            CoreEnv.Error("Failed to load grids: " + view.Error);
            return;
        }

        _lastView = view;
        UpdatePlayerInfoLabel();
        UpdateDebugFlagLabel();

        _gridRows = view.Rows;
        ApplySort();
    }

    /// <summary>Rebuilds the player-info label; the grid count reflects the display filter.</summary>
    private void UpdatePlayerInfoLabel()
    {
        var view = _lastView;
        if (view == null) return;
        string pp = view.PlayerPos.HasValue
            ? $"{view.PlayerPos.Value.X:F0}, {view.PlayerPos.Value.Y:F0}, {view.PlayerPos.Value.Z:F0}"
            : "?";
        int shown = 0;
        foreach (var r in view.Rows) if (r.IsPlayer) shown++;
        string count = _chkPlayerOnly.Checked
            ? $"Grids: {shown} of {view.Rows.Count} (player-owned only)"
            : $"Grids: {view.Rows.Count}";
        _lblPlayerInfo.Text =
            $"Player owner: {view.PlayerOwner ?? "?"}  [{view.How}]   Player position: {pp}   {count}";
    }

    /// <summary>Fills the ListView from _gridRows (already sorted).</summary>
    private void FillGridRows()
    {
        _lvGrids.BeginUpdate();
        try
        {
            _lvGrids.Items.Clear();
            foreach (var r in _gridRows)
            {
                if (_chkPlayerOnly != null && _chkPlayerOnly.Checked && !r.IsPlayer) continue;
                var item = new ListViewItem(r.Index.ToString());
                item.SubItems.Add(r.Name ?? "?");
                item.SubItems.Add(r.Owner ?? "?");
                item.SubItems.Add(r.IsPlayer ? "PLAYER" : "");
                item.SubItems.Add(r.Blocks.ToString());
                item.SubItems.Add(r.ProjectedBlocks.ToString());
                item.SubItems.Add(r.Pcu.ToString());
                item.SubItems.Add(r.Powered.HasValue ? (r.Powered.Value ? "on" : "off") : "?");
                item.SubItems.Add(r.HasOreDetector ? "yes" : "");
                item.SubItems.Add(r.Drills.ToString());
                item.SubItems.Add(r.DamagedBlocks.ToString());
                item.SubItems.Add(r.Distance.HasValue ? r.Distance.Value.ToString("F0") : "");
                item.SubItems.Add(r.Position.HasValue
                    ? $"{r.Position.Value.X:F0}, {r.Position.Value.Y:F0}, {r.Position.Value.Z:F0}"
                    : "");
                item.Tag = r;
                _lvGrids.Items.Add(item);
            }
        }
        finally
        {
            _lvGrids.EndUpdate();
        }
    }

    private void LvGrids_DoubleClick(object sender, EventArgs e)
    {
        if (_lvGrids.SelectedItems.Count == 0) return;
        var row = _lvGrids.SelectedItems[0].Tag as GridRow;
        if (row == null || string.IsNullOrEmpty(_currentSave)) return;
        new GridContentsForm(_currentSave, row.Index, row.Name ?? "?", _currentMasterFile).Show(this);
    }

    // ---------------------------------------------------------------- grid sorting

    private static readonly string[] GridColumnNames =
        { "#", "Name", "Owner", "Player", "Blocks", "Projected", "PCU", "Powered", "Detector", "Drills", "Damaged", "Dist (m)", "Position (x, y, z)" };
    private static readonly int[] GridColumnWidths =
        { 46, 240, 90, 60, 70, 70, 70, 70, 70, 60, 60, 70, 220 };

    /// <summary>Column header click: sort by that column; repeat click toggles direction.</summary>
    private void LvGrids_ColumnClick(object sender, ColumnClickEventArgs e)
    {
        if (e.Column < 0 || e.Column >= GridColumnNames.Length) return;
        if (_sortColumn == e.Column) _sortAscending = !_sortAscending;
        else { _sortColumn = e.Column; _sortAscending = true; }

        for (int i = 0; i < _lvGrids.Columns.Count && i < GridColumnNames.Length; i++)
            _lvGrids.Columns[i].Text = i == _sortColumn
                ? GridColumnNames[i] + (_sortAscending ? " ▲" : " ▼")
                : GridColumnNames[i];

        ApplySort();
    }

    /// <summary>Right-click menu on the grid list: toggle column visibility (issue #9).
    /// Owner and Position are the usual suspects, but every column can be hidden.</summary>
    private void BuildColumnMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("Show / hide columns") { Enabled = false });
        for (int i = 0; i < GridColumnNames.Length; i++)
        {
            int idx = i;
            var item = new ToolStripMenuItem(GridColumnNames[idx]) { Checked = _colVisible[idx] };
            item.Click += (_, _) =>
            {
                _colVisible[idx] = !_colVisible[idx];
                item.Checked = _colVisible[idx];
                ApplyColumnVisibility();
            };
            menu.Items.Add(item);
        }
        _lvGrids.ContextMenuStrip = menu;
    }

    /// <summary>Hiding a column sets its Width to 0; showing restores its saved width.
    /// The column stays in the collection at its natural DisplayIndex, so Columns[i] still
    /// lines up with GridColumnNames[i] / SubItems[i] for sorting and row rendering, and a
    /// zero-width column collapses so the visible ones sit flush left. DisplayIndex is
    /// deliberately never touched: the .NET 9 setter rejects -1 (it throws
    /// ArgumentOutOfRangeException), which is why #9's original hide-by-DisplayIndex crashed.</summary>
    private void ApplyColumnVisibility()
    {
        for (int i = 0; i < _lvGrids.Columns.Count && i < _colVisible.Length; i++)
            _lvGrids.Columns[i].Width = _colVisible[i] ? GridColumnWidths[i] : 0;
    }

    private void ApplySort()
    {
        if (_sortColumn >= 0 && _gridRows.Count > 1)
        {
            bool asc = _sortAscending;
            _gridRows.Sort((a, b) =>
            {
                int c = CompareGridRows(a, b);
                if (c == 0) c = a.Index.CompareTo(b.Index);   // stable, deterministic
                return asc ? c : -c;
            });
        }
        FillGridRows();
    }

    private int CompareGridRows(GridRow a, GridRow b) => _sortColumn switch
    {
        0 => a.Index.CompareTo(b.Index),
        1 => string.Compare(a.Name ?? "", b.Name ?? "", StringComparison.OrdinalIgnoreCase),
        2 => string.Compare(a.Owner ?? "", b.Owner ?? "", StringComparison.OrdinalIgnoreCase),
        3 => a.IsPlayer.CompareTo(b.IsPlayer),
        4 => a.Blocks.CompareTo(b.Blocks),
        5 => a.ProjectedBlocks.CompareTo(b.ProjectedBlocks),
        6 => a.Pcu.CompareTo(b.Pcu),
        7 => CompareNullable(a.Powered, b.Powered),
        8 => a.HasOreDetector.CompareTo(b.HasOreDetector),
        9 => a.Drills.CompareTo(b.Drills),
        10 => a.DamagedBlocks.CompareTo(b.DamagedBlocks),
        11 => CompareNullable(a.Distance, b.Distance),
        12 => ComparePosition(a.Position, b.Position),
        _ => 0,
    };

    /// <summary>Nullable struct compare; nulls sort first (ascending).</summary>
    private static int CompareNullable<T>(T? a, T? b) where T : struct, IComparable<T>
    {
        if (a is null) return b is null ? 0 : -1;
        if (b is null) return 1;
        return a.Value.CompareTo(b.Value);
    }

    private static int ComparePosition(WorldPos? a, WorldPos? b)
    {
        int c = CompareNullable(a?.X, b?.X);
        if (c == 0) c = CompareNullable(a?.Y, b?.Y);
        if (c == 0) c = CompareNullable(a?.Z, b?.Z);
        return c;
    }

    private void UpdateDebugFlagLabel()
    {
        if (string.IsNullOrEmpty(_currentSave)) return;
        bool? flag = SaveEngine.ReadDebugFlag(_currentSave);
        _lblDebugFlag.Text = flag switch
        {
            null => "Debug-menu flag: absent (no .container-info)",
            true => "Debug-menu flag: SET — use 'Clear debug flag' to remove it",
            false => "Debug-menu flag: clear",
        };
    }

    // ---------------------------------------------------------------- actions

    // Issue #32: native 3D preview window (replaces grid-viewer.html). Read-only:
    // loads the selected grid, works out where it would land using the move-mode
    // controls (same math as 'move --dry-run'), and opens the viewer.
    private void VisualizeSelectedGrid()
    {
        if (_busy) return;
        if (string.IsNullOrEmpty(_currentSave))
        {
            AppendLog("Select a save first.", true);
            return;
        }
        if (_lvGrids.SelectedItems.Count == 0)
        {
            AppendLog("Select a grid in the list first.", true);
            return;
        }
        var row = _lvGrids.SelectedItems[0].Tag as GridRow;
        if (row == null) return;

        // Parse the move-mode controls directly. Preview never writes, so there is
        // no dry-run flag to honour; fixed coordinates win when both modes look valid.
        WorldPos? to = null;
        double nearM = 0;
        if (_rbMoveFixed.Checked)
        {
            if (!TryDouble(_txtMoveX, out double x) || !TryDouble(_txtMoveY, out double y) || !TryDouble(_txtMoveZ, out double z))
            {
                AppendLog("Preview: enter valid numeric X, Y and Z coordinates (or switch to spread mode).", true);
                return;
            }
            to = new WorldPos(x, y, z);
        }
        else if (_rbMoveSpread.Checked)
        {
            if (!TryDouble(_txtMoveRadius, out double radius) || radius <= 0)
            {
                AppendLog("Preview: enter a positive radius in meters (or switch to fixed mode).", true);
                return;
            }
            nearM = radius;
        }
        else
        {
            AppendLog("Preview: choose a target mode (fixed coordinates or spread around player).", true);
            return;
        }

        var save = _currentSave;
        var master = _currentMasterFile;
        var gridIndex = row.Index;

        RunBusy($"Building 3D preview for '{row.Name}' (#{gridIndex})", () =>
        {
            var geo = SaveEngine.LoadGridGeometry(save, master, gridIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (!geo.Ok)
            {
                AppendLog(geo.Error, true);
                return;
            }

            // Issue #34: collision boxes for every OTHER grid, drawn as wireframes
            // in the preview with a warning when the ghost overlaps one. The preview
            // still opens without collision info if this fails, rather than dying.
            IReadOnlyList<GridBoxRow> otherBoxes = Array.Empty<GridBoxRow>();
            try
            {
                var boxes = SaveEngine.LoadGridBoxes(save, master, gridIndex);
                otherBoxes = boxes.Rows;
            }
            catch (Exception ex)
            {
                AppendLog($"Preview: could not load nearby grid boxes ({ex.Message}) - collision info missing.", true);
            }

            // Where the grid would land with the current move-mode settings.
            double loX = 0, loY = 0, loZ = 0, hiX = 0, hiY = 0, hiZ = 0;
            if (geo.HasBox)
            {
                loX = geo.LoX; loY = geo.LoY; loZ = geo.LoZ;
                hiX = geo.HiX; hiY = geo.HiY; hiZ = geo.HiZ;
            }
            WorldPos? ghost = null;
            bool placed = SaveEngine.ComputePlacement(
                geo.PlayerPos, to, nearM, 0,
                loX, loY, loZ, hiX, hiY, hiZ,
                geo.Qx, geo.Qy, geo.Qz, geo.Qw, out WorldPos ghostPos);
            if (placed) ghost = ghostPos;

            var sb = new StringBuilder();
            sb.Append($"Preview for grid '{geo.GridName}' #{geo.GridIndex} ({geo.Blocks.Count} blocks). ");
            if (to.HasValue)
                sb.Append($"Target (fixed): ({to.Value.X:F1}, {to.Value.Y:F1}, {to.Value.Z:F1}). ");
            else
                sb.Append($"Spread around player, radius {nearM:F1} m. ");
            sb.Append(placed
                ? $"Ghost lands at ({ghostPos.X:F1}, {ghostPos.Y:F1}, {ghostPos.Z:F1}). "
                : "Could not compute a landing spot. ");
            if (!geo.HasOrientation)
                sb.Append("Orientation unknown - shown unrotated. ");
            if (geo.UnknownSizeCount > 0)
                sb.Append($"{geo.UnknownSizeCount} blocks have unknown size and are drawn as 1 m cubes. ");
            if (!geo.IsPlayer)
                sb.Append("Note: grid is not player-owned (you would not be able to move it in-game). ");

            BeginInvoke(new Action(() =>
            {
                using var viewer = new ViewerForm(geo, ghost, sb.ToString(), otherBoxes);
                viewer.ShowDialog(this);
                AppendLog($"Closed 3D preview for '{geo.GridName}' #{geo.GridIndex}.", false);
            }));
        });
    }

    private void RequestAction(string action)
    {
        if (_busy) return;
        if (string.IsNullOrEmpty(_currentSave))
        {
            AppendLog("Select a save first.", true);
            return;
        }

        var opts = BuildOptions(action);
        if (opts == null) return;

        if (action == "clear-debug-flag")
        {
            RequestClearDebugFlag(opts);
            return;
        }

        if (opts.DryRun)
        {
            RunBusy($"Running {action} (dry run)", () => InvokeCmd(action, opts));
            return;
        }

        // Real write: dry-run preview first, then confirmation, then the real run.
        _busy = true;
        SetBusy(true);
        SetStatus($"Previewing {action}...");
        Task.Run(() =>
        {
            (int code, string text) res;
            try
            {
                var dry = CloneOptions(opts);
                dry.DryRun = true;
                res = CaptureOutput(() => InvokeCmd(action, dry));
            }
            catch (Exception ex)
            {
                res = (2, "preview failed: " + ex.Message);
            }

            BeginInvoke(new Action(() =>
            {
                _busy = false;
                SetBusy(false);

                if (res.code != 0)
                {
                    // Selection refused / nothing to act on — no point confirming a write.
                    SetStatus("Ready");
                    AppendLog(res.text.TrimEnd(), res.code == 2);
                    return;
                }

                if (ConfirmWrite(action, res.text))
                    RunBusy($"Running {action}", () =>
                    {
                        int code = InvokeCmd(action, opts);
                        if (code == 0)
                        {
                            var view = SaveEngine.ListGrids(_currentSave, _currentMasterFile);
                            if (IsHandleCreated) BeginInvoke(new Action<GridListView>(ApplyGridView), view);
                        }
                    });
                else
                {
                    SetStatus("Ready");
                    AppendLog($"Cancelled '{action}'; nothing was written.", false);
                    EditLog.Record(_currentSave, $"cancelled: {action} — nothing was written");
                }
            }));
        });
    }

    private void RequestClearDebugFlag(Options opts)
    {
        bool? flag = SaveEngine.ReadDebugFlag(_currentSave);
        if (flag != true)
        {
            AppendLog(flag == false
                ? "Debug-menu flag is already false; nothing to do."
                : "No .container-info found; nothing to clear.", false);
            return;
        }

        if (opts.DryRun)
        {
            RunBusy("clear-debug-flag (dry run)", () => SaveEngine.ClearDebugFlag(_currentSave, true));
            return;
        }

        string bak = Path.Combine(_currentSave, ".backups");
        var r = MessageBox.Show(this,
            $"The debug-menu flag is currently SET in .container-info.\n\n" +
            $"Clearing it writes a new .container-info; a backup of the current one is saved to:\n{bak}\n\nProceed?",
            "Confirm clear debug flag",
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (r != DialogResult.Yes)
        {
            AppendLog("Cancelled clear-debug-flag; nothing was written.", false);
            EditLog.Record(_currentSave, "cancelled: clear-debug-flag — nothing was written");
            return;
        }

        RunBusy("clear-debug-flag", () =>
        {
            SaveEngine.ClearDebugFlag(_currentSave, false);
            if (IsHandleCreated) BeginInvoke(new Action(UpdateDebugFlagLabel));
        });
    }

    private int InvokeCmd(string action, Options o)
    {
        switch (action)
        {
            case "delete": return SaveEngine.CmdDelete(_currentSave, o);
            case "move": return SaveEngine.CmdMove(_currentSave, o);
            case "power-off": return SaveEngine.CmdPowerOff(_currentSave, o);
            case "detectors-off": return SaveEngine.CmdDetectorsOff(_currentSave, o);
            default: return 1;
        }
    }

    // ---------------------------------------------------------------- options building

    private Options BuildOptions(string action)
    {
        var o = new Options { DryRun = _chkDryRun.Checked, MasterFile = _currentMasterFile };

        if (action == "clear-debug-flag") return o;

        o.Debris = _chkDebris.Checked;

        if (o.Debris)
        {
            // Debris PCU threshold must be an integer in 1..(DebrisPcuCap-1).
            if (!TryInt(_txtDebrisPcu, out int debrisPcu) || !PcuTable.IsValidDebrisPcu(debrisPcu))
            {
                CoreEnv.Error($"Debris: PCU threshold must be a whole number from 1 to {PcuTable.DebrisPcuCap - 1} (got '{_txtDebrisPcu.Text.Trim()}').");
                return null;
            }
            o.DebrisPcu = debrisPcu;
        }

        if (action == "move")
        {
            if (_rbMoveFixed.Checked)
            {
                if (!TryDouble(_txtMoveX, out double x) || !TryDouble(_txtMoveY, out double y) || !TryDouble(_txtMoveZ, out double z))
                {
                    CoreEnv.Error("Move (fixed): enter valid numeric X, Y and Z coordinates.");
                    return null;
                }
                o.To = new WorldPos(x, y, z);
            }
            else if (_rbMoveSpread.Checked)
            {
                if (!TryDouble(_txtMoveRadius, out double radius) || radius <= 0)
                {
                    CoreEnv.Error("Move (spread): enter a positive radius in meters.");
                    return null;
                }
                o.NearPlayerM = radius;
            }
            else
            {
                CoreEnv.Error("Move: choose a target mode (fixed coordinates or spread around player).");
                return null;
            }
        }

        if (_rbAll.Checked)
        {
            o.All = true;
        }
        else if (_rbBeyond.Checked)
        {
            if (!TryDouble(_txtValue, out double km) || km <= 0)
            {
                CoreEnv.Error("Beyond: enter a positive distance in kilometers.");
                return null;
            }
            o.BeyondKm = km;
        }
        else if (_rbBelow.Checked)
        {
            if (!TryInt(_txtValue, out int blocks) || blocks <= 0)
            {
                CoreEnv.Error("Below: enter a positive block-count threshold.");
                return null;
            }
            o.BelowBlocks = blocks;
        }
        else if (_rbIds.Checked)
        {
            var ids = _txtIds.Text.Split(',', ';', '\n')
                .Select(t => t.Trim())
                .Where(t => t.Length > 0)
                .ToList();
            if (ids.Count == 0)
            {
                CoreEnv.Error("By object ID: enter at least one object ID (builder # from the grid list, or a debug name).");
                return null;
            }
            o.Ids = ids;
        }
        else if (_rbSelection.Checked)
        {
            var ids = new List<string>();
            foreach (ListViewItem item in _lvGrids.SelectedItems)
                if (item.Tag is GridRow row) ids.Add(row.Index.ToString());
            if (ids.Count == 0)
            {
                CoreEnv.Error("Selected row(s): click at least one row in the grid list first.");
                return null;
            }
            o.Ids = ids;
        }
        else if (_rbName.Checked)
        {
            var names = _txtNames.Text.Split(',', ';', '\n')
                .Select(t => t.Trim())
                .Where(t => t.Length > 0)
                .ToList();
            if (names.Count == 0)
            {
                CoreEnv.Error("By name: enter at least one name fragment.");
                return null;
            }
            o.Names = names;
        }
        else
        {
            CoreEnv.Error("Choose a selection mode (All / Beyond / Below / By object ID / Selected row(s) / By name).");
            return null;
        }

        return o;
    }

    private static Options CloneOptions(Options o) => new Options
    {
        Names = o.Names,
        Ids = o.Ids,
        BeyondKm = o.BeyondKm,
        BelowBlocks = o.BelowBlocks,
        BelowPcuAlias = o.BelowPcuAlias,
        NearPlayerM = o.NearPlayerM,
        To = o.To,
        All = o.All,
        DryRun = o.DryRun,
        Debris = o.Debris,
        DebrisPcu = o.DebrisPcu,
        GameDir = o.GameDir,
        MasterFile = o.MasterFile,
        SubsaveArg = o.SubsaveArg,
    };

    private static bool TryDouble(TextBox tb, out double v) =>
        double.TryParse(tb.Text.Trim(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out v);

    private static bool TryInt(TextBox tb, out int v) => int.TryParse(tb.Text.Trim(), out v);

    // ---------------------------------------------------------------- confirmation / capture

    private bool ConfirmWrite(string action, string preview)
    {
        string summary = Summarize(preview);
        string target = SaveEngine.MasterPath(_currentSave, _currentMasterFile);
        string bak = Path.Combine(Path.GetDirectoryName(target) ?? _currentSave, ".backups");
        string subNote = string.IsNullOrEmpty(_currentMasterFile)
            ? ""
            : $"\n\nNOTE: you are editing the sub-save '{Path.GetFileName(_currentMasterFile)}', not the current master.\n" +
              "The game will not load this file unless you restore it yourself.";
        string text =
            $"About to run '{action}' on:\n{target}\n\n" +
            $"{summary}\n\n" +
            $"A timestamped backup of the target file is written to:\n{bak}\n\n" +
            $"Ownership guard: non-player grids are never modified." +
            subNote +
            $"\n\nEvery operation is recorded in:\n{EditLog.PathFor(_currentSave)}\n\n" +
            $"Proceed?";
        var r = MessageBox.Show(this, text, $"Confirm {action}",
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        return r == DialogResult.Yes;
    }

    private static string Summarize(string preview)
    {
        var keys = new[]
        {
            "selected grids:", "entities to remove:", "summary:", "small debris",
            "non-player grids skipped", "REFUSED", "REFUSING", "no grids matched",
            "nothing left to act on", "[dry-run]", "move requires",
        };
        var lines = preview.Split('\n')
            .Where(l => keys.Any(k => l.Contains(k, StringComparison.OrdinalIgnoreCase)))
            .Select(l => l.TrimEnd())
            .ToList();
        if (lines.Count > 25)
            lines = lines.GetRange(0, 25).Concat(new[] { $"... ({lines.Count - 25} more lines)" }).ToList();
        return lines.Count > 0 ? string.Join("\n", lines) : "(no summary lines)";
    }

    private static (int code, string text) CaptureOutput(Func<int> work)
    {
        var sb = new StringBuilder();
        var info = CoreEnv.Info;
        var err = CoreEnv.Error;
        CoreEnv.Info = s => { lock (sb) sb.AppendLine(s); };
        CoreEnv.Error = s => { lock (sb) sb.AppendLine("[ERROR] " + s); };
        int code;
        try
        {
            code = work();
        }
        finally
        {
            CoreEnv.Info = info;
            CoreEnv.Error = err;
        }
        return (code, sb.ToString());
    }

    // ---------------------------------------------------------------- busy / status / log

    private void RunBusy(string label, Action work)
    {
        if (_busy) return;
        _busy = true;
        SetBusy(true);
        SetStatus(label);
        Task.Run(() =>
        {
            try
            {
                work();
            }
            catch (Exception ex)
            {
                CoreEnv.Error("UNEXPECTED ERROR: " + ex.Message);
            }
            finally
            {
                if (IsHandleCreated)
                    BeginInvoke(new Action(() =>
                    {
                        _busy = false;
                        SetBusy(false);
                        SetStatus("Ready");
                    }));
                else
                    _busy = false;
            }
        });
    }

    private void SetBusy(bool busy)
    {
        foreach (var b in _busyButtons)
            b.Enabled = !busy;
    }

    private void SetStatus(string s)
    {
        if (_lblStatus.IsHandleCreated && _lblStatus.InvokeRequired)
            _lblStatus.BeginInvoke(new Action<string>(SetStatus), s);
        else
            _lblStatus.Text = s;
    }

    private void AppendLog(string msg, bool isError)
    {
        if (!_txtLog.IsHandleCreated)
        {
            // Window handle does not exist yet (e.g. during construction):
            // buffer the line and flush it in OnShown.
            _pendingLogs.Add((msg, isError));
            return;
        }
        if (_txtLog.InvokeRequired)
        {
            _txtLog.BeginInvoke(new Action<string, bool>(AppendLog), msg, isError);
            return;
        }
        WriteLogLine(msg, isError);
    }

    private void WriteLogLine(string msg, bool isError)
    {
        _txtLog.SelectionStart = _txtLog.TextLength;
        _txtLog.SelectionLength = 0;
        _txtLog.SelectionColor = isError ? Color.Firebrick : Color.Black;
        _txtLog.AppendText(msg + Environment.NewLine);
        _txtLog.ScrollToCaret();
    }
}