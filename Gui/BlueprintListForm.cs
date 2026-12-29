// SE2SaveEditor.Gui - blueprint picker (issue #37 stage 3).
//
// Read-only list of the game's blueprint folders (name/title/blocks/PCU/updated),
// with a button to open the 3D blueprint view for the selected one. Nothing here
// writes to a blueprint; editing is the CLI's job.
using System.Drawing;
using System.Windows.Forms;
using SE2SaveEditor.Core;

namespace SE2SaveEditor.Gui;

internal sealed class BlueprintListForm : Form
{
    private List<BlueprintInfo> _bps = new();
    private ListView _lv;
    private Label _lblStatus;
    private Button _btnView;

    public BlueprintListForm()
    {
        Text = "Blueprints";
        Width = 1000;
        Height = 560;
        MinimumSize = new Size(760, 420);
        StartPosition = FormStartPosition.CenterParent;
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(10, 8, 10, 8) };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));

        var top = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        var btnRefresh = new Button { Text = "Refresh list", AutoSize = true };
        btnRefresh.Click += (_, _) => Reload();
        _btnView = new Button { Text = "3D view", AutoSize = true, Enabled = false };
        _btnView.Click += (_, _) => OpenViewer();
        var btnClose = new Button { Text = "Close", AutoSize = true };
        btnClose.Click += (_, _) => Close();
        top.Controls.Add(btnRefresh);
        top.Controls.Add(_btnView);
        top.Controls.Add(btnClose);
        root.Controls.Add(top, 0, 0);

        _lv = new ListView
        {
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            HideSelection = false,
            Dock = DockStyle.Fill,
        };
        _lv.Columns.Add("Name", 250);
        _lv.Columns.Add("Title", 230);
        _lv.Columns.Add("Blocks", 70);
        _lv.Columns.Add("PCU", 70);
        _lv.Columns.Add("Updated", 130);
        _lv.Columns.Add("UGC", 50);
        _lv.Columns.Add("Grid file", 80);
        _lv.DoubleClick += (_, _) => OpenViewer();
        _lv.SelectedIndexChanged += (_, _) => _btnView.Enabled = _lv.SelectedIndices.Count > 0;
        root.Controls.Add(_lv, 0, 1);

        _lblStatus = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            Text = "Loading...",
        };
        root.Controls.Add(_lblStatus, 0, 2);

        Controls.Add(root);
        Reload();
    }

    private void Reload()
    {
        _lv.BeginUpdate();
        _lv.Items.Clear();
        _bps = BlueprintEngine.ListBlueprints();
        foreach (var bp in _bps)
        {
            var item = new ListViewItem(bp.Name);
            item.SubItems.Add(bp.Title);
            item.SubItems.Add(bp.BlockCount.ToString());
            item.SubItems.Add(bp.Pcu.ToString());
            item.SubItems.Add(bp.UpdatedAt?.ToString("yyyy-MM-dd HH:mm") ?? "?");
            item.SubItems.Add(bp.IsSubscribed ? "yes" : "-");
            item.SubItems.Add(bp.HasGridFile ? "ok" : "missing");
            _lv.Items.Add(item);
        }
        _lv.EndUpdate();
        _btnView.Enabled = _lv.SelectedIndices.Count > 0;
        _lblStatus.Text = $"{_bps.Count} blueprints · {BlueprintEngine.BlueprintsRoot} · " +
                          "double-click or '3D view' opens the viewer (read-only; editing is the CLI's job).";
    }

    private void OpenViewer()
    {
        if (_lv.SelectedIndices.Count == 0) return;
        var bp = _bps[_lv.SelectedIndices[0]];
        try
        {
            using var viewer = new BlueprintViewerForm(bp);
            viewer.ShowDialog(this);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Blueprint view",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}