using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using VirgilPatch;

// Patch Manager + Update: parked patches are never updated; turned back on, an old version (v3) updates to the published one (v6).
// Compile with RepairTests.cs (for RepairSource) and /main:PatchManagerUpdateTests. Pass a new, empty scratch folder.
class PatchManagerUpdateTests
{
    static int failures;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) failures++; }
    static byte[] B(string s) { return Encoding.UTF8.GetBytes(s); }

    static int Main(string[] args)
    {
        string scratch = args[0];
        Directory.CreateDirectory(scratch);
        if (Directory.EnumerateFileSystemEntries(scratch).Any()) { Console.WriteLine("Scratch must be empty."); return 2; }
        Config.StateDir = Path.Combine(scratch, "state");
        PatchParking.GameRunningOverride = () => false;
        string retail = Path.Combine(scratch, "Epsilon", "_retail_");
        Directory.CreateDirectory(Path.Combine(retail, "Patches"));
        File.WriteAllText(Path.Combine(retail, "Wow.exe"), "fake");
        var state = new State { patches_dir = Path.Combine(retail, "Patches") };

        // v3 of both patches is installed
        var source = new RepairSource();
        source.Publish(new Dictionary<string, Dictionary<string, byte[]>> {
            { "Old", new Dictionary<string, byte[]> { { "a.m2", B("old v3 a") }, { "b.blp", B("old v3 b") } } },
            { "Main", new Dictionary<string, byte[]> { { "m.m2", B("main v3") } } } });
        var u = new Updater(source, state);
        var plan = u.Check(null); u.Apply(plan, CancellationToken.None);
        Check(File.ReadAllText(Path.Combine(state.patches_dir, "Old", "a.m2")) == "old v3 a", "v3 installed");

        // Park "Old" for "9 months"
        PatchParking.Apply(state.patches_dir, PatchParking.Plan(state.patches_dir, new[] { "Main" }), CancellationToken.None, null);
        Check(PatchParking.IsParked(state.patches_dir, "Old"), "Old parked in PatchesOFF");

        // v6 published for both
        source = new RepairSource();
        source.Publish(new Dictionary<string, Dictionary<string, byte[]>> {
            { "Old", new Dictionary<string, byte[]> { { "a.m2", B("new v6 a") }, { "b.blp", B("old v3 b") }, { "c.skin", B("new v6 c") } } },
            { "Main", new Dictionary<string, byte[]> { { "m.m2", B("main v6") } } } });
        u = new Updater(source, state);

        // Update all: Main updates, parked Old is skipped and nothing lands in Patches
        plan = u.Check(null);
        Check(!plan.Patches.Contains("Old"), "Update all skips the parked patch");
        u.Apply(plan, CancellationToken.None);
        Check(File.ReadAllText(Path.Combine(state.patches_dir, "Main", "m.m2")) == "main v6", "Ticked patch updated to v6");
        Check(!Directory.Exists(Path.Combine(state.patches_dir, "Old")), "Parked patch was not re-downloaded into Patches");
        string off = Path.Combine(retail, "PatchesOFF", "Old");
        Check(File.ReadAllText(Path.Combine(off, "a.m2")) == "old v3 a" && !source.Downloads.Any(d => d.Contains("/Old/")), "PatchesOFF untouched, nothing downloaded for it");
        bool refused = false; try { u.Check(new[] { "Old" }); } catch (InvalidDataException) { refused = true; }
        Check(refused, "Choosing only a parked patch is refused");

        // Turn Old back on, then Update: v3 -> v6, only changed/new files downloaded
        PatchParking.Apply(state.patches_dir, PatchParking.Plan(state.patches_dir, new[] { "Main", "Old" }), CancellationToken.None, null);
        source.Downloads.Clear();
        plan = u.Check(null);
        Check(plan.Patches.Contains("Old") && !plan.UpToDate, "Turned-on patch is scanned and found out of date");
        u.Apply(plan, CancellationToken.None);
        string on = Path.Combine(state.patches_dir, "Old");
        Check(File.ReadAllText(Path.Combine(on, "a.m2")) == "new v6 a" && File.ReadAllText(Path.Combine(on, "c.skin")) == "new v6 c", "Turned-on patch updated from v3 to v6");
        Check(!source.Downloads.Any(d => d.EndsWith("/b.blp")), "Unchanged file not downloaded again");
        Check(u.Check(null).UpToDate, "Everything up to date afterwards");

        Console.WriteLine(failures == 0 ? "ALL PASSED" : failures + " FAILED");
        return failures == 0 ? 0 : 1;
    }
}
