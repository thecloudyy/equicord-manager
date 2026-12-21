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
            Reject<OperationCanceledException>(() => Workspace.Add(root,"Sample",plugin,n => false,CancellationToken.None),"replacement declined");
            Check(File.Exists(Path.Combine(dir,@"Sample\index.ts")), "keep old plugin");
            Workspace.Add(root,"Sample",plugin,n => true,CancellationToken.None);
            Check(File.ReadAllText(Path.Combine(dir,@"Sample\index.tsx")) == "replacement","replace existing");
            Check(!Directory.Exists(Path.Combine(dir,@"Sample\node_modules")), "skip dependency copy");
            Reject<IOException>(() => Workspace.Add(root,"Sample",root,n => true,CancellationToken.None),"recursive import");
            string zip = Path.Combine(tmp,"flat.zip");
            ZipFile.CreateFromDirectory(plugin,zip);
            var job = new Job(root,CancellationToken.None,delegate {},delegate {});
            job.Import(zip,false,n => true);
            Check(File.Exists(Path.Combine(dir,@"flat\index.tsx")),"flat ZIP");
            Workspace.Remove(root,"flat");
            Check(!Directory.Exists(Path.Combine(dir,"flat")),"remove selected");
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
            Workspace.CommitSource(stage,root,"abcdef1234");
            Check(File.Exists(Path.Combine(root,@"src\userplugins\Sample\index.tsx")),"preserved plugins");
            Check(File.Exists(Path.Combine(root,@"packages\types\node_modules\keep")),"workspace dependencies");
            Check(File.Exists(Path.Combine(root,@"node_modules\keep")),"root dependencies");
            Check(File.Exists(Path.Combine(root,@"dist\Installer\keep")),"cached installer");
            Check(!File.Exists(Path.Combine(root,@"src\stale.ts")),"obsolete source");
            Reject<InvalidDataException>(() => Workspace.CommitSource(stage,root,"bad"),"malformed source");
            Check(Workspace.VersionAt(root) == "1.16.0","old source after failure");
            Source(stage,"2.0.0");
            Write(stage,@"packages\types\node_modules\collision");
            Reject<IOException>(() => Workspace.CommitSource(stage,root,"badhash"),"interrupted replacement");
            Check(Workspace.VersionAt(root) == "1.16.0" && File.Exists(Path.Combine(root,@"src\userplugins\Sample\index.tsx")),"rollback");
            Reject<IOException>(() => Workspace.CheckRoot(tmp),"unrelated existing directory");
        }

        static void Tools(string root, string tmp)
        {
            string path = Write(tmp,"config.json","{\"eq_dir\":\"C:\\\\ProgramData\\\\Equicord\",\"branch\":\"canary\"}");
            var cfg = Settings.Load(path);
            Check(cfg.eq_dir == @"C:\ProgramData\Equicord" && cfg.branch == "canary","original config");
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
            string versions = "[{\"version\":\"v28.0.0\",\"lts\":false},{\"version\":\"v24.4.1\",\"lts\":\"LTS\",\"files\":[\"win-x64-zip\"]}]";
            Check(Job.Lts(versions,"x64") == "v24.4.1","portable LTS");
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
                var controls = window.Controls.OfType<Panel>().SelectMany(p => p.Controls.Cast<Control>()).ToArray();
                var list = controls.OfType<ListView>().Single();
                Check(list.Items.Count == 2,"plugin count");
                var filter = controls.OfType<TextBox>().Single();
                filter.Text = "samp";
                Check(list.Items.Count == 1 && list.Items[0].Text == "Sample","filter");
                filter.Text = "";
                Check(controls.OfType<ComboBox>().Single().Items.Count == 4, "channel choices");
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
                    Interface(root);
                }
                Console.WriteLine("Passed {0} checks.",count);
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
    }
}
