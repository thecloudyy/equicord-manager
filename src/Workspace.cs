using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace EquicordManager
{
    public sealed class Settings
    {
        public string eq_dir { get; set; }
        public string branch { get; set; }
        internal static readonly string[] Branches = { "auto", "stable", "ptb", "canary" };
        internal static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        internal static readonly string Portable = Path.Combine(Local, @"EquicordManager\nodejs");
        internal static readonly string FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"EquicordManager\config.json");
        internal static readonly string Default = Path.Combine(Local, "Equicord");

        internal static Settings Load(string file)
        {
            Settings value = null;
            try { if (File.Exists(file)) value = new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(file)); }
            catch (Exception) { }
            if (value == null) value = new Settings();
            if (!Branches.Contains(value.branch)) value.branch = "auto";
            bool usable = false;
            try { usable = !String.IsNullOrWhiteSpace(value.eq_dir) && Path.IsPathRooted(value.eq_dir); }
            catch (ArgumentException) { } // Invalid characters in a damaged config must not block startup.
            if (!usable)
            {
                var choices = new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Equicord"),
                    Default, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Equicord") };
                value.eq_dir = choices.FirstOrDefault(path => Workspace.VersionAt(path) != null) ?? Default;
            }
            return value;
        }

        internal void Save(string file)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, new JavaScriptSerializer().Serialize(this));
        }
    }

    sealed class Scratch : IDisposable
    {
        public readonly string Folder;
        public Scratch(string parent = null)
        {
            Folder = Directory.CreateDirectory(Path.Combine(parent ?? Path.GetTempPath(), ".eq-" + Guid.NewGuid().ToString("N"))).FullName;
        }
        public void Dispose()
        {
            Workspace.TryDeleteDirectory(Folder);
        }
    }

    static class Workspace
    {
        internal static string Plugins(string root) { return Path.Combine(root, @"src\userplugins"); }

        internal static bool Entry(string dir)
        {
            return File.Exists(Path.Combine(dir, "index.ts")) || File.Exists(Path.Combine(dir, "index.tsx"));
        }

        internal static string Field(string json, string key)
        {
            object result;
            var data = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
            return data != null && data.TryGetValue(key, out result) ? result as string : null;
        }

        internal static string VersionAt(string root)
        {
            try
            {
                string file = Path.Combine(root, "package.json");
                if (!File.Exists(file)) return null;
                string json = File.ReadAllText(file);
                return String.Equals(Field(json, "name"), "equicord", StringComparison.OrdinalIgnoreCase) ? Field(json, "version") : null;
            }
            catch (Exception) { return null; }
        }

        internal static bool Newer(string remote, string local)
        {
            Version a, b;
            return Version.TryParse(remote, out a) && Version.TryParse(local, out b) && a > b;
        }

        internal static void CheckRoot(string root)
        {
            string full = Path.GetFullPath(root).TrimEnd('\\');
            if (full.Length < 4 || full.Equals(Path.GetPathRoot(root).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose a dedicated Equicord folder.");
            if (!Directory.Exists(root)) return;
            if (VersionAt(root) == null)
            {
                foreach (string path in Directory.EnumerateFileSystemEntries(root))
                {
                    string entryName = Path.GetFileName(path);
                    if (Directory.Exists(path) && Regex.IsMatch(entryName, @"^\.eq-(?:backup-)?[0-9a-f]{32}$")) continue;
                    string allowed = entryName == "src" ? "userplugins" : entryName == "dist" ? "Installer" : null;
                    if (allowed == null || !Directory.Exists(path) ||
                        Directory.EnumerateFileSystemEntries(path).Any(p => Path.GetFileName(p) != allowed))
                        throw new IOException("Choose an empty folder or an existing Equicord installation.");
                }
            }
            foreach (string path in new[] { root, Path.Combine(root, "src"), Plugins(root), Path.Combine(root,"dist"), Path.Combine(root,@"dist\Installer") })
                if (Directory.Exists(path)) RejectLink(path);
        }

        static void RejectLink(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Choose a regular folder or file. Link found at " + path);
        }

        internal static string ValidName(string name)
        {
            if (String.IsNullOrWhiteSpace(name) || name.Trim() != name || name.EndsWith(".") || name.StartsWith(".") ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Regex.IsMatch(name, @"^(con|prn|aux|nul|com[1-9]|lpt[1-9])(\.|$)", RegexOptions.IgnoreCase))
                throw new ArgumentException("Choose a valid plugin folder name.");
            return name;
        }

        internal static string Github(string input, out string name)
        {
            var m = Regex.Match(input.Trim(), @"^(?:https?://)?(?:www\.)?github\.com/([\w-]+)/([\w.-]+?)(?:\.git)?(?:/tree/([\w./-]+?))?/?$", RegexOptions.IgnoreCase);
            if (!m.Success || input.Contains("..")) throw new ArgumentException("Enter a GitHub repository URL, optionally ending in /tree/branch.");
            name = ValidName(m.Groups[2].Value);
            return "https://codeload.github.com/" + m.Groups[1].Value + "/" + name + "/zip/" +
                (m.Groups[3].Success ? "refs/heads/" + m.Groups[3].Value : "HEAD");
        }

        // All extraction happens in an empty staging directory, never over a live installation.
        internal static string Extract(string zip, string destination, CancellationToken cancel)
        {
            string prefix = Directory.CreateDirectory(destination).FullName + "\\";
            long remaining = 1024L * 1024 * 1024;
            using (var archive = ZipFile.OpenRead(zip))
            {
                if (archive.Entries.Count > 50000) throw new InvalidDataException("Too many files in ZIP.");
                foreach (var item in archive.Entries)
                {
                    cancel.ThrowIfCancellationRequested();
                    string relative = item.FullName.Replace('/', '\\');
                    if (relative.Contains(":") || Path.IsPathRooted(relative) || relative.Split('\\').Contains(".."))
                        throw new InvalidDataException("Invalid path in archive.");
                    string path = Path.GetFullPath(Path.Combine(prefix, relative));
                    if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Invalid ZIP path.");
                    if (relative.StartsWith("__MACOSX\\") || relative.EndsWith("\\")) continue;
                    if ((remaining -= item.Length) < 0) throw new InvalidDataException("Archive exceeds 1 GiB.");
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    item.ExtractToFile(path);
                }
            }
            string[] entries = Directory.GetFileSystemEntries(destination);
            if (entries.Length == 0) throw new InvalidDataException("Empty archive.");
            return entries.Length == 1 && Directory.Exists(entries[0]) ? entries[0] : destination;
        }

        static void CopyPlugin(string source, string target, CancellationToken cancel)
        {
            RejectLink(source);
            Directory.CreateDirectory(target);
            foreach (var file in Directory.EnumerateFiles(source))
            {
                cancel.ThrowIfCancellationRequested();
                RejectLink(file);
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
            }
            foreach (var folder in Directory.EnumerateDirectories(source))
            {
                string name = Path.GetFileName(folder);
                if (name == ".git" || name == "node_modules") continue;
                CopyPlugin(folder, Path.Combine(target, name), cancel);
            }
        }

        internal static void DeleteDirectory(string path)
        {
            if (!Directory.Exists(path)) return;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    ClearReadOnly(path);
                    Directory.Delete(path, true);
                    return;
                }
                catch (DirectoryNotFoundException) { return; }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is UnauthorizedAccessException) || attempt >= 5) throw;
                    Thread.Sleep(60 * attempt);
                }
            }
        }

        internal static void TryDeleteDirectory(string path)
        {
            try { DeleteDirectory(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        static void ClearReadOnly(string dir)
        {
            var attrs = File.GetAttributes(dir);
            if ((attrs & FileAttributes.ReparsePoint) != 0) return;
            if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(dir, attrs & ~FileAttributes.ReadOnly);
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var fileAttrs = File.GetAttributes(file);
                if ((fileAttrs & FileAttributes.ReparsePoint) == 0 && (fileAttrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, fileAttrs & ~FileAttributes.ReadOnly);
            }
            foreach (var sub in Directory.EnumerateDirectories(dir)) ClearReadOnly(sub);
        }

        internal static void MoveEntry(string from, string to)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    if (Directory.Exists(from)) Directory.Move(from, to);
                    else File.Move(from, to);
                    return;
                }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is UnauthorizedAccessException) || attempt >= 5 ||
                        Directory.Exists(to) || File.Exists(to)) throw;
                    Thread.Sleep(60 * attempt);
                }
            }
        }

        internal static void Add(string root, string name, string source, Func<string, bool> replace, CancellationToken cancel, Action<string> uninstalled = null)
        {
            CheckRoot(root);
            string target = Path.Combine(Plugins(root), ValidName(name));
            if (source != null)
            {
                string from = Path.GetFullPath(source).TrimEnd('\\') + "\\";
                if ((Path.GetFullPath(target) + "\\").StartsWith(from, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Choose a separate plugin folder.");
            }
            if (Directory.Exists(target))
            {
                RejectLink(target);
                if (source == null) throw new IOException("This plugin already exists.");
                if (replace == null || !replace(name)) throw new OperationCanceledException();
            }
            Directory.CreateDirectory(Plugins(root));
            using (var scratch = new Scratch(root))
            {
                string stage = Path.Combine(scratch.Folder, "new");
                if (source == null)
                {
                    Directory.CreateDirectory(stage);
                    File.WriteAllText(Path.Combine(stage, "index.ts"),
                        "import definePlugin from \"@utils/types\";\n\nexport default definePlugin({\n" +
                        "    name: " + new JavaScriptSerializer().Serialize(name) + ",\n    description: \"Custom user plugin\",\n" +
                        "    authors: [],\n    start() {},\n    stop() {},\n});\n");
                }
                else CopyPlugin(source, stage, cancel);
                cancel.ThrowIfCancellationRequested();
                string removed = Path.Combine(scratch.Folder, "removed");
                bool replaced = Directory.Exists(target);
                if (replaced)
                {
                    RejectLink(target);
                    try { MoveEntry(target, removed); }
                    catch (UnauthorizedAccessException)
                    {
                        throw new IOException("Cannot uninstall '" + name + "' because a file or folder inside it is open in another app.");
                    }
                }
                // The old copy is deleted with the scratch folder, once the new one is in place.
                try { MoveEntry(stage, target); }
                catch
                {
                    if (replaced && !Directory.Exists(target)) MoveEntry(removed, target);
                    throw;
                }
                if (replaced && uninstalled != null) uninstalled(name);
            }
        }

        internal static void Remove(string root, string name)
        {
            CheckRoot(root);
            string target = Path.Combine(Plugins(root), ValidName(name));
            RejectLink(target);
            DeleteDirectory(target);
        }

        static void SwapDirectory(string srcDir, string liveDir, string bakDir, Stack<Action> undo,
            Func<string, bool> keepLive, Func<string, bool> mergeChild)
        {
            RejectLink(liveDir);
            Directory.CreateDirectory(bakDir);
            var merged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var livePath in Directory.GetFileSystemEntries(liveDir))
            {
                string name = Path.GetFileName(livePath);
                if (keepLive != null && keepLive(name)) continue;
                string srcPath = Path.Combine(srcDir, name);
                string bakPath = Path.Combine(bakDir, name);
                if (Directory.Exists(livePath) && Directory.Exists(srcPath) && mergeChild != null && mergeChild(name))
                {
                    merged.Add(name);
                    SwapDirectory(srcPath, livePath, bakPath, undo,
                        child => child.Equals("node_modules", StringComparison.OrdinalIgnoreCase), null);
                    continue;
                }
                RejectLink(livePath);
                try
                {
                    MoveEntry(livePath, bakPath);
                    string from = bakPath, to = livePath;
                    undo.Push(() => MoveEntry(from, to));
                }
                catch (UnauthorizedAccessException)
                {
                    if (!Directory.Exists(livePath) || !Directory.Exists(srcPath)) throw;
                    merged.Add(name);
                    SwapDirectory(srcPath, livePath, bakPath, undo, null, null);
                }
            }
            foreach (var srcPath in Directory.GetFileSystemEntries(srcDir))
            {
                string name = Path.GetFileName(srcPath);
                if (merged.Contains(name)) continue;
                string livePath = Path.Combine(liveDir, name);
                MoveEntry(srcPath, livePath);
                string from = livePath, to = srcPath;
                undo.Push(() => MoveEntry(from, to));
            }
        }

        // Move existing entries aside on the same volume while keeping userplugins and
        // workspace node_modules in place so open handles on those folders never block updates.
        internal static void CommitSource(string source, string root, string hash)
        {
            if (VersionAt(source) == null || !File.Exists(Path.Combine(source, "pnpm-lock.yaml")) ||
                !Directory.Exists(Path.Combine(source, "src"))) throw new InvalidDataException("Unexpected Equicord archive.");
            if (Directory.Exists(Plugins(source))) throw new InvalidDataException("Unexpected bundled user plugins.");
            foreach (string stale in Directory.GetDirectories(root, ".eq-backup-*"))
                if (Regex.IsMatch(Path.GetFileName(stale), @"^\.eq-backup-[0-9a-f]{32}$")) TryDeleteDirectory(stale);
            File.WriteAllText(Path.Combine(source, ".equicord_hash"), hash);
            string backup = Directory.CreateDirectory(Path.Combine(root, ".eq-backup-" + Guid.NewGuid().ToString("N"))).FullName;
            var undo = new Stack<Action>();
            try
            {
                foreach (var path in Directory.GetFileSystemEntries(source))
                {
                    string name = Path.GetFileName(path);
                    if (new[] { ".git", "node_modules", "dist" }.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                    string live = Path.Combine(root, name);
                    string saved = Path.Combine(backup, name);
                    if (name.Equals("src", StringComparison.OrdinalIgnoreCase) && Directory.Exists(live))
                    {
                        SwapDirectory(path, live, saved, undo,
                            child => child.Equals("userplugins", StringComparison.OrdinalIgnoreCase), null);
                        continue;
                    }
                    if (name.Equals("packages", StringComparison.OrdinalIgnoreCase) && Directory.Exists(live))
                    {
                        SwapDirectory(path, live, saved, undo, null,
                            pkg => Directory.Exists(Path.Combine(live, pkg, "node_modules")));
                        continue;
                    }
                    if (Directory.Exists(live) || File.Exists(live))
                    {
                        RejectLink(live);
                        try
                        {
                            MoveEntry(live, saved);
                            string from = saved, to = live;
                            undo.Push(() => MoveEntry(from, to));
                        }
                        catch (UnauthorizedAccessException)
                        {
                            if (!Directory.Exists(live) || !Directory.Exists(path)) throw;
                            SwapDirectory(path, live, saved, undo, null, null);
                            continue;
                        }
                    }
                    MoveEntry(path, live);
                    string movedFrom = live, movedTo = path;
                    undo.Push(() => MoveEntry(movedFrom, movedTo));
                }
                Directory.CreateDirectory(Plugins(root));
            }
            catch
            {
                while (undo.Count > 0) undo.Pop()();
                TryDeleteDirectory(backup);
                throw;
            }
            TryDeleteDirectory(backup);
        }
    }
}
