using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace VirgilPatch
{
    // Offline tests for Patch Manager. Pass a new, empty scratch folder. Builds a fake Epsilon layout inside it.
    static class PatchManagerTests
    {
        static int failures;
        static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) failures++; }
        static void Throws(Action a, string what) { try { a(); Check(false, what); } catch (Exception) { Check(true, what); } }

        static string Fake(string root, params string[] patches)
        {
            string retail = Path.Combine(root, "Epsilon", "_retail_");
            Directory.CreateDirectory(Path.Combine(retail, "Patches"));
            File.WriteAllText(Path.Combine(retail, "Wow.exe"), "fake");
            foreach (var p in patches)
            {
                string dir = Path.Combine(retail, "Patches", p, "dbfilesclient");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(retail, "Patches", p, "patch.json"), "{\"files\":[]}");
                for (int i = 0; i < 25; i++) File.WriteAllText(Path.Combine(dir, "f" + i + ".db2"), p + i);
            }
            return Path.Combine(retail, "Patches");
        }

        static string Hash(string dir)
        {
            return string.Join("|", Directory.GetFiles(dir, "*", SearchOption.AllDirectories).OrderBy(f => f)
                .Select(f => f.Substring(dir.Length) + ":" + File.ReadAllText(f)));
        }

        [STAThread] static int Main(string[] args)
        {
            string scratch = args[0];
            if (Directory.Exists(scratch) && Directory.EnumerateFileSystemEntries(scratch).Any()) { Console.WriteLine("Scratch must be empty."); return 2; }
            Directory.CreateDirectory(scratch);
            Config.StateDir = Path.Combine(scratch, "state");
            PatchParking.GameRunningOverride = () => false;

            string patches = Fake(Path.Combine(scratch, "a"), "!Chronicles-TexturePatch(5.0.0)", "azeroth", "Chronicles-Northrend", "Farhin");
            string off = Path.Combine(Path.GetDirectoryName(patches), "PatchesOFF");
            string before = Hash(Path.Combine(patches, "Chronicles-Northrend"));

            Check(PatchParking.OffRoot(patches) == off, "PatchesOFF is the sibling of Patches");
            Check(!Directory.Exists(off), "Opening does not create PatchesOFF");
            Throws(() => PatchParking.OffRoot(Path.Combine(scratch, "a")), "Refuses a folder not named Patches");
            string noWow = Path.Combine(scratch, "nowow", "_retail_", "Patches"); Directory.CreateDirectory(noWow);
            Throws(() => PatchParking.OffRoot(noWow), "Refuses a Patches folder with no Wow.exe beside it");

            var plan = PatchParking.Plan(patches, new[] { "!Chronicles-TexturePatch(5.0.0)", "azeroth" });
            Check(plan.Count == 2 && plan.All(m => !m.TurnOn), "Plan parks exactly the 2 unticked patches");
            int done = PatchParking.Apply(patches, plan, CancellationToken.None, null);
            Check(done == 2, "Both folders moved");
            Check(Directory.Exists(Path.Combine(off, "Chronicles-Northrend")) && !Directory.Exists(Path.Combine(patches, "Chronicles-Northrend")), "Northrend parked whole");
            Check(Hash(Path.Combine(off, "Chronicles-Northrend")) == before, "Parked folder content is byte-identical");
            Check(PatchParking.IsParked(patches, "Farhin") && !PatchParking.IsParked(patches, "azeroth"), "IsParked reports correctly");
            Check(PatchParking.Unfinished(patches).Count == 0, "Finished run leaves no unfinished moves");

            // Turning back on
            var back = PatchParking.Plan(patches, new[] { "!Chronicles-TexturePatch(5.0.0)", "azeroth", "Farhin" });
            Check(back.Count == 1 && back[0].TurnOn && back[0].Name == "Farhin", "Plan turns Farhin back on only");
            PatchParking.Apply(patches, back, CancellationToken.None, null);
            Check(Directory.Exists(Path.Combine(patches, "Farhin")), "Farhin is back in Patches");

            // Stop between folders: cancel after first move, nothing half-moved
            var all = PatchParking.Plan(patches, new string[0]);
            using (var cts = new CancellationTokenSource())
            {
                int moved = PatchParking.Apply(patches, all, cts.Token, (d, total, what) => { if (d == 1) cts.Cancel(); });
                Check(moved == 1, "Stop takes effect after the current folder (1 moved)");
                var left = PatchParking.Unfinished(patches);
                Check(left.Count == all.Count - 1, "Journal reports the moves that did not happen yet");
                foreach (var e in PatchParking.List(patches)) Check(!e.Conflict, "No patch split across both folders: " + e.Name);
                PatchParking.Apply(patches, left, CancellationToken.None, null);
                Check(PatchParking.Unfinished(patches).Count == 0 && !Directory.EnumerateDirectories(patches).Any(), "Resume finishes the stopped run");
            }

            // Conflict: same name in both folders is never touched or merged
            Directory.CreateDirectory(Path.Combine(patches, "azeroth"));
            File.WriteAllText(Path.Combine(patches, "azeroth", "mine.txt"), "user file");
            var conflict = PatchParking.List(patches).First(e => e.Name == "azeroth");
            Check(conflict.Conflict, "Duplicate name is reported as a conflict");
            Check(!PatchParking.Plan(patches, new string[0]).Any(m => m.Name == "azeroth") &&
                  !PatchParking.Plan(patches, new[] { "azeroth" }).Any(m => m.Name == "azeroth"), "Conflict is never planned");
            Throws(() => PatchParking.Move(patches, new PatchMove { Name = "azeroth", TurnOn = true }), "Move refuses to overwrite or merge");
            Check(File.ReadAllText(Path.Combine(patches, "azeroth", "mine.txt")) == "user file", "Conflicting folder left untouched");

            // Unsafe names and game running
            Throws(() => PatchParking.Move(patches, new PatchMove { Name = "..\\Data", TurnOn = false }), "Refuses a path-escaping name");
            PatchParking.GameRunningOverride = () => true;
            Throws(() => PatchParking.Apply(patches, PatchParking.Plan(patches, new[] { "Farhin" }), CancellationToken.None, null), "Refuses while WoW or Epsilon runs");
            PatchParking.GameRunningOverride = () => false;

            // Junction inside Patches is skipped, never followed
            string target = Path.Combine(scratch, "elsewhere"); Directory.CreateDirectory(target); File.WriteAllText(Path.Combine(target, "keep.txt"), "x");
            var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c mklink /J \"" + Path.Combine(patches, "Linked") + "\" \"" + target + "\"") { UseShellExecute = false, CreateNoWindow = true });
            mk.WaitForExit();
            if (Directory.Exists(Path.Combine(patches, "Linked")))
            {
                Check(!PatchParking.List(patches).Any(e => e.Name == "Linked"), "Junction is not listed");
                Check(!PatchParking.Plan(patches, new string[0]).Any(m => m.Name == "Linked"), "Junction is never moved");
                Directory.Delete(Path.Combine(patches, "Linked"));   // removes the test junction only, not its target
                Check(File.Exists(Path.Combine(target, "keep.txt")), "Junction target untouched");
            }
            else Console.WriteLine("SKIP junction test (mklink unavailable)");

            // Moved into PatchesOFF by hand, under the versioned name Update gives folders
            string hand = Fake(Path.Combine(scratch, "hand"), "azeroth(5.0.0)", "Chronicles-Classic(5.0.0)", "Classic-Extra"), handOff = Path.Combine(Path.GetDirectoryName(hand), "PatchesOFF");
            Check(PatchParking.ParkedFolder(hand, "Chronicles-Classic", true) == null, "A live patch is not offline");
            Directory.CreateDirectory(handOff); Directory.Move(Path.Combine(hand, "Chronicles-Classic(5.0.0)"), Path.Combine(handOff, "Chronicles-Classic(5.0.0)"));
            Check(PatchParking.ParkedFolder(hand, "Chronicles-Classic", true) == "Chronicles-Classic(5.0.0)", "A patch moved offline by hand is found under its versioned name");
            Check(PatchParking.ParkedFolder(hand, "!Chronicles-Classic(3.0.0)", true) == null && PatchParking.ParkedFolder(hand, "Classic", true) == null && !PatchParking.IsParked(hand, "Chronicles-Classic"), "Only the same patch counts, and only for published versioned patches");
            Directory.CreateDirectory(Path.Combine(handOff, "Chronicles-Classic(3.1.0)"));
            Check(PatchParking.ParkedFolder(hand, "Chronicles-Classic(3.0.0)", true) == "Chronicles-Classic(5.0.0)", "Of two offline copies the newest is meant");
            Directory.CreateDirectory(Path.Combine(hand, "Chronicles-Classic(4.0.0)")); Check(PatchParking.ParkedFolder(hand, "Chronicles-Classic", true) == null, "Any live copy means it is live");
            Directory.Delete(Path.Combine(hand, "Chronicles-Classic(4.0.0)")); Directory.Delete(Path.Combine(handOff, "Chronicles-Classic(3.1.0)"));
            var gone = new List<string>(); var on = PatchParking.Resolve(new[] { "azeroth", "Chronicles-Classic(3.0.0)", "Nope" }, PatchParking.List(hand), gone);
            Check(on.SetEquals(new[] { "azeroth(5.0.0)", "Chronicles-Classic(5.0.0)" }) && gone.SequenceEqual(new[] { "Nope" }), "A loadout still knows patches that an update renamed");
            System.Threading.SynchronizationContext.SetSynchronizationContext(null);
            using (var w = new PatchManagerWindow(hand) { StartPosition = System.Windows.Forms.FormStartPosition.Manual, Location = new System.Drawing.Point(-4000, -4000) })
            {
                w.Show(); System.Windows.Forms.Application.DoEvents(); var box = w.Controls.OfType<System.Windows.Forms.CheckedListBox>().Single();
                Func<string> shown = () => string.Join("|", box.Items.Cast<object>().Select((o, i) => o + (box.GetItemChecked(i) ? "[x]" : "[ ]")));
                Check(shown() == "azeroth(5.0.0)   -  LIVE[x]|Chronicles-Classic(5.0.0)   -  OFFLINE[ ]|Classic-Extra   -  LIVE[x]", "Patch Manager shows LIVE and OFFLINE"); 
                box.SetItemChecked(2, false); Directory.Move(Path.Combine(hand, "azeroth(5.0.0)"), Path.Combine(handOff, "azeroth(5.0.0)"));
                var clock = System.Diagnostics.Stopwatch.StartNew(); while (!shown().StartsWith("azeroth(5.0.0)   -  OFFLINE") && clock.Elapsed.TotalSeconds < 10) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(20); }
                Check(shown() == "azeroth(5.0.0)   -  OFFLINE[ ]|Chronicles-Classic(5.0.0)   -  OFFLINE[ ]|Classic-Extra   -  LIVE[ ]", "A folder moved by hand is noticed by itself, and unapplied ticks are kept");
            }

            File.Delete(PatchManagerSettings.FilePath);   // the window above saved its first loadout
            // Loadouts
            var s = PatchManagerSettings.Load();
            Check(s.Loadouts.Count == 0, "No loadouts before first save");
            s.Loadouts[PatchManagerSettings.DefaultLoadout] = new List<string> { "azeroth", "!Chronicles-TexturePatch(5.0.0)" };
            s.Loadouts["My RP night"] = new List<string> { "Farhin" };
            s.Save();
            var r = PatchManagerSettings.Load();
            Check(r.Loadouts.Count == 2 && r.Loadouts["saturday chronicles loadout"].Count == 2, "Loadouts round-trip, names case-insensitive");
            File.WriteAllText(PatchManagerSettings.FilePath, "{\"loadouts\":{\"bad\":[\"..\\\\x\",\"ok\"],\"\":[\"a\"]}}");
            r = PatchManagerSettings.Load();
            Check(r.Loadouts.Count == 1 && r.Loadouts["bad"].SequenceEqual(new[] { "ok" }), "Unsafe patch names and empty loadout names are dropped");
            Check(PatchManagerSettings.CleanName("  x  ") == "x" && PatchManagerSettings.CleanName("") == null && PatchManagerSettings.CleanName(new string('a', 61)) == null, "Loadout names are validated");
            Check(PatchManagerWindow.IsYes("YES") && !PatchManagerWindow.IsYes("yes") && !PatchManagerWindow.IsYes("YES ") && !PatchManagerWindow.IsYes(""), "Consent needs exactly YES");

            // Nothing outside the fake _retail_ was created
            var created = Directory.GetDirectories(Path.Combine(scratch, "a", "Epsilon", "_retail_")).Select(Path.GetFileName).OrderBy(x => x).ToArray();
            Check(created.SequenceEqual(new[] { "Patches", "PatchesOFF" }), "Only Patches and PatchesOFF exist in _retail_");

            Console.WriteLine(failures == 0 ? "ALL PASSED" : failures + " FAILED");
            return failures == 0 ? 0 : 1;
        }
    }
}
