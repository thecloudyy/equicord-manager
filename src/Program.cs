using System;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("Equicord Manager")]
[assembly: AssemblyProduct("Equicord Manager")]
[assembly: AssemblyVersion("2.1.0.0")]
[assembly: AssemblyFileVersion("2.1.0.0")]

namespace EquicordManager
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
            AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool created;
            using (var instance = new Mutex(false, @"Local\EquicordManager_UI", out created))
            {
                if (!created) { MessageBox.Show("Equicord Manager is already running."); return; }
                try { Application.Run(new Window(Settings.Load(Settings.FileName))); }
                catch (Exception ex) { MessageBox.Show(ex.Message, "Equicord Manager"); }
            }
        }
    }
}
