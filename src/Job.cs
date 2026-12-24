using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace EquicordManager
{
    // One job per user action. No processes or polling timers run while the app is idle.
    sealed partial class Job
    {
        readonly string root;
        readonly CancellationToken cancel;
        readonly Action<string> log;
        readonly Action<string, int> progress;
        string node;

        public Job(string folder, CancellationToken token, Action<string> output, Action<string, int> report)
        {
            root = folder;
            cancel = token;
            log = output;
            progress = report;
        }

        static HttpWebRequest Request(string url)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Timeout = request.ReadWriteTimeout = 30000;
            request.UserAgent = "EquicordManager/" + Program.AppVersion;
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            return request;
        }

        internal string Text(string url)
        {
            var request = Request(url);
            request.Timeout = 12000;
            using (cancel.Register(request.Abort))
            using (var response = request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream()))
                return reader.ReadToEnd();
        }

        internal void Download(string url, string path, string title)
        {
            cancel.ThrowIfCancellationRequested();
            log(title);
            progress(title, -1);
            var request = Request(url);
            using (cancel.Register(request.Abort))
            using (var response = request.GetResponse())
            using (var input = response.GetResponseStream())
            using (var output = File.Create(path))
            {
                byte[] buffer = new byte[65536];
                int count, previous = -1;
                while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, count);
                    if (response.ContentLength > 0)
                    {
                        int percent = (int)Math.Min(100, output.Position * 100 / response.ContentLength);
                        if (percent > previous) progress(title, previous = percent);
                    }
                }
                if (output.Length == 0 || (response.ContentLength > 0 && response.ContentLength != output.Length))
                    throw new IOException("Incomplete download. Please retry.");
            }
        }

        internal static string Digest(string path)
        {
            using (var file = File.OpenRead(path))
            using (var algo = SHA256.Create())
                return BitConverter.ToString(algo.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
        }

        internal static string Find(string name)
        {
            var folders = new[] { Settings.Portable, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm") }
                .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'));
            foreach (string part in folders)
            {
                string folder = part.Trim().Trim('"');
                if (!Regex.IsMatch(folder, @"^[A-Za-z]:\\")) continue;
                try
                {
                    string exe = Path.Combine(folder, name);
                    if (File.Exists(exe)) return exe;
                }
                catch (ArgumentException) { }
            }
            return null;
        }

        internal static string Revision(string root)
        {
            string hash = Path.Combine(root, ".equicord_hash");
            if (!File.Exists(hash)) return "release";
            string value = File.ReadAllText(hash).Trim();
            return Regex.IsMatch(value, "^[0-9a-f]{7,40}$") ? value : "release";
        }

        bool IsArchive
        {
            get
            {
                // A linked Git worktree has a .git file instead of a directory.
                string git = Path.Combine(root, ".git");
                return !Directory.Exists(git) && !File.Exists(git);
            }
        }

        internal ProcessStartInfo BuildCommand(string pnpm)
        {
            // The built-in Git updater cannot pull into an archive. The manager
            // handles source updates for these installs, including user plugins.
            return Command(pnpm, IsArchive ? "run build --disable-updater" : "run build", root);
        }

        internal ProcessStartInfo Command(string file, string args, string dir, bool apply = false)
        {
            var start = new ProcessStartInfo(file, args) {
                UseShellExecute = false, WorkingDirectory = dir, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            var env = start.EnvironmentVariables;
            if (file.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
            {
                start.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                env["EQ_TOOL"] = file;
                start.Arguments = "/d /v:off /s /c \"\"%EQ_TOOL%\" " + args + "\"";
            }
            if (node != null) env["PATH"] = Path.GetDirectoryName(node) + ";" + Settings.Portable + ";" + env["PATH"];
            env["NO_COLOR"] = "1";
            env["CI"] = "true";
            if (Path.GetFileNameWithoutExtension(file).Equals("pnpm", StringComparison.OrdinalIgnoreCase))
            {
                env["npm_config_verify_deps_before_run"] = "install";
                env["pnpm_config_verify_deps_before_run"] = "install";
                env["npm_config_package_manager_strict"] = "false";
                env["pnpm_config_package_manager_strict"] = "false";
                env["pnpm_config_pm_on_fail"] = "ignore";
            }
            if (IsArchive)
            {
                // The two independent esbuild plugins otherwise query Git, which
                // can fail or silently pick up an unrelated parent repository.
                env["EQUICORD_HASH"] = Revision(root);
                env["EQUICORD_REMOTE"] = "Equicord/Equicord";
            }
            if (apply)
            {
                env["EQUICORD_USER_DATA_DIR"] = root;
                env["EQUICORD_DIRECTORY"] = Path.Combine(root, @"dist\desktop");
                env["EQUICORD_DEV_INSTALL"] = "1";
            }
            return start;
        }

        internal bool Run(ProcessStartInfo start, string title)
        {
            cancel.ThrowIfCancellationRequested();
            log(title);
            progress(title, -1);
            using (var process = new Process { StartInfo = start })
            {
                DataReceivedEventHandler line = (sender, e) => {
                    if (!String.IsNullOrWhiteSpace(e.Data)) log(Regex.Replace(e.Data, @"\x1B\[[0-9;?]*[ -/]*[@-~]", ""));
                };
                process.OutputDataReceived += line;
                process.ErrorDataReceived += line;
                process.Start();
                process.StandardInput.Close();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                while (!process.WaitForExit(200))
                {
                    if (!cancel.IsCancellationRequested) continue;
                    var stop = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "taskkill.exe"),
                        "/PID " + process.Id + " /T /F") { UseShellExecute = false, CreateNoWindow = true };
                    using (var child = Process.Start(stop)) child.WaitForExit(5000);
                    if (!process.WaitForExit(2000)) process.Kill();
                    break;
                }
                process.WaitForExit();
                cancel.ThrowIfCancellationRequested();
                if (process.ExitCode != 0) log("Process exited with code " + process.ExitCode);
                return process.ExitCode == 0;
            }
        }

        public void Import(string input, bool github, Func<string, bool> replace)
        {
            using (var scratch = new Scratch())
            {
                string file = input;
                string name = Path.GetFileNameWithoutExtension(file);
                if (github)
                {
                    string url = Workspace.Github(input, out name);
                    file = Path.Combine(scratch.Folder, "plugin.zip");
                    Download(url, file, "Downloading " + name);
                }
                string unpacked = Path.Combine(scratch.Folder, "files");
                var source = Workspace.Extract(file, unpacked, cancel);
                if (!github && source != unpacked && !Regex.IsMatch(source, @"-(main|master|[0-9a-f]{7,40})$"))
                    name = Path.GetFileName(source);
                if (!Workspace.Entry(source))
                {
                    var batch = PluginBatch.Scan(root, source);
                    if (batch.Length > 0)
                    {
                        foreach (var choice in batch)
                        {
                            cancel.ThrowIfCancellationRequested();
                            if (choice.Existing && (replace == null || !replace(choice.Name)))
                            {
                                log("Skipped " + choice.Name);
                                continue;
                            }
                            Workspace.Add(root, choice.Name, choice.Path, n => true, cancel, n => log("Uninstalled " + n));
                            log("Added " + choice.Name);
                        }
                        log("Build and apply to load the plugins.");
                        return;
                    }
                }
                Workspace.Add(root, name, source, replace, cancel, n => log("Uninstalled " + n));
                log("Added " + name + ". Build and apply to load the plugin.");
            }
        }

        public void Update()
        {
            Workspace.CheckRoot(root);
            Directory.CreateDirectory(root);
            string revision = "main";
            try
            {
                string sha = Workspace.Field(Text("https://api.github.com/repos/Equicord/Equicord/commits/main"), "sha");
                if (sha != null && Regex.IsMatch(sha, "^[0-9a-f]{40}$")) revision = sha;
            }
            catch (WebException) { log("Commit lookup unavailable. Downloading main."); }
            using (var scratch = new Scratch(root))
            {
                string file = Path.Combine(scratch.Folder, "source.zip");
                Download("https://codeload.github.com/Equicord/Equicord/zip/" + revision, file, "Downloading Equicord");
                progress("Preparing source files", -1);
                string source = Workspace.Extract(file, Path.Combine(scratch.Folder, "files"), cancel);
                cancel.ThrowIfCancellationRequested();
                Workspace.CommitSource(source, root, revision.Substring(0, Math.Min(10, revision.Length)));
                log("Equicord " + Workspace.VersionAt(root) + " ready. User plugins preserved.");
            }
        }

        internal static string Arch
        {
            get
            {
                string arch = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432") ??
                              Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE");
                return arch == "ARM64" ? "arm64" : Environment.Is64BitOperatingSystem ? "x64" : "x86";
            }
        }

        internal static string Lts(string json, string arch)
        {
            var versions = new JavaScriptSerializer().Deserialize<List<Dictionary<string, object>>>(json);
            if (versions != null)
            {
                foreach (var item in versions)
                {
                    object rawVersion, rawLts, rawFiles;
                    if (item == null || !item.TryGetValue("version", out rawVersion) ||
                        !item.TryGetValue("lts", out rawLts) || !item.TryGetValue("files", out rawFiles)) continue;
                    string tag = rawVersion as string;
                    var files = rawFiles as System.Collections.IEnumerable;
                    if (tag == null || !(rawLts is string) || files == null || !Regex.IsMatch(tag, @"^v[0-9]+\.[0-9]+\.[0-9]+$")) continue;
                    if (new Version(tag.Substring(1)).Major >= 22 && files.Cast<object>().Contains("win-" + arch + "-zip")) return tag;
                }
            }
            throw new InvalidOperationException("No compatible Node.js LTS download found. Install Node.js 22 or later.");
        }

        internal void InstallNode(string target)
        {
            string version = Lts(Text("https://nodejs.org/dist/index.json"), Arch);
            string url = "https://nodejs.org/dist/" + version + "/";
            string name = "node-" + version + "-win-" + Arch + ".zip";
            string checksums = Text(url + "SHASUMS256.txt");
            using (var scratch = new Scratch(Path.GetDirectoryName(target)))
            {
                string file = Path.Combine(scratch.Folder, name);
                Download(url + name, file, "Downloading portable Node.js " + version);
                if (!Regex.IsMatch(checksums, "(?m)^" + Digest(file) + @"[ \t]+" + Regex.Escape(name) + @"\r?$"))
                    throw new InvalidDataException("Node.js checksum mismatch.");
                progress("Preparing portable Node.js", -1);
                string source = Workspace.Extract(file, Path.Combine(scratch.Folder, "files"), cancel);
                if (!File.Exists(Path.Combine(source, "node.exe"))) throw new InvalidDataException("Missing node.exe.");
                string previous = target + ".old-" + Guid.NewGuid().ToString("N");
                if (Directory.Exists(target)) Directory.Move(target, previous);
                try { Directory.Move(source, target); }
                catch
                {
                    if (Directory.Exists(previous)) Directory.Move(previous, target);
                    throw;
                }
                if (Directory.Exists(previous)) Workspace.DeleteDirectory(previous);
            }
        }

        string Tools()
        {
            node = Find("node.exe");
            if (node == null || FileVersionInfo.GetVersionInfo(node).FileMajorPart < 22)
            {
                InstallNode(Settings.Portable);
                node = Path.Combine(Settings.Portable, "node.exe");
            }
            string pnpm = Find("pnpm.exe") ?? Find("pnpm.cmd");
            return pnpm ?? InstallPnpm(node, Settings.Portable);
        }

        internal string InstallPnpm(string runtime, string prefix)
        {
            node = runtime;
            string npm = Path.Combine(Path.GetDirectoryName(node), @"node_modules\npm\bin\npm-cli.js");
            if (!File.Exists(npm)) throw new IOException("npm is missing. Install Node.js LTS with npm.");
            string manager = Workspace.Field(File.ReadAllText(Path.Combine(root, "package.json")), "packageManager") ?? "";
            var pm = Regex.Match(manager, @"^(pnpm@\d+\.\d+\.\d+)(?:\+|$)");
            string spec = pm.Success ? pm.Groups[1].Value : "pnpm";
            Directory.CreateDirectory(prefix);
            if (!Run(Command(node, "\"" + npm + "\" install -g --prefix \"" + prefix + "\" " + spec,
                    prefix), "Installing portable pnpm")) throw new IOException("pnpm installation failed.");
            return Path.Combine(prefix, "pnpm.cmd");
        }

        internal void Build(bool update, bool build)
        {
            if (update || Workspace.VersionAt(root) == null) Update();
            string pnpm = Tools();
            string lockFile = Path.Combine(root, "pnpm-lock.yaml");
            string stamp = Path.Combine(root, @"node_modules\.eq-manager-lock");
            if (!File.Exists(lockFile)) throw new IOException("Missing pnpm lockfile. Update Equicord first.");
            string digest = Digest(lockFile);
            if (!File.Exists(stamp) || File.ReadAllText(stamp) != digest)
            {
                if (!Run(Command(pnpm, "install --frozen-lockfile", root), "Installing dependencies") &&
                    !Run(Command(pnpm, "install", root), "Retrying dependency installation"))
                    throw new IOException("Dependency installation failed. Check the log.");
                File.WriteAllText(stamp, Digest(lockFile));
            }
            else log("Dependencies already installed for this lockfile.");
            if (!build) return;
            if (!Run(BuildCommand(pnpm), "Building Equicord"))
            {
                if (File.Exists(stamp)) File.Delete(stamp);
                throw new IOException("Build failed. Check the first error in the activity log.");
            }
        }
    }
}
