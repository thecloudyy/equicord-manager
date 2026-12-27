using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace EquicordManager
{
    static class Tests
    {
        static int count;
        static void Check(bool pass, string text)
        {
            if (!pass) throw new Exception("Failed: " + text);
            ++count;
        }

        static void Reject<T>(Action action, string name) where T : Exception
        {
            try { action(); }
            catch (T) { Check(true, name); return; }
            throw new Exception("Did not reject " + name);
        }

        static string Write(string folder, string relative, string data = "")
        {
            string path = Path.Combine(folder, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, data);
            return path;
        }

        static void Source(string folder, string version)
        {
            Write(folder, "package.json", "{\"name\":\"equicord\",\"version\":\"" + version + "\"}");
            Write(folder, "pnpm-lock.yaml");
            Write(folder, @"src\main.ts");
            Write(folder, @"packages\types\package.json");
        }

        static void Plugins(string root, string tmp)
        {
            string name;
            Check(Workspace.Github("https://github.com/owner/my-plugin.git", out name) ==
                "https://codeload.github.com/owner/my-plugin/zip/HEAD" && name == "my-plugin","default branch");
            Check(Workspace.Github("github.com/owner/test/tree/feature/b",out name).EndsWith("/refs/heads/feature/b"),"branch");
            Reject<ArgumentException>(() => Workspace.Github("https://example.com/a/b",out name),"other hosts");
            foreach (var value in new[] {"..","con","test.","../demo","a:b","x\\y","LPT1.ts",""})
                Reject<ArgumentException>(() => Workspace.ValidName(value),value);
            string dir = Workspace.Plugins(root);
            Workspace.Add(root,"Sample",null,null,CancellationToken.None);
            Check(Workspace.Entry(Path.Combine(dir,"Sample")), "starter entry");
            Check(File.ReadAllText(Path.Combine(dir,@"Sample\index.ts")).Contains("name: \"Sample\""),"starter name");
            Reject<IOException>(() => Workspace.Add(root,"Sample",null,null,CancellationToken.None),"duplicate starter");
            string plugin = Path.Combine(tmp,"plugin");
            Write(plugin,"index.tsx","replacement");
            Write(plugin,@"node_modules\ignored.txt");
            Write(dir,@"Sample\stale.ts","old");
            File.SetAttributes(Path.Combine(dir,@"Sample\stale.ts"), FileAttributes.ReadOnly);
            Reject<OperationCanceledException>(() => Workspace.Add(root,"Sample",plugin,n => false,CancellationToken.None),"replacement declined");
            Check(File.Exists(Path.Combine(dir,@"Sample\index.ts")), "keep old plugin");
            string uninstalledName = null;
            Workspace.Add(root,"Sample",plugin,n => true,CancellationToken.None, n => uninstalledName = n);
            Check(uninstalledName == "Sample", "full uninstall callback");
            Check(File.ReadAllText(Path.Combine(dir,@"Sample\index.tsx")) == "replacement","reinstall existing");
            Check(!File.Exists(Path.Combine(dir,@"Sample\index.ts")) && !File.Exists(Path.Combine(dir,@"Sample\stale.ts")), "old plugin files fully removed");
            Check(!Directory.GetDirectories(dir).Any(d => Path.GetFileName(d).Contains(".old-")), "no .old leftovers in userplugins");
            Check(!Directory.Exists(Path.Combine(dir,@"Sample\node_modules")), "skip dependency copy");
            Reject<IOException>(() => Workspace.Add(root,"Sample",root,n => true,CancellationToken.None),"recursive import");
            // A copy that cannot be moved into place must leave the installed plugin as it was.
            string blocked = Path.Combine(dir,"Blocked");
            Write(blocked,"index.ts","installed");
            var stop = new CancellationTokenSource();
            Reject<OperationCanceledException>(() => Workspace.Add(root,"Blocked",plugin,n => { stop.Cancel(); return true; },stop.Token),"cancelled reinstall");
            Check(File.ReadAllText(Path.Combine(blocked,"index.ts")) == "installed","cancelled reinstall keeps the plugin");
            using (File.Open(Path.Combine(blocked,"index.ts"),FileMode.Open,FileAccess.Read,FileShare.Read))
                Reject<IOException>(() => Workspace.Add(root,"Blocked",plugin,n => true,CancellationToken.None),"locked reinstall");
            Check(File.ReadAllText(Path.Combine(blocked,"index.ts")) == "installed","locked reinstall keeps the plugin");
            Workspace.Remove(root,"Blocked");
            string zip = Path.Combine(tmp,"flat.zip");
            ZipFile.CreateFromDirectory(plugin,zip);
            var job = new Job(root,CancellationToken.None,delegate {},delegate {});
            job.Import(zip,false,n => true);
            Check(File.Exists(Path.Combine(dir,@"flat\index.tsx")),"flat ZIP");
            File.SetAttributes(Path.Combine(dir,@"flat\index.tsx"), FileAttributes.ReadOnly);
            Workspace.Remove(root,"flat");
            Check(!Directory.Exists(Path.Combine(dir,"flat")),"remove selected including read-only");
            string wrap = Path.Combine(tmp,"wrapped");
            Write(wrap,@"example-main\index.ts","plugin");
            zip = Path.Combine(tmp,"wrapped.zip");
            ZipFile.CreateFromDirectory(wrap,zip);
            job.Import(zip,false,n => true);
            Check(File.Exists(Path.Combine(dir,@"wrapped\index.ts")),"nested ZIP");
            string bad = Path.Combine(tmp,"escape.zip");
            using (var archive = ZipFile.Open(bad, ZipArchiveMode.Create)) archive.CreateEntry("../escaped");
            Reject<InvalidDataException>(() => Workspace.Extract(bad,Path.Combine(tmp,"invalid"),CancellationToken.None),"path traversal");
            Check(!File.Exists(Path.Combine(tmp,"escaped")),"contained ZIP");
            Reject<OperationCanceledException>(() => Workspace.Extract(zip,Path.Combine(tmp,"cancelled"),new CancellationToken(true)),"cancel extraction");
        }

        static void Updates(string root, string tmp)
        {
            Workspace.CheckRoot(root);
            string stage = Path.Combine(tmp,"source");
            Source(stage,"1.15.22.5");
            Workspace.CommitSource(stage,root,"123456789a");
            Check(Workspace.VersionAt(root) == "1.15.22.5", "version");
            Check(Workspace.Newer("1.15.22.10","1.15.22.5"),"numeric update");
            Check(!Workspace.Newer(null,"1.0.0"),"offline");
            Check(Job.Revision(root) == "123456789a","build revision");
            Write(root,@"src\stale.ts");
            Write(root,@"packages\types\node_modules\keep");
            Write(root,@"dist\Installer\keep");
            Write(root,@"node_modules\keep");
            Source(stage,"1.16.0");
            // Keep an active file handle inside src\userplugins to simulate Explorer/editor locks on src\userplugins.
            using (File.Open(Path.Combine(root,@"src\userplugins\Sample\index.tsx"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                Workspace.CommitSource(stage,root,"abcdef1234");
            }
            Check(File.Exists(Path.Combine(root,@"src\userplugins\Sample\index.tsx")),"preserved plugins with open handle");
            Check(File.Exists(Path.Combine(root,@"packages\types\node_modules\keep")),"workspace dependencies");
            Check(File.Exists(Path.Combine(root,@"node_modules\keep")),"root dependencies");
            Check(File.Exists(Path.Combine(root,@"dist\Installer\keep")),"cached installer");
            Check(!File.Exists(Path.Combine(root,@"src\stale.ts")),"obsolete source");
            Check(!Directory.GetDirectories(root,".eq-backup-*").Any(),"backup cleaned up");
            Reject<InvalidDataException>(() => Workspace.CommitSource(stage,root,"bad"),"malformed source");
            Check(Workspace.VersionAt(root) == "1.16.0","old source after failure");
            Source(stage,"2.0.0");
            Write(stage,@"packages\types\node_modules\collision");
            Reject<IOException>(() => Workspace.CommitSource(stage,root,"badhash"),"interrupted replacement");
            Check(Workspace.VersionAt(root) == "1.16.0" && File.Exists(Path.Combine(root,@"src\userplugins\Sample\index.tsx")),"rollback");
            Reject<IOException>(() => Workspace.CheckRoot(tmp),"unrelated existing directory");
            string interrupted = Path.Combine(tmp, "Interrupted");
            Directory.CreateDirectory(Path.Combine(interrupted, ".eq-0123456789abcdef0123456789abcdef"));
            Workspace.CheckRoot(interrupted);
            Check(true, "allows leftover scratch folder on retry");
        }

        static void Tools(string root, string tmp)
        {
            string path = Write(tmp,"config.json","{\"eq_dir\":\"C:\\\\ProgramData\\\\Equicord\",\"branch\":\"canary\"}");
            var cfg = Settings.Load(path);
            Check(cfg.eq_dir == @"C:\ProgramData\Equicord" && cfg.branch == "canary","original config");
            string damaged = Write(tmp,"damaged.json","{\"eq_dir\":\"C:\\\\bad|path\",\"branch\":\"ptb\"}");
            Check(Settings.Load(damaged).branch == "ptb" && !Settings.Load(damaged).eq_dir.Contains("|"),"damaged folder setting");
            cfg.eq_dir = root;
            cfg.Save(path);
            Check(Settings.Load(path).eq_dir == root,"save settings");
            Write(tmp,@"DiscordPTB\app-1.0.9\DiscordPTB.exe");
            string newest = Write(tmp,@"DiscordPTB\app-1.0.10\DiscordPTB.exe");
            Check(Discord.Find(tmp,"auto").Launcher == newest,"numeric app directory");
            Write(tmp,@"Discord\Update.exe");
            Check(Discord.Find(tmp,"auto").Branch == "stable","auto selection");
            Check(Discord.Find(tmp,"stable").Arguments == "--processStart Discord.exe","launcher arguments");
            Check(Discord.Find(tmp,"ptb").Name == "DiscordPTB", "specific branch");
            Reject<IOException>(() => Discord.Find(tmp,"canary"),"missing channel");
            string versions = "[{\"version\":\"v28.0.0\"},{\"version\":\"v24.4.1\",\"lts\":\"LTS\",\"files\":[\"win-x64-zip\"]}]";
            Check(Job.Lts(versions,"x64") == "v24.4.1","portable LTS with partial entries");
            Reject<InvalidOperationException>(() => Job.Lts(versions,"arm64"),"unsupported architecture");
            var job = new Job(root,CancellationToken.None,delegate {},delegate {});
            var command = job.Command("tool.exe","-install -branch stable",root,true);
            Check(command.EnvironmentVariables["EQUICORD_DIRECTORY"] == Path.Combine(root,@"dist\desktop"),"desktop path");
            Check(command.EnvironmentVariables["EQUICORD_HASH"] == "abcdef1234","revision passed");
            string cmd = Write(tmp,"test tool.cmd","@echo off\r\nexit /b 0\r\n");
            Check(job.Run(job.Command(cmd,"run build",root),"testing"),"cmd shim with spaces");
            var stopped = new Job(root,new CancellationToken(true),delegate {},delegate {});
            Reject<OperationCanceledException>(() => stopped.Run(command,"cancelled"),"cancel before launch");
            using (var token = new CancellationTokenSource())
            {
                string loop = Write(tmp,"cancel.cmd","@echo off\r\n:wait\r\ngoto wait\r\n");
                var active = new Job(root, token.Token, delegate {}, delegate {});
                token.CancelAfter(400);
                Reject<OperationCanceledException>(() => active.Run(active.Command(loop,"",root),"test"),"cancel running tool");
            }
        }

        static void ArchiveBuilds(string tmp)
        {
            string root = Path.Combine(tmp, "no git", "Equicord");
            var job = new Job(root, CancellationToken.None, delegate {}, delegate {});
            Source(root, "1.15.22.5");
            var archive = job.BuildCommand("pnpm.exe");
            Check(archive.EnvironmentVariables["EQUICORD_REMOTE"] == "Equicord/Equicord", "ZIP remote without Git");
            Check(archive.EnvironmentVariables["EQUICORD_HASH"] == "release", "ZIP without revision file");
            Check(archive.EnvironmentVariables["pnpm_config_pm_on_fail"] == "ignore", "suppresses pnpm version mismatch warning");
            Check(archive.EnvironmentVariables["pnpm_config_package_manager_strict"] == "false", "disables strict pnpm packageManager check");
            Check(archive.Arguments == "run build --disable-updater", "ZIP uses manager for updates");
            Write(root, ".equicord_hash", "4e5130f111");
            string shim = Write(tmp, "pnpm.cmd", "@echo off\r\n" +
                "if not \"%EQUICORD_REMOTE%\"==\"Equicord/Equicord\" exit /b 1\r\n" +
                "if not \"%EQUICORD_HASH%\"==\"4e5130f111\" exit /b 2\r\n" +
                "if not \"%*\"==\"run build --disable-updater\" exit /b 3\r\nexit /b 0\r\n");
            Check(job.Run(job.BuildCommand(shim), "ZIP metadata"), "metadata reaches pnpm child");
            string git = Write(root, ".git", "gitdir: ../worktrees/example");
            Check(job.BuildCommand("pnpm.exe").Arguments == "run build", "worktree uses Git updater");
            File.Delete(git);
            Directory.CreateDirectory(git);
            var clone = job.BuildCommand("pnpm.exe");
            Check(clone.Arguments == "run build", "clone uses Git updater");
            Check(clone.EnvironmentVariables["EQUICORD_REMOTE"] == Environment.GetEnvironmentVariable("EQUICORD_REMOTE"),
                  "clone keeps its configured remote");
            Check(clone.EnvironmentVariables["EQUICORD_HASH"] == Environment.GetEnvironmentVariable("EQUICORD_HASH"),
                  "clone keeps its own revision");
        }

        static void BulkPlugins(string tmp)
        {
            string root = Path.Combine(tmp,"Bulk destination");
            string source = Path.Combine(tmp,"My plugins");
            string dest = Workspace.Plugins(root);
            Write(source,@"alpha\index.tsx","alpha");
            Write(source,@"alpha\assets\style.css","css");
            Write(source,@"alpha\node_modules\ignored");
            Write(source,@"beta\index.ts","updated");
            Write(source,@"gamma\index.tsx");
            Write(source,@"unrelated\notes.txt");
            Write(source,@"node_modules\index.ts");
            Write(source,@"alpha\assets\index.ts");
            Write(dest,@"beta\index.ts","original");
            var choices = PluginBatch.Scan(root,source);
            Check(choices.Length == 3, "only direct plugin folders");
            Check(choices[1].Name == "beta" && choices[1].Existing, "existing folder identified");
            Check(choices.Count(c => !c.Existing) == 2, "new plugins selected");
            Reject<IOException>(() => PluginBatch.Scan(root,dest),"source is destination");
            var job = new Job(root,CancellationToken.None,delegate {},delegate {});
            string summary = job.ImportBatch(choices.Where(c => !c.Existing).ToArray());
            Check(summary == "2 added, 0 reinstalled, 0 skipped", "bulk result counts");
            Check(File.ReadAllText(Path.Combine(dest,@"alpha\assets\style.css")) == "css", "nested assets");
            Check(!Directory.Exists(Path.Combine(dest,@"alpha\node_modules")), "dependency folders excluded");
            Check(File.ReadAllText(Path.Combine(dest,@"beta\index.ts")) == "original", "default preserves existing");
            Check(!Directory.Exists(Path.Combine(dest,"My plugins")), "collection is never copied as a plugin");
            Check(File.ReadAllText(Path.Combine(source,@"alpha\index.tsx")) == "alpha", "source intact");
            Write(dest,@"beta\obsolete.ts","stale");
            var logs = new System.Collections.Generic.List<string>();
            var logJob = new Job(root,CancellationToken.None,logs.Add,delegate {});
            Check(logJob.ImportBatch(new[]{choices[1]}) == "0 added, 1 reinstalled, 0 skipped", "explicit reinstall");
            Check(logs.Contains("Uninstalled beta") && logs.Contains("Added beta"), "logs uninstall then add");
            Check(File.ReadAllText(Path.Combine(dest,@"beta\index.ts")) == "updated", "reinstalled contents");
            Check(!File.Exists(Path.Combine(dest,@"beta\obsolete.ts")), "stale file wiped on reinstall");
            Write(dest,@"alpha\index.tsx","local edits");
            Check(job.ImportBatch(new[]{choices[0]}).Contains("1 skipped"), "late collision skipped");
            Check(File.ReadAllText(Path.Combine(dest,@"alpha\index.tsx")) == "local edits","late collision preserved");
            Write(source,@"delta\index.ts");
            Write(source,@"epsilon\index.ts");
            var missing = PluginBatch.Scan(root,source).Where(c => !c.Existing).ToArray();
            File.Delete(Path.Combine(source,@"delta\index.ts"));
            Check(job.ImportBatch(missing).StartsWith("1 added, 0 reinstalled, 1 skipped"),"continue on missing source");
            var cancelled = new Job(root,new CancellationToken(true),delegate {},delegate {});
            Reject<OperationCanceledException>(() => cancelled.ImportBatch(choices),"cancel collection");

            // Shared helper folders (_kit, query-suffixed CSS, transitive helpers, single-folder & multi-plugin ZIP)
            string pack = Path.Combine(tmp,"Shared pack");
            string packRoot = Path.Combine(tmp,"Shared dest");
            Write(pack,@"caseKit\index.tsx","import { ui } from \"../_kit/ui\";\nimport css from \"../_kit/kit.css?managed\";");
            Write(pack,@"caseKit\sub\worker.ts","import { job } from \"../../_kit/job\";");
            Write(pack,@"_kit\ui.tsx","import { helper } from \"../common/helper\";");
            Write(pack,@"_kit\job.ts","export const job = 1;");
            Write(pack,@"_kit\kit.css","body {}");
            Write(pack,@"common\helper.ts","export const helper = 1;");
            Write(pack,@"docs\readme.txt","ignored");
            var packChoices = PluginBatch.Scan(packRoot,pack);
            Check(packChoices.Length == 3, "finds plugin plus _kit and transitive common helper");
            var caseChoice = packChoices.Single(c => c.Name == "caseKit");
            var kitChoice = packChoices.Single(c => c.Name == "_kit");
            var commonChoice = packChoices.Single(c => c.Name == "common");
            Check(!caseChoice.Shared && kitChoice.Shared && commonChoice.Shared, "distinguishes shared folders");
            Check(caseChoice.Requires.Contains("_kit") && kitChoice.Requires.Contains("common"), "tracks sibling dependencies");
            var packJob = new Job(packRoot,CancellationToken.None,delegate {},delegate {});
            Check(packJob.ImportBatch(packChoices) == "3 added, 0 reinstalled, 0 skipped", "imports plugins and shared helpers");
            Check(File.Exists(Path.Combine(Workspace.Plugins(packRoot),@"_kit\ui.tsx")), "_kit copied");
            Check(File.Exists(Path.Combine(Workspace.Plugins(packRoot),@"common\helper.ts")), "transitive helper copied");

            // Single-folder import automatically pulls missing required shared folders
            string singleRoot = Path.Combine(tmp,"Single dest");
            var singleJob = new Job(singleRoot,CancellationToken.None,delegate {},delegate {});
            singleJob.ImportFolder(Path.Combine(pack,"caseKit"), n => true);
            Check(File.Exists(Path.Combine(Workspace.Plugins(singleRoot),@"caseKit\index.tsx")), "single folder plugin added");
            Check(File.Exists(Path.Combine(Workspace.Plugins(singleRoot),@"_kit\ui.tsx")), "single folder pulls _kit");
            Check(File.Exists(Path.Combine(Workspace.Plugins(singleRoot),@"common\helper.ts")), "single folder pulls transitive helper");

            // Multi-plugin ZIP import unpacks individual plugins and shared folders
            string packZip = Path.Combine(tmp,"pack.zip");
            ZipFile.CreateFromDirectory(pack, packZip);
            string zipRoot = Path.Combine(tmp,"Zip dest");
            var zipJob = new Job(zipRoot,CancellationToken.None,delegate {},delegate {});
            zipJob.Import(packZip, false, n => true);
            Check(File.Exists(Path.Combine(Workspace.Plugins(zipRoot),@"caseKit\index.tsx")), "collection ZIP plugin");
            Check(File.Exists(Path.Combine(Workspace.Plugins(zipRoot),@"_kit\job.ts")), "collection ZIP _kit");
        }

        static void Interface(string root)
        {
            Application.EnableVisualStyles();
            using (var window = new Window(new Settings { eq_dir = root, branch = "auto" },false))
            {
                window.StartPosition = FormStartPosition.Manual;
                window.Location = new Point(-20000,-20000);
                window.ShowInTaskbar = false;
                window.Show();
                Application.DoEvents();
                Check(window.Text.Contains("v" + Program.AppVersion), "window title shows app version");
                Check(window.Controls.OfType<Label>().Any(l => l.Text.Contains("Manager v" + Program.AppVersion)), "header shows app version");
                var controls = window.Controls.OfType<Panel>().SelectMany(p => p.Controls.Cast<Control>()).ToArray();
                var list = controls.OfType<ListView>().Single();
                Check(list.Items.Count == 2,"plugin count");
                var filter = controls.OfType<TextBox>().Single();
                filter.Text = "samp";
                Check(list.Items.Count == 1 && list.Items[0].Text == "Sample","filter");
                filter.Text = "";
                Check(controls.OfType<ComboBox>().Single().Items.Count == 4, "channel choices");
                Check(controls.OfType<Button>().Any(b => b.Text == "Bulk add"), "bulk action");
                string collection = Path.Combine(Path.GetDirectoryName(root),"Preview");
                foreach (string name in new[] {"Sample","wrapped","AccentColors","BetterSearch","CompactView","CustomIcons","MediaTools","ThemePicker"})
                    Write(collection,Path.Combine(name,"index.tsx"));
                using (var dialog = window.CreateBulkDialog(collection))
                {
                    dialog.StartPosition = FormStartPosition.Manual;
                    dialog.Location = new Point(-20000,-20000);
                    dialog.Show();
                    Application.DoEvents();
                    var rows = dialog.Controls.OfType<ListView>().Single();
                    var buttons = dialog.Controls.OfType<Button>();
                    Check(rows.Items.Count == 8 && rows.CheckedItems.Count == 6,"preview selects only new folders");
                    using (var bitmap = new Bitmap(dialog.Width,dialog.Height))
                    {
                        dialog.DrawToBitmap(bitmap,new Rectangle(Point.Empty,bitmap.Size));
                        bitmap.Save(@"build\bulk.png");
                    }
                    buttons.Single(b => b.Text == "Select all").PerformClick();
                    Check(rows.CheckedItems.Count == 8, "bulk select all");
                    buttons.Single(b => b.Text == "None").PerformClick();
                    Check(rows.CheckedItems.Count == 0 && !buttons.Single(b => b.Text == "Import selected").Enabled,"cannot import empty selection");
                    buttons.Single(b => b.Text == "New only").PerformClick();
                    Check(rows.CheckedItems.Count == 6, "reselect new plugins");
                    var input = dialog.Controls.OfType<TextBox>().Single();
                    input.Text = collection + "missing";
                    Check(rows.Items.Count == 0,"changed path clears preview");
                    input.Text = collection;
                    buttons.Single(b => b.Text == "Scan").PerformClick();
                    rows.CheckedItems[0].Checked = false;
                    buttons.Single(b => b.Text == "Import selected").PerformClick();
                    Check(((PluginChoice[])dialog.Tag).Length == 5,"confirm selected subset");
                }
                string sharedCollection = Path.Combine(Path.GetDirectoryName(root),"SharedPreview");
                Write(sharedCollection,@"caseKit\index.tsx","import { ui } from \"../_kit/ui\";");
                Write(sharedCollection,@"_kit\ui.tsx","export const ui = 1;");
                using (var dialog = window.CreateBulkDialog(sharedCollection))
                {
                    dialog.StartPosition = FormStartPosition.Manual;
                    dialog.Location = new Point(-20000,-20000);
                    dialog.Show();
                    Application.DoEvents();
                    var rows = dialog.Controls.OfType<ListView>().Single();
                    var buttons = dialog.Controls.OfType<Button>();
                    Check(rows.Items.Count == 2 && rows.CheckedItems.Count == 2, "preview includes _kit");
                    buttons.Single(b => b.Text == "None").PerformClick();
                    Check(rows.CheckedItems.Count == 0, "cleared shared preview");
                    rows.Items.Cast<ListViewItem>().Single(r => r.Text == "caseKit").Checked = true;
                    Check(rows.Items.Cast<ListViewItem>().Single(r => r.Text == "_kit").Checked, "checking plugin auto-selects required _kit");
                }
                Write(Workspace.Plugins(root),@"_kit\ui.tsx","export const ui = 1;");
                window.RefreshState();
                var kitRow = list.Items.Cast<ListViewItem>().Single(i => i.Text == "_kit");
                Check(kitRow.SubItems[1].Text == "Shared library", "main list marks _kit as shared library");
                using (var bitmap = new Bitmap(window.Width,window.Height))
                {
                    window.DrawToBitmap(bitmap,new Rectangle(Point.Empty,bitmap.Size));
                    bitmap.Save(@"build\preview.png");
                }
            }
        }

        [STAThread]
        static int Main()
        {
            try
            {
                using (var temp = new Scratch())
                {
                    string root = Path.Combine(temp.Folder,"Equicord Test");
                    Plugins(root,temp.Folder);
                    Updates(root,temp.Folder);
                    Tools(root,temp.Folder);
                    ArchiveBuilds(temp.Folder);
                    BulkPlugins(temp.Folder);
                    Interface(root);
                }
                Console.WriteLine("Passed {0} checks.",count);
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
    }
}
