// SE2SaveEditor.Gui — grid contents window, opened by double-clicking a grid row.
//
// Read-only view: per-block-type breakdown of one grid via SaveEngine.ListGridBlocks
// (block type | qty | PCU/unit | total PCU | powered on/off/unknown). Never writes.
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using SE2SaveEditor.Core;

namespace SE2SaveEditor.Gui;

internal sealed class GridContentsForm : Form
{
    private readonly string _saveDir;
    private readonly string _gridIndex;
    private readonly string _gridName;
    private readonly string _masterFile;
    private readonly ListView _lv;
    private readonly Label _lblHeader;

    public GridContentsForm(string saveDir, int index, string name, string masterFile = null)
    {
        _saveDir = saveDir;
        _gridIndex = index.ToString();
        _gridName = name;
        _masterFile = masterFile;
        Text = "Grid contents";
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(760, 480);
        ClientSize = new Size(880, 540);

        _lblHeader = new Label
        {
            Dock = DockStyle.Top,
            Height = 46,
            AutoEllipsis = true,
            Padding = new Padding(8, 10, 8, 0),
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
        };

        _lv = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            HideSelection = false,
        };
        _lv.Columns.Add("Block type", 340);
        _lv.Columns.Add("Qty", 70, HorizontalAlignment.Right);
        _lv.Columns.Add("PCU/unit", 80, HorizontalAlignment.Right);
        _lv.Columns.Add("Total PCU", 90, HorizontalAlignment.Right);
        _lv.Columns.Add("Powered on", 90, HorizontalAlignment.Right);
        _lv.Columns.Add("Powered off", 90, HorizontalAlignment.Right);
        _lv.Columns.Add("Unknown", 80, HorizontalAlignment.Right);

        Controls.Add(_lv);
        Controls.Add(_lblHeader);

        Load += (s, e) => LoadBlocks();
    }

    private void LoadBlocks()
    {
        UseWaitCursor = true;
        try
        {
            var view = SaveEngine.ListGridBlocks(_saveDir, _gridIndex, _masterFile);
            if (!view.Ok && !string.IsNullOrWhiteSpace(_gridName))
                view = SaveEngine.ListGridBlocks(_saveDir, _gridName, _masterFile);   // index may be stale; fall back to name
            if (!view.Ok)
            {
                Text = "Grid contents";
                _lblHeader.Text = $"Could not load grid contents: {view.Error}";
                return;
            }
            Text = string.IsNullOrEmpty(_masterFile)
                ? $"Grid contents - {view.GridName}"
                : $"Grid contents - {view.GridName}  [{Path.GetFileName(_masterFile)}]";
            _lblHeader.Text =
                $"Grid: {view.GridName}   owner: {view.Owner}{(view.IsPlayer ? " (player)" : "")}   " +
                $"blocks: {view.Blocks}   PCU: {view.Pcu}   subgrids: {view.Subgrids}   " +
                $"power: {(view.Powered.HasValue ? (view.Powered.Value ? "on" : "off") : "?")}";

            _lv.Items.Clear();
            foreach (var r in view.Rows)
            {
                var item = new ListViewItem(r.BlockType);
                item.SubItems.Add(r.Qty.ToString());
                item.SubItems.Add(r.PcuPerUnit.ToString());
                item.SubItems.Add(r.TotalPcu.ToString());
                item.SubItems.Add(r.PoweredOn.ToString());
                item.SubItems.Add(r.PoweredOff.ToString());
                item.SubItems.Add(r.PoweredUnknown.ToString());
                _lv.Items.Add(item);
            }
            if (view.Rows.Count == 0)
                _lblHeader.Text += "   (no block entities found)";
        }
        finally
        {
            UseWaitCursor = false;
        }
    }
}