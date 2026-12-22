// SE2SaveEditor.Gui — entry point.
//
// Optional argument: a save directory (must contain savegame.vrb). When given, the GUI
// selects that save and loads its grid list on startup (read-only; nothing is written).
using System.IO;
using System.Windows.Forms;
using SE2SaveEditor.Core;

namespace SE2SaveEditor.Gui;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        CoreEnv.Initialize();

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        var form = new MainForm();
        if (args.Length > 0 && Directory.Exists(args[0]) && File.Exists(Path.Combine(args[0], "savegame.vrb")))
            form.AutoLoadSave(args[0]);

        Application.Run(form);
    }
}