using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Web.Script.Serialization;

namespace EquicordManager
{
    sealed class Discord
    {
        internal readonly string Branch, Name, Launcher, Arguments;
        readonly string folder;

        Discord(string branch, string name, string root, string launcher, string args)
        {
            Branch = branch;
            Name = name;
            folder = root;
            Launcher = launcher;
            Arguments = args;
        }

        static Version AppVersion(string path)
        {
            Version result;
            return Version.TryParse(Path.GetFileName(path).Substring(4), out result) ? result : new Version();
        }

        internal static Discord Find(string local, string selected)
        {
            foreach (string branch in Settings.Branches.Skip(1))
            {
                if (selected != "auto" && branch != selected) continue;
                string name = branch == "stable" ? "Discord" : branch == "ptb" ? "DiscordPTB" : "DiscordCanary";
                string dir = Path.Combine(local, name);
                if (!Directory.Exists(dir)) continue;
                string updater = Path.Combine(dir, "Update.exe");
                string exe = Directory.GetDirectories(dir, "app-*").OrderByDescending(AppVersion)
                    .Select(path => Path.Combine(path, name + ".exe")).FirstOrDefault(File.Exists);
                if (exe == null && !File.Exists(updater)) continue;
                if (File.Exists(updater)) return new Discord(branch, name, dir, updater, "--processStart " + name + ".exe");
                return new Discord(branch, name, dir, exe, "");
            }
            throw new IOException("Discord was not found. Check your selected Discord channel.");
        }

        internal bool Close()
        {
            bool running = false;
            foreach (var process in Process.GetProcessesByName(Name))
            using (process)
            {
                try
                {
                    if (!process.MainModule.FileName.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase)) continue;
                    running = true;
                    if (!process.CloseMainWindow() || !process.WaitForExit(2500))
                    {
                        if (!process.HasExited) process.Kill();
                    }
                    if (!process.WaitForExit(4000)) throw new IOException("Close " + Name + " and try again.");
                }
                catch (InvalidOperationException) { if (!process.WaitForExit(1500)) throw; }
                catch (System.ComponentModel.Win32Exception) { if (!process.WaitForExit(1500)) throw; }
            }
            return running;
        }

        internal void Start()
        {
            foreach (var process in Process.GetProcessesByName(Name))
            using (process) { if (!process.HasExited) return; }
            Process.Start(new ProcessStartInfo(Launcher, Arguments) { WorkingDirectory = folder, UseShellExecute = false }).Dispose();
        }
    }

    sealed partial class Job
    {
        public sealed class Release { public Asset[] assets { get; set; } }
        public sealed class Asset
        {
            public string name { get; set; }
            public string browser_download_url { get; set; }
            public string digest { get; set; }
        }

        internal string Installer()
        {
            Workspace.CheckRoot(root);
            string name = Arch == "arm64" ? "EquilotlCli-arm64.exe" : "EquilotlCli.exe";
            string dir = Directory.CreateDirectory(Path.Combine(root, @"dist\Installer")).FullName;
            string exe = Path.Combine(dir, name);
            string stamp = exe + ".sha256";
            string cached = File.Exists(exe) && File.Exists(stamp) ? Digest(exe) : null;
            if (cached != null && File.ReadAllText(stamp) != cached) cached = null;
            progress("Checking Equilotl release", -1);
            string json;
            try { json = Text("https://api.github.com/repos/Equicord/Equilotl/releases/latest"); }
            catch (WebException)
            {
                cancel.ThrowIfCancellationRequested();
                if (cached == null) throw;
                log("Could not check for a newer Equilotl. Using the verified copy already downloaded.");
                return exe;
            }
            var release = new JavaScriptSerializer().Deserialize<Release>(json);
            Asset item = release != null && release.assets != null ? release.assets.FirstOrDefault(a => a != null && a.name == name) : null;
            if (cached != null && item != null && item.digest == "sha256:" + cached) return exe;
            if (item == null || item.browser_download_url == null || !item.browser_download_url.StartsWith("https://github.com/Equicord/Equilotl/releases/download/", StringComparison.OrdinalIgnoreCase))
                throw new IOException("The Windows installer is missing from the current Equilotl release.");
            using (var temp = new Scratch(dir))
            {
                string file = Path.Combine(temp.Folder, name);
                Download(item.browser_download_url, file, "Downloading Equilotl");
                string digest = Digest(file);
                if (item.digest != "sha256:" + digest) throw new InvalidDataException("Equilotl checksum mismatch.");
                if (File.Exists(exe)) File.Replace(file, exe, null);
                else File.Move(file, exe);
                File.WriteAllText(stamp, digest);
            }
            return exe;
        }

        internal void Manage(string selected, bool remove, bool restart)
        {
            Discord discord = Discord.Find(Settings.Local, selected);
            string installer = null;
            if (!restart)
            {
                if (!remove) Build(false, true);
                installer = Installer();
            }
            cancel.ThrowIfCancellationRequested();
            progress("Closing " + discord.Name, -1);
            bool reopen = discord.Close();
            try
            {
                if (!restart)
                {
                    var command = Command(installer, (remove ? "-uninstall" : "-install") + " -branch " + discord.Branch,
                                          root, !remove);
                    if (!Run(command, remove ? "Uninjecting Equicord" : "Applying Equicord"))
                        throw new IOException("Equilotl failed. See the activity log.");
                    Thread.Sleep(800);
                }
                reopen = true;
            }
            finally
            {
                if (reopen)
                {
                    log("Starting " + discord.Name);
                    discord.Start();
                }
            }
        }
    }
}
