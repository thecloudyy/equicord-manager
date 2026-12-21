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
            if (String.IsNullOrWhiteSpace(value.eq_dir) || !Path.IsPathRooted(value.eq_dir))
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
            try { Directory.Delete(Folder, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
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
                    string allowed = Path.GetFileName(path) == "src" ? "userplugins" : Path.GetFileName(path) == "dist" ? "Installer" : null;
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

        internal static void Add(string root, string name, string source, Func<string, bool> replace, CancellationToken cancel)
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
                if (!replace(name)) throw new OperationCanceledException();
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
                string old = target + ".old-" + Guid.NewGuid().ToString("N");
                if (Directory.Exists(target)) Directory.Move(target, old);
                try { Directory.Move(stage, target); }
                catch
                {
                    if (Directory.Exists(old)) Directory.Move(old, target);
                    throw;
                }
                if (Directory.Exists(old)) Directory.Delete(old, true);
            }
        }

        internal static void Remove(string root, string name)
        {
            CheckRoot(root);
            string target = Path.Combine(Plugins(root), ValidName(name));
            RejectLink(target);
            Directory.Delete(target, true);
        }

        static void Move(string from, string to)
        {
            if (Directory.Exists(from)) Directory.Move(from, to);
            else File.Move(from, to);
        }

        // Move existing entries aside on the same volume. Roll back in reverse order on failure.
        internal static void CommitSource(string source, string root, string hash)
        {
            if (VersionAt(source) == null || !File.Exists(Path.Combine(source, "pnpm-lock.yaml")) ||
                !Directory.Exists(Path.Combine(source, "src"))) throw new InvalidDataException("Unexpected Equicord archive.");
            if (Directory.Exists(Plugins(source))) throw new InvalidDataException("Unexpected bundled user plugins.");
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
                    if (Directory.Exists(live) || File.Exists(live))
                    {
                        RejectLink(live);
                        Move(live, saved);
                        undo.Push(() => Move(saved, live));
                    }
                    Move(path, live);
                    undo.Push(() => Move(live, path));
                }
                // pnpm places per-workspace links inside packages/*/node_modules as well as at the root.
                string packages = Path.Combine(backup, "packages");
                if (Directory.Exists(packages))
                {
                    foreach (string package in Directory.GetDirectories(packages))
                    {
                        RejectLink(package);
                        string modules = Path.Combine(package, "node_modules");
                        string target = Path.Combine(root, "packages", Path.GetFileName(package));
                        if (!Directory.Exists(modules) || !Directory.Exists(target)) continue;
                        string live = Path.Combine(target, "node_modules");
                        Directory.Move(modules, live);
                        undo.Push(() => Directory.Move(live, modules));
                    }
                }
                if (Directory.Exists(Plugins(backup))) Directory.Move(Plugins(backup), Plugins(root));
                else Directory.CreateDirectory(Plugins(root));
            }
            catch
            {
                while (undo.Count > 0) undo.Pop()();
                Directory.Delete(backup);
                throw;
            }
            try { Directory.Delete(backup, true); }
            catch (UnauthorizedAccessException) { if (Directory.Exists(backup)) Directory.Delete(backup, true); }
        }
    }
}
