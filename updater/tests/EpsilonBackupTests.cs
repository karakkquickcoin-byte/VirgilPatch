using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using VirgilPatch;

static class EpsilonBackupTests
{
    static readonly DateTime SnapshotTime = new DateTime(2026, 1, 2, 3, 4, 0, DateTimeKind.Utc);
    static readonly CancellationToken NoCancel = CancellationToken.None;
    static int assertions;
    static readonly Action FixtureIsOffline = delegate { };

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        assertions++;
    }

    static T Rejected<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T ex) { assertions++; return ex; }
        throw new Exception(message);
    }

    static string Put(string root, string name, string text, DateTime? when = null)
    {
        string file = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(file));
        File.WriteAllText(file, text);
        File.SetLastWriteTimeUtc(file, when ?? SnapshotTime);
        return file;
    }

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            string root = Path.GetFullPath(args[0]);
            string live = Directory.CreateDirectory(Path.Combine(root, "Installations", "Epsilon")).FullName;
            string store = Directory.CreateDirectory(Path.Combine(root, "Backups")).FullName;
            Put(live, "Epsilon.exe", "fake launcher");
            string missing = Put(live, @"Data\missing.bin", "missing");
            string broken = Put(live, @"Data\broken.bin", "working");
            string newer = Put(live, @"_retail_\newer.bin", "old");
            string unchanged = Put(live, @"_retail_\Patches\custom\same.blp", "same");
            Directory.CreateDirectory(Path.Combine(live, @"_retail_\empty"));
            string folder = Path.GetDirectoryName(unchanged);
            string patches = Path.GetDirectoryName(folder);

            Rejected<IOException>(() => EpsilonBackup.BackupDestination(live, Path.Combine(live, "Data")), "Nested destination accepted.");
            Rejected<IOException>(() => EpsilonBackup.BackupDestination(live, Path.GetDirectoryName(live)), "Overlapping parent accepted.");
            Rejected<IOException>(() => EpsilonBackup.RequireSpace(store, long.MaxValue / 2, 1), "Insufficient space accepted.");
            Rejected<IOException>(() => EpsilonBackup.Installation(Path.Combine(live, "Data"), false), "Non-installation accepted.");
            var snapshot = EpsilonBackup.Scan(live, NoCancel);
            Check(snapshot.Files.Count == 5 &&
                snapshot.Bytes == Directory.GetFiles(live, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length),
                "Incorrect backup size or file count.");
            using (Updater.AcquirePatchLock(patches))
                Rejected<IOException>(() => EpsilonBackup.Create(snapshot, store, NoCancel, null, FixtureIsOffline), "Concurrent patch writer accepted.");
            using (var stop = new CancellationTokenSource())
            {
                var cancellation = Rejected<IOException>(() => EpsilonBackup.Create(snapshot, store, stop.Token, _ => stop.Cancel(), FixtureIsOffline),
                    "Cancelled backup was accepted.");
                Check(cancellation.InnerException is OperationCanceledException, cancellation.ToString());
            }
            var partial = Directory.GetDirectories(store).Single();
            Check(partial.EndsWith(" (incomplete)"), "Cancelled backup appeared complete.");
            Rejected<IOException>(() => EpsilonBackup.ReadBackup(partial, NoCancel), "Incomplete backup could be used for repair.");

            string backup = EpsilonBackup.Create(snapshot, store, NoCancel, null, FixtureIsOffline);
            var saved = EpsilonBackup.ReadBackup(backup, NoCancel);
            Check(saved.Files.Count == snapshot.Files.Count && saved.Bytes == snapshot.Bytes, "Published backup differs from the plan.");
            Check(Directory.Exists(Path.Combine(saved.Root, @"_retail_\empty")), "The backup omitted an empty directory.");
            Check(!File.Exists(Path.Combine(saved.Root, @"_retail_\Patches\.virgil-update.lock")), "Updater lock was copied into the backup.");
            Rejected<IOException>(() => EpsilonBackup.Installation(saved.Root, true), "A completed backup could be selected as an installation.");
            Check(EpsilonBackup.ScanRepair(backup, live, NoCancel, null).Files.Count == 0, "Fresh backup did not match installation.");

            var unmodified = EpsilonBackup.Verify(saved, NoCancel, null);
            Check(unmodified.Problems == 0 && unmodified.CheckedFiles == 5 &&
                unmodified.CheckedDirectories == saved.Directories.Count, "A healthy backup did not verify.");
            string verifyWrongHash = Path.Combine(saved.Root, @"Data\broken.bin");
            string verifyWrongSize = Path.Combine(saved.Root, @"Data\missing.bin");
            string verifyMissing = Path.Combine(saved.Root, @"_retail_\newer.bin");
            string verifyMissingFolder = Path.Combine(saved.Root, @"_retail_\empty");
            File.WriteAllText(verifyWrongHash, "badcopy");
            File.WriteAllText(verifyWrongSize, "wrong size");
            File.Delete(verifyMissing);
            Directory.Delete(verifyMissingFolder);
            var damaged = EpsilonBackup.Verify(saved, NoCancel, null);
            Check(damaged.Problems == 4 && damaged.Details.Any(item => item.Contains("SHA-256")) &&
                damaged.Details.Any(item => item.Contains("size differs")) &&
                damaged.Details.Any(item => item.StartsWith("_retail_/newer.bin")) &&
                damaged.Details.Any(item => item.StartsWith("_retail_/empty")), "Verification missed a broken file or folder.");
            Check(File.ReadAllText(verifyWrongHash) == "badcopy" && !File.Exists(verifyMissing) &&
                File.ReadAllText(newer) == "old", "Verification changed the spare or the live installation.");
            using (var stop = new CancellationTokenSource())
                Rejected<OperationCanceledException>(() => EpsilonBackup.Verify(saved, stop.Token, _ => stop.Cancel()),
                    "Backup verification ignored cancellation.");
            Put(saved.Root, @"Data\broken.bin", "working");
            Put(saved.Root, @"Data\missing.bin", "missing");
            Put(saved.Root, @"_retail_\newer.bin", "old");
            Directory.CreateDirectory(verifyMissingFolder);
            Check(EpsilonBackup.Verify(saved, NoCancel, null).Problems == 0, "The corrected spare did not verify.");


            File.Delete(missing);
            Put(live, @"Data\broken.bin", "damaged");
            Put(live, @"_retail_\newer.bin", "user's newer file", SnapshotTime.AddDays(1));
            string unrelated = Put(live, @"_retail_\Patches\custom\unrelated.blp", "leave alone");
            Directory.Delete(Path.Combine(live, @"_retail_\empty"));
            var changes = EpsilonBackup.ScanRepair(backup, live, NoCancel, null);
            Check(changes.Files.Count == 3 && changes.Files.Count(file => file.ModifiedSinceBackup) == 1 &&
                changes.MissingDirectories.Count == 1, "Preview did not distinguish missing, damaged and recently modified files.");
            string savedBroken = Path.Combine(saved.Root, @"Data\broken.bin");
            File.WriteAllText(savedBroken, "badcopy");
            Rejected<IOException>(() => EpsilonBackup.Repair(changes, false, NoCancel, null, FixtureIsOffline), "Corrupt spare passed verification.");
            Check(!File.Exists(missing) && File.ReadAllText(broken) == "damaged" && !Directory.Exists(Path.Combine(live, @"_retail_\empty")),
                "Repair modified the installation before all replacements passed verification.");
            File.WriteAllText(savedBroken, "working");
            string receipt = EpsilonBackup.Repair(changes, false, NoCancel, null, FixtureIsOffline);
            Check(File.ReadAllText(missing) == "missing" && File.ReadAllText(broken) == "working" &&
                Directory.Exists(Path.Combine(live, @"_retail_\empty")), "Default repair did not restore the missing and damaged data.");
            Check(File.ReadAllText(Path.Combine(receipt, @"Originals\Data\broken.bin")) == "damaged", "Replaced original was lost.");
            Check(File.ReadAllText(newer) == "user's newer file" && File.ReadAllText(unrelated) == "leave alone",
                "Default repair changed newer or unrelated files.");
            var remainder = EpsilonBackup.ScanRepair(backup, live, NoCancel, null);
            Check(remainder.Files.Count == 1 && remainder.Files[0].ModifiedSinceBackup, "Repair was not idempotent.");
            Put(live, @"_retail_\newer.bin", "changed since the preview", SnapshotTime.AddDays(2));
            Rejected<IOException>(() => EpsilonBackup.Repair(remainder, true, NoCancel, null, FixtureIsOffline), "Repair overwrote changes made after the preview.");
            Check(File.ReadAllText(newer) == "changed since the preview", "Changing file was overwritten.");
            remainder = EpsilonBackup.ScanRepair(backup, live, NoCancel, null);
            receipt = EpsilonBackup.Repair(remainder, true, NoCancel, null, FixtureIsOffline);
            Check(File.ReadAllText(newer) == "old" &&
                File.ReadAllText(Path.Combine(receipt, @"Originals\_retail_\newer.bin")) == "changed since the preview",
                "Opt-in rollback lost the previous version.");

            string restore = Directory.CreateDirectory(Path.Combine(root, "Installations", "Full restore")).FullName;
            var full = EpsilonBackup.ScanRepair(backup, restore, NoCancel, null);
            Check(full.Files.Count == 5 && full.Files.All(file => file.Current == null), "Full restore preview was incomplete.");
            EpsilonBackup.Repair(full, false, NoCancel, null, FixtureIsOffline);
            Check(EpsilonBackup.ScanRepair(backup, restore, NoCancel, null).Files.Count == 0, "Full restore does not match backup.");
            if (args.Length > 1)
            {
                Rejected<InvalidDataException>(() => EpsilonBackup.BackupDestination(live, args[1]), "Linked destination accepted.");
            }

            Application.EnableVisualStyles();
            using (var links = new LinksWindow())
            using (var window = new EpsilonBackupWindow())
            {
                Check(links.Controls.OfType<Button>().Count(button => button.Text == "Backup") == 1,
                    "Backup is missing from Guides & Links.");
                Check(window.Controls[0].Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>()
                    .Any(button => button.Text == "Repair from backup"), "Repair is missing from Backup.");
                Check(window.Controls[0].Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>()
                    .Any(button => button.Text == "Verify Backup"), "Verify Backup is missing from the Backup window.");
                Check(EpsilonBackupWindow.IsConfirmation("CONFIRM") && !EpsilonBackupWindow.IsConfirmation("confirm") &&
                    !EpsilonBackupWindow.IsConfirmation("CONFIRM ") && !EpsilonBackupWindow.IsConfirmation(""), "Confirmation is not exact and case sensitive.");
            }
            Console.WriteLine("PASS: " + assertions + " backup, repair, and menu checks.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
