using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace EquicordManager
{
    sealed class PluginChoice
    {
        internal readonly string Path, Name;
        internal readonly bool Existing;

        internal PluginChoice(string path, bool existing)
        {
            Path = path;
            Name = System.IO.Path.GetFileName(path);
            Existing = existing;
        }
    }

    static class PluginBatch
    {
        internal static PluginChoice[] Scan(string root, string source)
        {
            Workspace.CheckRoot(root);
            string parent = Path.GetFullPath(source);
            string dest = Path.GetFullPath(Workspace.Plugins(root)).TrimEnd('\\') + "\\";
            if ((parent.TrimEnd('\\') + "\\").StartsWith(dest, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Select a source folder outside the installed plugins folder.");
            var result = new List<PluginChoice>();
            foreach (var path in Directory.EnumerateDirectories(parent))
            {
                string name = Path.GetFileName(path);
                if (name.StartsWith(".") || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
                    (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || !Workspace.Entry(path)) continue;
                if (dest.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(new PluginChoice(path, Directory.Exists(Path.Combine(dest, name))));
            }
            return result.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    sealed partial class Job
    {
        // Only pass entries explicitly selected from the preview. A newly arrived
        // destination must never be treated as an approved replacement.
        internal string ImportBatch(PluginChoice[] selected)
        {
            int added = 0, replaced = 0, failed = 0;
            for (int i = 0; i < selected.Length; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var choice = selected[i];
                progress("Importing " + choice.Name + " (" + (i + 1) + "/" + selected.Length + ")", i * 100 / selected.Length);
                bool replacing = false;
                try
                {
                    if (!Workspace.Entry(choice.Path)) throw new IOException("Entry file missing. Scan the folder again.");
                    Workspace.Add(root, choice.Name, choice.Path, name => {
                        if (!choice.Existing) throw new IOException("Already installed since the scan. Skipped.");
                        replacing = true;
                        return true;
                    }, cancel);
                    if (replacing) ++replaced; else ++added;
                    log((replacing ? "Replaced " : "Added ") + choice.Name);
                }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)) throw;
                    ++failed;
                    log("Skipped " + choice.Name + ". " + ex.Message);
                }
            }
            string summary = added + " added, " + replaced + " replaced, " + failed + " skipped";
            if (failed > 0) summary += ". See log.";
            if (added + replaced > 0) log("Build and apply when you want to load the changes in Discord.");
            return summary;
        }
    }
}
