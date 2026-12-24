using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace EquicordManager
{
    sealed partial class Window : Form
    {
        static readonly Color Canvas = Color.FromArgb(24, 25, 31), PanelColor = Color.FromArgb(36, 38, 47),
            Subtle = Color.FromArgb(54, 57, 70), Accent = Color.FromArgb(88, 101, 242),
            Soft = Color.FromArgb(178, 184, 201), Green = Color.FromArgb(107, 222, 175),
            Amber = Color.FromArgb(255, 196, 112);
        readonly Settings prefs;
        readonly Panel setup, plugins;
        readonly Label folder, badge, title, version, status, empty;
        readonly Button update, cancel, remove, open;
        readonly TextBox filter, output;
        readonly ListView list;
        readonly ComboBox channel;
        readonly ProgressBar progress;
        readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        CancellationTokenSource current;
        string remote;
        string[] names = new string[0];
        readonly bool persist;
        readonly ToolTip tooltip = new ToolTip();

        T Place<T>(Control parent, T child, int x, int y, int w, int h) where T : Control
        {
            child.SetBounds(x, y, w, h);
            parent.Controls.Add(child);
            return child;
        }

        Label Caption(Control parent, string text, int x, int y, int w, int h, float size, Color color, bool bold = false)
        {
            return Place(parent, new Label { Text = text, AutoEllipsis = true, ForeColor = color, UseMnemonic = false,
                TextAlign = ContentAlignment.MiddleLeft, Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular) }, x,y,w,h);
        }

        Button ActionButton(Control parent, string text, int x, int y, int w, int h, Action action)
        {
            var button = Place(parent, new Button { Text = text, FlatStyle = FlatStyle.Flat, BackColor = Subtle,
                ForeColor = Color.White, Cursor = Cursors.Hand, UseVisualStyleBackColor = false }, x,y,w,h);
            button.FlatAppearance.BorderSize = 0;
            button.Click += delegate {
                try { action(); }
                catch (Exception ex) { Error(ex.Message); }
            };
            return button;
        }

        internal Window(Settings settings, bool live = true)
        {
            prefs = settings;
            persist = live;
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96,96);
            AutoScaleMode = AutoScaleMode.Dpi;
            DoubleBuffered = true;
            Text = "Equicord Manager v" + Program.AppVersion;
            ClientSize = new Size(748, 614);
            StartPosition = FormStartPosition.CenterScreen;
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Font = new Font("Segoe UI", 9.5f);
            ForeColor = Color.White;
            BackColor = Canvas;
            AutoScroll = true;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;

            Place(this, new PictureBox { Image = Icon.ToBitmap(), SizeMode = PictureBoxSizeMode.Zoom }, 21,16,40,40);
            Caption(this, "Equicord Manager", 70,10,303,36,16,Color.White,true);
            version = Caption(this, "", 71,42,395,20,9,Soft);
            badge = Caption(this, "", 476,18,250,36,10,Green,true);
            badge.TextAlign = ContentAlignment.MiddleRight;

            setup = Place(this, new Panel { BackColor = PanelColor }, 22,76,704,158);
            folder = Caption(setup, "", 14,10,505,32,10,Soft);
            ActionButton(setup,"Change",526,10,84,30,ChangeFolder);
            ActionButton(setup,"Open",618,10,70,30,() => Explore(prefs.eq_dir));
            var apply = ActionButton(setup,"Build && Apply to Discord",16,53,430,46,() =>
                Run(job => job.Manage(prefs.branch,false,false), "Applied Equicord"));
            apply.BackColor = Accent;
            apply.Font = new Font("Segoe UI", 11, FontStyle.Bold);
            Caption(setup, "Channel",465,56,77,40,10,Soft);
            channel = Place(setup, new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = Subtle, ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI",10) },543,63,145,30);
            channel.Items.AddRange(Settings.Branches);
            channel.SelectedItem = prefs.branch;
            channel.SelectedIndexChanged += delegate { prefs.branch = (string)channel.SelectedItem; Save(); };
            update = ActionButton(setup, "Download",16,110,188,33,Download);
            ActionButton(setup,"Build only",212,110,127,33,() => Run(job => job.Build(false,true),"Build complete"));
            ActionButton(setup,"Restart Discord",347,110,182,33,() =>
                Run(job => job.Manage(prefs.branch,false,true),"Discord restarted"));
            var undo = ActionButton(setup,"Uninject",537,110,151,33,() => {
                if (Confirm("Remove Equicord from Discord (" + prefs.branch + ") and restart Discord?"))
                    Run(job => job.Manage(prefs.branch,true,false),"Equicord removed");
            });
            undo.ForeColor = Color.FromArgb(255,163,169);

            plugins = Place(this, new Panel { BackColor = PanelColor },22,248,704,212);
            title = Caption(plugins,"User plugins",13,8,206,38,12,Color.White,true);
            Caption(plugins,"Filter",230,10,44,34,9,Soft);
            filter = Place(plugins,new TextBox { BackColor = Canvas, ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle },276,16,174,26);
            filter.TextChanged += delegate { RenderPlugins(); };
            ActionButton(plugins,"Refresh",461,12,91,30,RefreshState);
            var add = ActionButton(plugins,"+  Add plugin",561,12,127,30,AddMenu);
            add.BackColor = Accent;
            list = Place(plugins, new ListView { View = View.Details, HeaderStyle = ColumnHeaderStyle.None, MultiSelect = false,
                FullRowSelect = true, HideSelection = false, BackColor = Canvas, ForeColor = Color.White, BorderStyle = BorderStyle.None,
                Font = new Font("Segoe UI", 10), ShowItemToolTips = true },16,54,672,101);
            list.Columns.Add("Plugin");
            list.Columns.Add("Entry point");
            list.SizeChanged += delegate { SizeColumns(); };
            list.SelectedIndexChanged += delegate { Selection(); };
            list.DoubleClick += delegate { OpenSelected(); };
            empty = Caption(plugins,"",16,54,672,101,10,Soft);
            empty.TextAlign = ContentAlignment.MiddleCenter;
            empty.BackColor = Canvas;
            empty.BringToFront();
            ActionButton(plugins,"Open plugins folder",16,167,169,31,() => { Workspace.CheckRoot(prefs.eq_dir); Explore(PluginDir); });
            ActionButton(plugins,"New plugin",193,167,116,31,CreatePlugin);
            ActionButton(plugins,"Bulk add",317,167,95,31,() => BulkAdd(null)).BackColor = Accent;
            open = ActionButton(plugins,"Open selected",420,167,146,31,OpenSelected);
            remove = ActionButton(plugins,"Remove",574,167,114,31,Remove);
            remove.ForeColor = undo.ForeColor;

            status = Caption(this,"Ready",20,470,407,31,9.5f,Soft);
            cancel = ActionButton(this,"Cancel",439,470,86,29,() => {
                if (current != null) { status.Text = "Cancelling..."; current.Cancel(); cancel.Enabled = false; }
            });
            cancel.Enabled = false;
            ActionButton(this,"Copy log",533,470,100,29,() => { if (output.TextLength > 0) Clipboard.SetText(output.Text); });
            ActionButton(this,"Clear",641,470,85,29,() => output.Clear());
            progress = Place(this, new ProgressBar { Visible = false },22,505,704,4);
            output = Place(this, new TextBox { BackColor = Color.FromArgb(17,18,23), ForeColor = Soft, Multiline = true,
                ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, Font = new Font("Consolas",9) },22,515,704,82);
            ResumeLayout(true);
            SizeColumns();
            RefreshState();
            Shown += delegate {
                var bounds = Screen.FromControl(this).WorkingArea;
                if (Height > bounds.Height) { Top = bounds.Top; Height = bounds.Height; Width += SystemInformation.VerticalScrollBarWidth; }
                if (live) CheckVersion();
            };
            FormClosing += (sender,e) => {
                if (current != null) { e.Cancel = true; status.Text = "Cancel the running task first."; }
                else lifetime.Cancel();
            };
            Disposed += delegate { tooltip.Dispose(); lifetime.Dispose(); };
        }

        string PluginDir { get { return Workspace.Plugins(prefs.eq_dir); } }
        string Selected { get { return list.SelectedItems.Count == 0 ? null : list.SelectedItems[0].Text; } }

        void SizeColumns()
        {
            int width = Math.Max(100, list.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 4);
            list.Columns[0].Width = width * 2 / 3;
            list.Columns[1].Width = width / 3;
        }

        void Selection() { open.Enabled = remove.Enabled = Selected != null; }

        void Save()
        {
            if (!persist) return;
            try { prefs.Save(Settings.FileName); }
            catch (Exception ex) { Log("Could not save preferences. " + ex.Message); }
        }

        async void CheckVersion()
        {
            try
            {
                var job = new Job(prefs.eq_dir,lifetime.Token,Log,Report);
                remote = await Task.Run(() => Workspace.Field(job.Text("https://raw.githubusercontent.com/Equicord/Equicord/main/package.json"),"version"));
                if (!IsDisposed) UpdateBadge();
            }
            catch (Exception) { if (!IsDisposed) Log("Could not check upstream version. Local builds are still available."); }
        }

        void UpdateBadge()
        {
            string local = Workspace.VersionAt(prefs.eq_dir);
            bool newer = Workspace.Newer(remote, local);
            bool built = File.Exists(Path.Combine(prefs.eq_dir,@"dist\desktop\patcher.js"));
            string prefix = "Manager v" + Program.AppVersion + "  \u00B7  ";
            version.Text = prefix + (local != null ? "Equicord " + local : remote == null ? "Discord desktop" : "Latest Equicord " + remote);
            badge.Text = newer ? "Update available   " + remote : local == null ? "Not downloaded" : built ? "Built" : "Ready to build";
            badge.ForeColor = newer || local == null ? Amber : Green;
            update.Text = local == null ? "Download Equicord" : "Update from GitHub";
        }

        internal void RefreshState()
        {
            folder.Text = prefs.eq_dir;
            tooltip.SetToolTip(folder, prefs.eq_dir);
            UpdateBadge();
            try
            {
                names = Directory.Exists(PluginDir) ? Directory.GetDirectories(PluginDir)
                    .Select(Path.GetFileName).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray() : new string[0];
            }
            catch (Exception ex) { names = new string[0]; Log(ex.Message); }
            RenderPlugins();
        }

        void RenderPlugins()
        {
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                title.Text = "User plugins   " + names.Length;
                foreach (string name in names)
                {
                    if (name.IndexOf(filter.Text, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    bool ok = Workspace.Entry(Path.Combine(PluginDir,name));
                    bool shared = !ok && name.StartsWith("_");
                    var item = new ListViewItem(new[] { name, ok ? "Entry found" : shared ? "Shared library" : "Missing index.ts / .tsx" });
                    item.ToolTipText = name;
                    item.UseItemStyleForSubItems = false;
                    item.SubItems[1].ForeColor = ok ? Green : shared ? Soft : Amber;
                    list.Items.Add(item);
                }
                empty.Text = names.Length == 0 ? "Add a trusted plugin from a folder, ZIP file or GitHub." : "No matching plugins.";
                empty.Visible = list.Items.Count == 0;
            }
            finally { list.EndUpdate(); }
            Selection();
        }

        void Log(string line)
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (InvokeRequired) { BeginInvoke(new Action<string>(Log), line); return; }
            if (output.TextLength > 65536) output.Text = output.Text.Substring(output.TextLength - 32768);
            output.AppendText(line + Environment.NewLine);
        }

        void Report(string text, int value)
        {
            if (IsDisposed || !IsHandleCreated) return;
            Action apply = () => {
                if (IsDisposed) return;
                status.Text = text;
                progress.Style = value < 0 ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
                if (value >= 0) progress.Value = Math.Max(0, Math.Min(100, value));
            };
            if (InvokeRequired) BeginInvoke(apply); else apply();
        }

        void Error(string message)
        {
            Log(message);
            MessageBox.Show(this, message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        bool Confirm(string text)
        {
            if (InvokeRequired) return (bool)Invoke(new Func<string,bool>(Confirm),text);
            return MessageBox.Show(this,text,Text,MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        void Run(Action<Job> action, string success)
        {
            Run(job => { action(job); return success; });
        }

        async void Run(Func<Job,string> action)
        {
            if (current != null) return;
            current = new CancellationTokenSource();
            setup.Enabled = plugins.Enabled = false;
            cancel.Enabled = progress.Visible = true;
            progress.Style = ProgressBarStyle.Marquee;
            status.Text = "Working...";
            try
            {
                var job = new Job(prefs.eq_dir,current.Token,Log,Report);
                string success = await Task.Run(() => action(job));
                status.Text = success;
                Log(success);
            }
            catch (Exception ex)
            {
                if (current.IsCancellationRequested || ex is OperationCanceledException) status.Text = "Cancelled";
                else { status.Text = "Task failed"; Error(ex.Message); }
            }
            finally
            {
                current.Dispose();
                current = null;
                setup.Enabled = plugins.Enabled = true;
                progress.Visible = cancel.Enabled = false;
                progress.Style = ProgressBarStyle.Continuous;
                RefreshState();
            }
        }

        void Download()
        {
            if (Workspace.VersionAt(prefs.eq_dir) != null && !Confirm("Replace Equicord source files with the latest GitHub version? Your user plugins stay in place. Other local source changes may be lost.")) return;
            Run(job => job.Build(true,false),"Source and dependencies ready");
        }

        void OpenSelected()
        {
            string name = Selected;
            if (name == null) return;
            string path = Path.Combine(PluginDir, name);
            if (!Directory.Exists(path)) { RefreshState(); throw new IOException("Plugin folder '" + name + "' no longer exists."); }
            Explore(path);
        }

        static void Explore(string folder)
        {
            Directory.CreateDirectory(folder);
            var process = Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
            if (process != null) process.Dispose();
        }

        void ChangeFolder()
        {
            using (var dialog = new FolderBrowserDialog { Description = "Select an empty folder or your Equicord installation", SelectedPath = prefs.eq_dir })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                Workspace.CheckRoot(dialog.SelectedPath);
                prefs.eq_dir = dialog.SelectedPath;
                Save();
                RefreshState();
            }
        }

        bool Replace(string name) { return Confirm("'" + name + "' is already installed. Uninstall it and add the new one?"); }

        void AddMenu()
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("From folder...", null, delegate {
                using (var dialog = new FolderBrowserDialog { Description = "Choose a trusted plugin folder" })
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    string source = dialog.SelectedPath;
                    if (!Workspace.Entry(source))
                    {
                        BulkAdd(source);
                        return;
                    }
                    Run(job => job.ImportFolder(source, Replace),"Plugin added");
                }
            });
            menu.Items.Add("Bulk add from folder...", null, delegate { BulkAdd(null); });
            menu.Items.Add("From ZIP file...", null, delegate {
                using (var dialog = new OpenFileDialog { Filter = "Plugin archive|*.zip" })
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    string file = dialog.FileName;
                    Run(job => job.Import(file,false,Replace),"Plugin imported");
                }
            });
            menu.Items.Add("From GitHub...", null, delegate {
                string url = Ask("Import a trusted GitHub repository", "https://github.com/owner/plugin");
                if (url != null) Run(job => job.Import(url,true,Replace),"GitHub plugin imported");
            });
            menu.Closed += delegate { BeginInvoke(new Action(menu.Dispose)); };
            menu.Show(Cursor.Position);
        }

        void CreatePlugin()
        {
            string name = Ask("New plugin name", "myPlugin");
            if (name == null) return;
            Workspace.Add(prefs.eq_dir,name,null,null,CancellationToken.None);
            RefreshState();
            Explore(Path.Combine(PluginDir,name));
        }

        void Remove()
        {
            string name = Selected;
            if (name != null && Confirm("Permanently remove the user plugin '" + name + "'?"))
                Run(job => Workspace.Remove(prefs.eq_dir,name),"Plugin removed");
        }

        string Ask(string title, string example)
        {
            using (var dialog = new Form { Text = title, StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false,
                ClientSize = new Size(430,118), FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false,
                MinimizeBox = false, Font = Font, BackColor = PanelColor, ForeColor = Color.White })
            {
                var input = Place(dialog,new TextBox { Text = example, BackColor = Canvas, ForeColor = Color.White },16,20,398,28);
                input.SelectAll();
                dialog.AcceptButton = ActionButton(dialog,"Continue",297,64,117,35,() => dialog.DialogResult = DialogResult.OK);
                dialog.CancelButton = ActionButton(dialog,"Cancel",186,64,103,35,() => dialog.DialogResult = DialogResult.Cancel);
                return dialog.ShowDialog(this) == DialogResult.OK && !String.IsNullOrWhiteSpace(input.Text) ? input.Text.Trim() : null;
            }
        }
    }
}
