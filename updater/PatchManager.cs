using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace VirgilPatch
{
    // Patch Manager: parks unused patch folders in _retail_\PatchesOFF so Epsilon stops reading them at launch.
    // Safety model:
    //  * Only two folders are ever touched: _retail_\Patches and its sibling _retail_\PatchesOFF (the only folder
    //    Virgil ever creates). Nothing outside the Epsilon installation, nothing is deleted, nothing is downloaded.
    //  * A patch folder moves as ONE rename on the same drive (Directory.Move), so it is never split. Stop takes
    //    effect between folders.
    //  * Never merges or overwrites: if the destination already has a folder with that name, the move is refused.
    //  * Refuses while WoW or the Epsilon launcher runs, refuses links/junctions, and keeps a journal so an
    //    interrupted run is reported and can be finished on next open.
    sealed class ParkedPatch
    {
        public string Name;
        public bool InPatches, InOff;
        public bool Conflict { get { return InPatches && InOff; } }
    }

    sealed class PatchMove
    {
        public string Name;
        public bool TurnOn;   // true: PatchesOFF -> Patches; false: Patches -> PatchesOFF
        public string Describe() { return (TurnOn ? "Turn on:  " : "Park off: ") + Name; }
    }

    static class PatchParking
    {
        internal const string OffFolderName = "PatchesOFF";
        internal const string JournalName = "virgil-patch-manager-journal.json";
        internal static Func<bool> GameRunningOverride;   // tests

        // Validates the layout and returns the sibling PatchesOFF path. Does not create anything.
        internal static string OffRoot(string patches)
        {
            if (string.IsNullOrWhiteSpace(patches)) throw new InvalidDataException("Choose your Epsilon _retail_\\Patches folder first.");
            string full = Path.GetFullPath(patches).TrimEnd(Path.DirectorySeparatorChar);
            if (!string.Equals(Path.GetFileName(full), "Patches", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Patch Manager only works on a folder named Patches.");
            string retail = Path.GetDirectoryName(full);
            if (retail == null || !string.Equals(Path.GetFileName(retail), "_retail_", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The Patches folder must be inside Epsilon's _retail_ folder.");
            Safety.NoLinks(full);
            if (!Directory.Exists(full)) throw new DirectoryNotFoundException("The Patches folder does not exist: " + full);
            if (!File.Exists(Path.Combine(retail, "Wow.exe")))
                throw new InvalidDataException("No Wow.exe next to this Patches folder, so it does not look like Epsilon's _retail_ folder.");
            string off = Path.Combine(retail, OffFolderName);
            Safety.NoLinks(off);
            if (!string.Equals(Path.GetPathRoot(full), Path.GetPathRoot(off), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Patches and PatchesOFF must be on the same drive.");
            return off;
        }

        internal static bool GameRunning()
        {
            if (GameRunningOverride != null) return GameRunningOverride();
            foreach (string name in new[] { "Wow", "Epsilon" })
            {
                Process[] found = Process.GetProcessesByName(name);
                foreach (var p in found) p.Dispose();
                if (found.Length != 0) return true;
            }
            return false;
        }

        internal static void RequireClosed()
        {
            if (GameRunning()) throw new IOException("Close WoW and the Epsilon launcher first. Patch folders cannot be moved while they are open.");
        }

        static IEnumerable<string> Folders(string root)
        {
            if (!Directory.Exists(root)) yield break;
            foreach (var dir in Directory.EnumerateDirectories(root).Take(256))
            {
                var attributes = File.GetAttributes(dir);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;     // never follow links or junctions
                string name = Path.GetFileName(dir);
                try { Safety.Patch(name); } catch (InvalidDataException) { continue; }
                yield return name;
            }
        }

        internal static List<ParkedPatch> List(string patches)
        {
            string off = OffRoot(patches);
            var map = new Dictionary<string, ParkedPatch>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in Folders(patches)) map[n] = new ParkedPatch { Name = n, InPatches = true };
            foreach (var n in Folders(off))
            {
                ParkedPatch e;
                if (!map.TryGetValue(n, out e)) map[n] = e = new ParkedPatch { Name = n };
                e.InOff = true;
            }
            return map.Values.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        // True when the patch exists only in PatchesOFF. Never throws: Update uses this to skip parked patches.
        internal static bool IsParked(string patches, string name, bool versioned = false) { return ParkedFolder(patches, name, versioned) != null; }

        // The folder in PatchesOFF that holds this patch, or null when it is live or not there. `versioned`: the folder may
        // have another version in its name, as Update names folders "Name(5.0.0)" and players move them by hand.
        internal static string ParkedFolder(string patches, string name, bool versioned)
        {
            try
            {
                string off = OffRoot(patches);
                Func<string, bool> same = f => f.Equals(name, StringComparison.OrdinalIgnoreCase) || (versioned && FolderMigration.IsVariant(name, f));
                if (Directory.Exists(Safety.Under(patches, name)) || Folders(patches).Any(same)) return null;
                return Folders(off).Where(same).OrderByDescending(f => FolderMigration.Rank(Safety.Under(off, f)))
                    .ThenBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            }
            catch (Exception) { return null; }
        }

        // The folders a loadout's patch names mean today. A folder that was renamed by an update still counts.
        internal static HashSet<string> Resolve(IEnumerable<string> wanted, IList<ParkedPatch> entries, List<string> missing)
        {
            var on = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in wanted)
            {
                var found = entries.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    ?? entries.Where(e => FolderMigration.IsVariant(name, e.Name)).OrderByDescending(e => e.InPatches).FirstOrDefault();
                if (found != null) on.Add(found.Name); else missing.Add(name);
            }
            return on;
        }

        internal static List<PatchMove> Plan(string patches, ICollection<string> wantOn)
        {
            var moves = new List<PatchMove>();
            foreach (var e in List(patches))
            {
                if (e.Conflict) continue;                     // shown as a problem in the window; never touched
                bool on = wantOn.Contains(e.Name, StringComparer.OrdinalIgnoreCase);
                if (on && !e.InPatches) moves.Add(new PatchMove { Name = e.Name, TurnOn = true });
                if (!on && e.InPatches) moves.Add(new PatchMove { Name = e.Name, TurnOn = false });
            }
            return moves;
        }

        // Moves one whole folder with a single same-drive rename. Throws without changing anything on any problem.
        internal static void Move(string patches, PatchMove move)
        {
            Safety.Patch(move.Name);
            string off = OffRoot(patches);
            if (!move.TurnOn && !Directory.Exists(off))
            {
                Directory.CreateDirectory(off);               // the only folder Virgil ever creates
                Safety.NoLinks(off);
            }
            string from = Safety.Under(move.TurnOn ? off : patches, move.Name);
            string to = Safety.Under(move.TurnOn ? patches : off, move.Name);
            if (!Directory.Exists(from)) throw new DirectoryNotFoundException(move.Name + " is no longer where Patch Manager expected it.");
            if ((File.GetAttributes(from) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException(move.Name + " is a link or junction; it is not moved.");
            if (Directory.Exists(to) || File.Exists(to)) throw new IOException(move.Name + " already exists in " + (move.TurnOn ? "Patches" : "PatchesOFF") + ". Nothing was merged or overwritten.");
            Directory.Move(from, to);
        }

        // ---------------------------------------------------------------- journal
        static string JournalPath(string patches) { return Path.Combine(OffRoot(patches), JournalName); }

        internal static void WriteJournal(string patches, IList<PatchMove> moves, int done)
        {
            string off = OffRoot(patches);
            if (!Directory.Exists(off)) return;               // nothing parked yet and nothing to record
            var data = new Dictionary<string, object> {
                { "version", 1 }, { "updated", DateTime.UtcNow.ToString("o") }, { "done", done },
                { "moves", moves.Select(m => new Dictionary<string, object> { { "name", m.Name }, { "turn_on", m.TurnOn } }).ToList() } };
            string path = JournalPath(patches), temp = path + ".tmp";
            Safety.NoLinks(path);
            File.WriteAllText(temp, new JavaScriptSerializer().Serialize(data), Encoding.UTF8);
            if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
        }

        // Returns the moves of an unfinished run that have not happened yet (checked against the folders as they are now).
        internal static List<PatchMove> Unfinished(string patches)
        {
            var left = new List<PatchMove>();
            try
            {
                string path = JournalPath(patches);
                Safety.NoLinks(path);
                if (!File.Exists(path) || new FileInfo(path).Length > Safety.MaxMetadataBytes) return left;
                var d = StrictJson.Read(File.ReadAllBytes(path), (int)Safety.MaxMetadataBytes);
                object v;
                if (!d.TryGetValue("moves", out v) || !(v is System.Collections.IEnumerable)) return left;
                string off = OffRoot(patches);
                foreach (var item in ((System.Collections.IEnumerable)v).OfType<Dictionary<string, object>>().Take(256))
                {
                    object n, t;
                    if (!item.TryGetValue("name", out n) || !(n is string) || !item.TryGetValue("turn_on", out t) || !(t is bool)) continue;
                    var m = new PatchMove { Name = (string)n, TurnOn = (bool)t };
                    try { Safety.Patch(m.Name); } catch (InvalidDataException) { continue; }
                    bool inOn = Directory.Exists(Safety.Under(patches, m.Name)), inOff = Directory.Exists(Safety.Under(off, m.Name));
                    if (m.TurnOn ? (!inOn && inOff) : (inOn && !inOff)) left.Add(m);
                }
            }
            catch (Exception) { }
            return left;
        }

        // Applies moves one folder at a time. Stop (cancel) is honoured between folders only.
        internal static int Apply(string patches, IList<PatchMove> moves, CancellationToken cancel, Action<int, int, string> progress)
        {
            RequireClosed();
            int done = 0;
            WriteJournal(patches, moves, 0);
            foreach (var move in moves)
            {
                if (cancel.IsCancellationRequested) break;
                RequireClosed();
                if (progress != null) progress(done, moves.Count, move.Describe());
                Move(patches, move);
                done++;
                WriteJournal(patches, moves, done);
                if (progress != null) progress(done, moves.Count, move.Describe());
            }
            return done;
        }
    }

    // Loadouts and the remembered folder, in Virgil's own settings folder (never inside the game).
    sealed class PatchManagerSettings
    {
        internal const string DefaultLoadout = "Saturday Chronicles Loadout";
        internal const int MaxLoadouts = 32, MaxNameLength = 60;
        public Dictionary<string, List<string>> Loadouts = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        internal static string FilePath { get { return Path.Combine(Config.StateDir, "patch-manager.json"); } }

        internal static string CleanName(string name)
        {
            name = (name ?? "").Trim();
            if (name.Length == 0 || name.Length > MaxNameLength || name.Any(char.IsControl)) return null;
            return name;
        }

        internal static PatchManagerSettings Load()
        {
            var s = new PatchManagerSettings();
            try
            {
                Safety.NoLinks(FilePath);
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length <= Safety.MaxMetadataBytes)
                {
                    var d = StrictJson.Read(File.ReadAllBytes(FilePath), (int)Safety.MaxMetadataBytes);
                    object v;
                    if (d.TryGetValue("loadouts", out v) && v is Dictionary<string, object>)
                        foreach (var pair in ((Dictionary<string, object>)v).Take(MaxLoadouts))
                        {
                            string name = CleanName(pair.Key);
                            if (name == null || !(pair.Value is System.Collections.IEnumerable) || pair.Value is string) continue;
                            var patches = new List<string>();
                            foreach (var p in ((System.Collections.IEnumerable)pair.Value).OfType<string>().Take(128))
                                try { Safety.Patch(p); patches.Add(p); } catch (InvalidDataException) { }
                            s.Loadouts[name] = patches;
                        }
                }
            }
            catch (Exception) { }
            return s;
        }

        internal void Save()
        {
            Directory.CreateDirectory(Config.StateDir);
            Safety.NoLinks(FilePath);
            var data = new Dictionary<string, object> { { "version", 1 }, { "loadouts", Loadouts.ToDictionary(p => p.Key, p => (object)p.Value) } };
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, new JavaScriptSerializer().Serialize(data), Encoding.UTF8);
            if (File.Exists(FilePath)) File.Replace(temp, FilePath, null); else File.Move(temp, FilePath);
        }
    }
}
