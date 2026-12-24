using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace EquicordManager
{
    sealed class PluginChoice
    {
        internal readonly string Path, Name;
        internal readonly bool Existing, Shared;
        internal readonly string[] Requires;

        internal PluginChoice(string path, bool existing, bool shared = false, string[] requires = null)
        {
            Path = path;
            Name = System.IO.Path.GetFileName(path);
            Existing = existing;
            Shared = shared;
            Requires = requires ?? new string[0];
        }
    }

    static class PluginBatch
    {
        static readonly string[] CodeExtensions = { ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".css" };
        static readonly Regex ParentImport = new Regex("[\"'](\\.\\.(?:/\\.\\.)*/[^'\"\\r\\n]+)[\"']", RegexOptions.Compiled);

        static bool IsCodeFile(string path)
        {
            string ext = Path.GetExtension(path);
            return CodeExtensions.Any(e => ext.Equals(e, StringComparison.OrdinalIgnoreCase));
        }

        static bool IsValidDir(string path, string dest)
        {
            string name = Path.GetFileName(path);
            if (name.StartsWith(".") || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            if (dest != null && dest.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)) return false;
            try { Workspace.ValidName(name); return true; }
            catch (ArgumentException) { return false; }
        }

        static bool HasCode(string dir)
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return false;
            if (Directory.EnumerateFiles(dir).Any(IsCodeFile)) return true;
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                string name = Path.GetFileName(sub);
                if (name == ".git" || name == "node_modules") continue;
                if (HasCode(sub)) return true;
            }
            return false;
        }

        static string[] SiblingRefs(string dir, string parentPrefix, Dictionary<string, string> helpers)
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string self = Path.GetFileName(dir);
            CollectRefs(dir, self, parentPrefix, helpers, found);
            return found.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        static void CollectRefs(string dir, string self, string parentPrefix, Dictionary<string, string> helpers, HashSet<string> found)
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                if (!IsCodeFile(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                try
                {
                    if (new FileInfo(file).Length > 2 * 1024 * 1024) continue;
                    string text = File.ReadAllText(file);
                    string baseDir = Path.GetDirectoryName(file);
                    foreach (Match m in ParentImport.Matches(text))
                    {
                        string raw = m.Groups[1].Value;
                        int query = raw.IndexOfAny(new[] { '?', '#' });
                        if (query >= 0) raw = raw.Substring(0, query);
                        string resolved;
                        try { resolved = Path.GetFullPath(Path.Combine(baseDir, raw.Replace('/', '\\'))); }
                        catch (Exception) { continue; }
                        if (!resolved.StartsWith(parentPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                        string tail = resolved.Substring(parentPrefix.Length);
                        int slash = tail.IndexOf('\\');
                        string sibling = slash >= 0 ? tail.Substring(0, slash) : tail;
                        string target;
                        if (sibling.Length > 0 && !sibling.Equals(self, StringComparison.OrdinalIgnoreCase) &&
                            helpers.TryGetValue(sibling, out target))
                            found.Add(Path.GetFileName(target));
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                string name = Path.GetFileName(sub);
                if (name == ".git" || name == "node_modules") continue;
                CollectRefs(sub, self, parentPrefix, helpers, found);
            }
        }

        internal static string[] RequiredShared(string pluginDir)
        {
            string full = Path.GetFullPath(pluginDir).TrimEnd('\\');
            string parent = Path.GetDirectoryName(full);
            if (String.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return new string[0];
            string parentPrefix = parent.TrimEnd('\\') + "\\";
            var helpers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateDirectories(parent))
            {
                if (!IsValidDir(path, null) || Workspace.Entry(path)) continue;
                helpers[Path.GetFileName(path)] = path;
            }
            if (helpers.Count == 0) return new string[0];
            var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>();
            queue.Enqueue(full);
            while (queue.Count > 0)
            {
                foreach (string name in SiblingRefs(queue.Dequeue(), parentPrefix, helpers))
                {
                    if (needed.Add(name)) queue.Enqueue(helpers[name]);
                }
            }
            return needed.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).Select(n => helpers[n]).ToArray();
        }

        internal static PluginChoice[] Scan(string root, string source)
        {
            Workspace.CheckRoot(root);
            string parent = Path.GetFullPath(source);
            string parentPrefix = parent.TrimEnd('\\') + "\\";
            string dest = Path.GetFullPath(Workspace.Plugins(root)).TrimEnd('\\') + "\\";
            if (parentPrefix.StartsWith(dest, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Select a source folder outside the installed plugins folder.");
            var plugins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var helpers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateDirectories(parent))
            {
                if (!IsValidDir(path, dest)) continue;
                string name = Path.GetFileName(path);
                if (Workspace.Entry(path)) plugins[name] = path;
                else helpers[name] = path;
            }
            var shared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var deps = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>();
            foreach (var item in plugins) queue.Enqueue(item.Key);
            foreach (var item in helpers)
            {
                if (item.Key.StartsWith("_") && HasCode(item.Value) && shared.Add(item.Key))
                    queue.Enqueue(item.Key);
            }
            while (queue.Count > 0)
            {
                string name = queue.Dequeue();
                string dir = plugins.ContainsKey(name) ? plugins[name] : helpers[name];
                string[] refs = helpers.Count > 0 ? SiblingRefs(dir, parentPrefix, helpers) : new string[0];
                deps[name] = refs;
                foreach (string dep in refs)
                {
                    if (shared.Add(dep)) queue.Enqueue(dep);
                }
            }
            var result = new List<PluginChoice>();
            foreach (var item in plugins)
            {
                string[] req;
                deps.TryGetValue(item.Key, out req);
                result.Add(new PluginChoice(item.Value, Directory.Exists(Path.Combine(dest, item.Key)), false, req));
            }
            foreach (string name in shared)
            {
                string[] req;
                deps.TryGetValue(name, out req);
                result.Add(new PluginChoice(helpers[name], Directory.Exists(Path.Combine(dest, name)), true, req));
            }
            return result.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    sealed partial class Job
    {
        // Only pass entries explicitly selected from the preview. A newly arrived
        // destination must never be treated as an approved reinstall.
        internal string ImportBatch(PluginChoice[] selected)
        {
            int added = 0, reinstalled = 0, failed = 0;
            for (int i = 0; i < selected.Length; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var choice = selected[i];
                progress("Importing " + choice.Name + " (" + (i + 1) + "/" + selected.Length + ")", i * 100 / selected.Length);
                bool uninstalled = false;
                try
                {
                    if (choice.Shared ? !Directory.Exists(choice.Path) : !Workspace.Entry(choice.Path))
                        throw new IOException((choice.Shared ? "Shared folder" : "Entry file") + " missing. Scan the folder again.");
                    Workspace.Add(root, choice.Name, choice.Path, name => {
                        if (!choice.Existing) throw new IOException("Already installed since the scan. Skipped.");
                        return true;
                    }, cancel, name => {
                        uninstalled = true;
                        log("Uninstalled " + name);
                    });
                    if (uninstalled) ++reinstalled; else ++added;
                    log("Added " + choice.Name);
                }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)) throw;
                    ++failed;
                    log("Skipped " + choice.Name + ". " + ex.Message);
                }
            }
            string summary = added + " added, " + reinstalled + " reinstalled, " + failed + " skipped";
            if (failed > 0) summary += ". See log.";
            if (added + reinstalled > 0) log("Build and apply when you want to load the changes in Discord.");
            return summary;
        }

        internal void ImportFolder(string source, Func<string, bool> reinstall)
        {
            string name = Path.GetFileName(source.TrimEnd('\\'));
            Workspace.Add(root, name, source, reinstall, cancel, n => log("Uninstalled " + n));
            log("Added " + name);
            foreach (string dep in PluginBatch.RequiredShared(source))
            {
                cancel.ThrowIfCancellationRequested();
                string depName = Path.GetFileName(dep);
                bool exists = Directory.Exists(Path.Combine(Workspace.Plugins(root), depName));
                if (exists && (reinstall == null || !reinstall(depName))) continue;
                Workspace.Add(root, depName, dep, n => true, cancel, n => log("Uninstalled " + n));
                log("Added shared folder " + depName);
            }
            log("Build and apply when you want to load the changes in Discord.");
        }
    }
}
