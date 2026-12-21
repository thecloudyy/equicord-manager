using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace EquicordManager
{
    sealed partial class Window
    {
        string lastSource;

        void BulkAdd(string source)
        {
            using (var dialog = CreateBulkDialog(source ?? lastSource))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                var selected = (PluginChoice[])dialog.Tag;
                lastSource = Path.GetDirectoryName(selected[0].Path);
                filter.Clear();
                Run(job => job.ImportBatch(selected));
            }
        }

        internal Form CreateBulkDialog(string initial)
        {
            var dialog = new Form { Text = "Bulk add plugins", StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog, ShowInTaskbar = false, MaximizeBox = false,
                MinimizeBox = false, Font = Font, Icon = Icon, BackColor = Canvas, ForeColor = Color.White,
                AutoScroll = true, ClientSize = new Size(598,482) };
            dialog.SuspendLayout();
            dialog.AutoScaleDimensions = new SizeF(96,96);
            dialog.AutoScaleMode = AutoScaleMode.Dpi;
            Caption(dialog,"Choose a plugin collection",17,11,558,33,13,Color.White,true);
            Caption(dialog,"Paste a folder path or browse. Each plugin needs its own folder with index.ts or index.tsx.",
                    18,44,562,25,9,Soft);
            var input = Place(dialog,new TextBox { BackColor = PanelColor, ForeColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle, Font = new Font("Segoe UI",10) },20,81,372,27);
            var preview = Place(dialog,new ListView { View = View.Details, HeaderStyle = ColumnHeaderStyle.None,
                CheckBoxes = true, MultiSelect = false, FullRowSelect = true, HideSelection = false,
                BackColor = PanelColor, ForeColor = Color.White, BorderStyle = BorderStyle.None,
                Font = new Font("Segoe UI",10) },20,164,558,212);
            preview.Columns.Add("Plugin");
            preview.Columns.Add("Status");
            var info = Caption(dialog,"",20,164,558,212,10,Soft);
            info.BackColor = PanelColor;
            info.TextAlign = ContentAlignment.MiddleCenter;
            info.BringToFront();
            var count = Caption(dialog,"",17,120,252,33,10,Color.White,true);
            var hint = Caption(dialog,"",17,380,562,34,9,Soft);
            bool changing = false;
            Action<int> select = mode => {
                changing = true;
                try
                {
                    foreach (ListViewItem row in preview.Items)
                        row.Checked = mode == 1 || (mode == 2 && !((PluginChoice)row.Tag).Existing);
                }
                finally { changing = false; }
            };
            Func<PluginChoice[]> selected = () => preview.CheckedItems.Cast<ListViewItem>()
                .Select(row => (PluginChoice)row.Tag).ToArray();
            var import = ActionButton(dialog,"Import selected",421,425,157,38,() => {
                var choices = selected();
                int existing = choices.Count(p => p.Existing);
                if (choices.Length == 0) return;
                if (existing > 0 && MessageBox.Show(dialog,
                    "Replace " + existing + " existing plugin folder(s)? Local edits in those folders will be lost.",
                    "Replace plugins",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                dialog.Tag = choices;
                dialog.DialogResult = DialogResult.OK;
            });
            import.BackColor = Accent;
            dialog.CancelButton = ActionButton(dialog,"Cancel",313,425,99,38,() => dialog.DialogResult = DialogResult.Cancel);
            Action updateSelection = () => {
                if (changing) return;
                int total = preview.Items.Count;
                var choices = selected();
                int existing = choices.Count(p => p.Existing);
                count.Text = choices.Length + " of " + total + " selected";
                import.Enabled = choices.Length > 0;
                hint.Text = existing > 0 ? existing + " existing plugin folder(s) will be replaced. Review before importing."
                    : "Only import plugins you trust. Existing folders are skipped unless selected.";
                hint.ForeColor = existing > 0 ? Amber : Soft;
            };
            preview.ItemChecked += delegate { updateSelection(); };
            ActionButton(dialog,"New only",290,121,100,30,() => { select(2); updateSelection(); });
            ActionButton(dialog,"Select all",398,121,96,30,() => { select(1); updateSelection(); });
            ActionButton(dialog,"None",502,121,76,30,() => { select(0); updateSelection(); });

            Action reset = () => {
                preview.Items.Clear();
                info.Text = "Choose a folder to preview its plugins.";
                info.Visible = true;
                updateSelection();
            };
            Action scan = () => {
                reset();
                string path = input.Text.Trim().Trim('"');
                if (path.Length == 0) return;
                try
                {
                    if (!Directory.Exists(path)) { info.Text = "Folder not found. Check the path and scan again."; return; }
                    var choices = PluginBatch.Scan(prefs.eq_dir,path);
                    if (choices.Length == 0)
                    {
                        info.Text = "No plugin folders found. Select the folder that contains your plugins.";
                        return;
                    }
                    changing = true;
                    preview.BeginUpdate();
                    try
                    {
                        foreach (var choice in choices)
                        {
                            var row = new ListViewItem(new[] {choice.Name,choice.Existing ? "Already installed" : "New plugin"}) {
                                Tag = choice, UseItemStyleForSubItems = false, Checked = !choice.Existing
                            };
                            row.SubItems[1].ForeColor = choice.Existing ? Amber : Green;
                            preview.Items.Add(row);
                        }
                    }
                    finally { changing = false; preview.EndUpdate(); }
                    info.Visible = false;
                    updateSelection();
                }
                catch (Exception ex) { info.Text = ex.Message; }
            };
            var scanButton = ActionButton(dialog,"Scan",503,77,75,32,scan);
            dialog.AcceptButton = scanButton;
            ActionButton(dialog,"Browse...",401,77,94,32,() => {
                using (var picker = new FolderBrowserDialog { Description = "Select the folder containing your plugin folders",
                    ShowNewFolderButton = false, SelectedPath = Directory.Exists(input.Text) ? input.Text :
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) })
                {
                    if (picker.ShowDialog(dialog) != DialogResult.OK) return;
                    input.Text = picker.SelectedPath;
                    scan();
                }
            });
            input.TextChanged += delegate { reset(); };
            input.Text = initial ?? "";
            dialog.ResumeLayout(true);
            dialog.Shown += delegate {
                int width = preview.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 4;
                preview.Columns[0].Width = width * 2 / 3;
                preview.Columns[1].Width = width / 3;
                scan();
            };
            return dialog;
        }
    }
}
