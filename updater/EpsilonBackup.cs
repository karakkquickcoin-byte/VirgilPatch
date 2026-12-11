using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace VirgilPatch
{
    sealed class EpsilonBackupFile
    {
        public string Name, Hash;
        public long Length, Ticks;
    }

    sealed class EpsilonSnapshot
    {
        public string Root;
        public readonly List<string> Directories = new List<string>();
        public readonly List<EpsilonBackupFile> Files = new List<EpsilonBackupFile>();
        public long Bytes { get { return Files.Sum(file => file.Length); } }
    }

    sealed class EpsilonRepairFile
    {
        public EpsilonBackupFile Backup, Current;
        public bool ModifiedSinceBackup { get { return Current != null && Current.Ticks != Backup.Ticks; } }
    }

    sealed class EpsilonRepairPlan
    {
        public EpsilonSnapshot Backup;
        public string Target;
        public readonly List<EpsilonRepairFile> Files = new List<EpsilonRepairFile>();
        public readonly List<string> MissingDirectories = new List<string>();
    }

    sealed class EpsilonBackupVerification
    {
        public int CheckedFiles, CheckedDirectories, Problems;
        public readonly List<string> Details = new List<string>();

        public void AddProblem(string name, string reason)
        {
            Problems++;
            if (Details.Count < 100) Details.Add(name + " — " + reason);
        }
    }


    static class EpsilonBackup
    {
        const string Manifest = "VirgilEpsilonBackup.bin";
        const string Payload = "Epsilon";
        const string PatchLock = "_retail_/Patches/.virgil-update.lock";
        const string Format = "Virgil Epsilon Backup 1";
        const int MaxEntries = 500000;
        const long MaxManifest = 128L * 1024 * 1024;
        const int BufferSize = 1024 * 1024;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetDiskFreeSpaceEx(string path, out ulong available, out ulong capacity, out ulong totalFree);

        static string ExistingDirectory(string path)
        {
            string full = Path.GetFullPath(path);
            if (!string.Equals(full, Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase))
                full = full.TrimEnd(Path.DirectorySeparatorChar);
            Safety.NoLinks(full);
            if (!Directory.Exists(full)) throw new DirectoryNotFoundException(full);
            return full;
        }

        static string Child(string root, string name) { return Safety.Under(root, name); }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
            FileMode mode, uint flags, IntPtr template);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

        static string DirectoryIdentity(string path)
        {
            const uint OpenDirectory = 0x02000000, UseNtVolumeName = 2;
            Safety.NoLinks(path);
            using (var handle = CreateFile(path, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
                FileMode.Open, OpenDirectory, IntPtr.Zero))
            {
                if (handle.IsInvalid)
                    throw new IOException("Could not verify folder location: " + path, new Win32Exception(Marshal.GetLastWin32Error()));
                var buffer = new StringBuilder(1024);
                uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, UseNtVolumeName);
                if (length == 0 || length >= buffer.Capacity)
                    throw new IOException("Could not verify physical folder location: " + path, new Win32Exception(Marshal.GetLastWin32Error()));
                return buffer.ToString().TrimEnd('\\');
            }
        }

        static void Separate(string first, string second)
        {
            first = DirectoryIdentity(first);
            second = DirectoryIdentity(second);
            if (first.Equals(second, StringComparison.OrdinalIgnoreCase) ||
                first.StartsWith(second + "\\", StringComparison.OrdinalIgnoreCase) ||
                second.StartsWith(first + "\\", StringComparison.OrdinalIgnoreCase))
                throw new IOException("The installation and backup locations must be separate folders.");
        }

        public static string Installation(string path, bool repair)
        {
            string root = ExistingDirectory(path);
            if (root.Equals(Path.GetPathRoot(root), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Select the Epsilon folder inside the drive.");
            bool exe = File.Exists(Child(root, "Epsilon.exe"));
            bool data = Directory.Exists(Child(root, "Data"));
            bool retail = Directory.Exists(Child(root, "_retail_"));
            bool backupPayload = File.Exists(Child(Path.GetDirectoryName(root), Manifest));
            if (backupPayload || File.Exists(Child(root, Manifest)) || (!repair && !(exe && data && retail)) ||
                (repair && !(exe || data || retail) && Directory.EnumerateFileSystemEntries(root).Any()))
                throw new IOException(repair ? "Select your damaged Epsilon installation or an empty folder for a full restore."
                    : "Select the main Epsilon folder containing Epsilon.exe, Data and _retail_.");
            return root;
        }

        public static string BackupDestination(string installation, string path)
        {
            string parent = ExistingDirectory(path);
            Separate(installation, parent);
            if (File.Exists(Child(parent, "Epsilon.exe")) || File.Exists(Child(parent, Manifest)))
                throw new IOException("Select a storage folder outside any Epsilon installation or existing backup.");
            return parent;
        }

        public static ulong Available(string path)
        {
            Safety.NoLinks(path);
            ulong free, capacity, totalFree;
            if (!GetDiskFreeSpaceEx(path, out free, out capacity, out totalFree))
                throw new IOException("Could not check destination free space.", new Win32Exception(Marshal.GetLastWin32Error()));
            return free;
        }

        public static void RequireSpace(string path, long bytes, int entries)
        {
            long estimate = checked(bytes + Math.Max(1024 * 1024, entries * 8192L));
            if (Available(path) < (ulong)estimate)
                throw new IOException("The destination needs about " + DisplaySize(estimate) + " free, including filesystem overhead.");
        }

        public static string DisplaySize(long bytes)
        {
            return bytes >= 1000000000 ? (bytes / 1000000000d).ToString("0.##") + " GB" :
                bytes >= 1000000 ? (bytes / 1000000d).ToString("0.##") + " MB" :
                bytes.ToString("N0") + " bytes";
        }

        public static void CheckGameClosed()
        {
            foreach (string name in new[] { "Wow", "Epsilon" })
            {
                Process[] processes = Process.GetProcessesByName(name);
                foreach (var process in processes) process.Dispose();
                if (processes.Length != 0)
                    throw new IOException("Close Epsilon and WoW before using backup or repair.");
            }
        }

        static FileStream HoldPatchLock(string root)
        {
            string patches = Child(root, "_retail_/Patches");
            return Directory.Exists(patches) ? Updater.AcquirePatchLock(patches) : null;
        }

        static EpsilonBackupFile Inspect(string name, string path)
        {
            var info = new FileInfo(path);
            return new EpsilonBackupFile { Name = name, Length = info.Length, Ticks = info.LastWriteTimeUtc.Ticks };
        }

        static bool SameMetadata(EpsilonBackupFile first, EpsilonBackupFile second)
        {
            return first.Length == second.Length && first.Ticks == second.Ticks;
        }

        public static EpsilonSnapshot Scan(string installation, CancellationToken cancel)
        {
            var snapshot = new EpsilonSnapshot { Root = Installation(installation, false) };
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var directories = new Queue<string>();
            directories.Enqueue("");
            while (directories.Count != 0)
            {
                cancel.ThrowIfCancellationRequested();
                string relative = directories.Dequeue();
                string folder = relative.Length == 0 ? snapshot.Root : Child(snapshot.Root, relative);
                foreach (string entry in Directory.EnumerateFileSystemEntries(folder))
                {
                    cancel.ThrowIfCancellationRequested();
                    string name = (relative.Length == 0 ? "" : relative + "/") + Path.GetFileName(entry);
                    if (name.Equals(PatchLock, StringComparison.OrdinalIgnoreCase)) continue;
                    string path = Child(snapshot.Root, name);
                    if (!names.Add(name) || names.Count > MaxEntries)
                        throw new IOException("The installation contains too many entries or conflicting names: " + name);
                    if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
                    {
                        snapshot.Directories.Add(name);
                        directories.Enqueue(name);
                    }
                    else snapshot.Files.Add(Inspect(name, path));
                }
            }
            return snapshot;
        }

        static string Hash(Stream input, Stream output, byte[] buffer, CancellationToken cancel, Action<int> progress)
        {
            using (var sha = SHA256.Create())
            {
                int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (output != null) output.Write(buffer, 0, count);
                    sha.TransformBlock(buffer, 0, count, buffer, 0);
                    if (progress != null) progress(count);
                }
                sha.TransformFinalBlock(buffer, 0, 0);
                return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
            }
        }

        static string HashFile(string path, byte[] buffer, CancellationToken cancel, Action<int> progress = null)
        {
            Safety.NoLinks(path);
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan))
                return Hash(input, null, buffer, cancel, progress);
        }

        static string CopyVerified(string source, string target, EpsilonBackupFile expected, byte[] buffer,
            CancellationToken cancel, Action<int> progress)
        {
            Safety.NoLinks(source);
            Safety.NoLinks(target);
            string hash;
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan))
            {
                if (input.Length != expected.Length) throw new IOException("File size changed: " + expected.Name);
                using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    hash = Hash(input, output, buffer, cancel, progress);
                    output.Flush(true);
                }
            }
            if ((expected.Hash != null && hash != expected.Hash) || HashFile(target, buffer, cancel) != hash)
                throw new IOException("Checksum verification failed: " + expected.Name);
            File.SetLastWriteTimeUtc(target, new DateTime(expected.Ticks, DateTimeKind.Utc));
            return hash;
        }

        static string NewName(string prefix)
        {
            return prefix + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 12);
        }

        static void WriteManifest(string path, EpsilonSnapshot snapshot)
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Format);
                writer.Write(snapshot.Directories.Count);
                foreach (string directory in snapshot.Directories) writer.Write(directory);
                writer.Write(snapshot.Files.Count);
                foreach (var file in snapshot.Files)
                {
                    writer.Write(file.Name);
                    writer.Write(file.Length);
                    writer.Write(file.Ticks);
                    writer.Write(file.Hash);
                }
                writer.Flush();
                if (stream.Length > MaxManifest) throw new IOException("Backup metadata exceeds the supported size.");
                stream.Flush(true);
            }
        }

        public static string Create(EpsilonSnapshot snapshot, string destination, CancellationToken cancel, Action<long> progress, Action checkGameClosed = null)
        {
            var checkGame = checkGameClosed ?? CheckGameClosed;
            string source = Installation(snapshot.Root, false);
            string parent = BackupDestination(source, destination);
            RequireSpace(parent, snapshot.Bytes, snapshot.Files.Count + snapshot.Directories.Count);
            string name = NewName("Epsilon Backup ");
            string staging = Child(parent, name + " (incomplete)");
            string completed = Child(parent, name);
            var buffer = new byte[BufferSize];
            long copied = 0;
            bool started = false;
            var gameCheck = Stopwatch.StartNew();
            try
            {
                checkGame();
                using (HoldPatchLock(source))
                {
                    cancel.ThrowIfCancellationRequested();
                    if (Directory.Exists(staging)) throw new IOException("Backup work folder already exists.");
                    Directory.CreateDirectory(staging);
                    started = true;
                    string payload = Child(staging, Payload);
                    Directory.CreateDirectory(payload);
                    foreach (string folder in snapshot.Directories)
                        Directory.CreateDirectory(Child(payload, folder));
                    foreach (var file in snapshot.Files)
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (gameCheck.ElapsedMilliseconds >= 1000) { checkGame(); gameCheck.Restart(); }
                        string original = Child(source, file.Name);
                        if (!SameMetadata(file, Inspect(file.Name, original)))
                            throw new IOException("The installation changed after the size check: " + file.Name);
                        file.Hash = CopyVerified(original, Child(payload, file.Name), file, buffer, cancel,
                            count => { copied += count; if (progress != null) progress(copied); });
                    }
                    var current = Scan(source, cancel);
                    var originals = snapshot.Files.ToDictionary(file => file.Name, StringComparer.Ordinal);
                    if (current.Files.Count != snapshot.Files.Count ||
                        !new HashSet<string>(snapshot.Directories, StringComparer.Ordinal).SetEquals(current.Directories) ||
                        current.Files.Any(file => !originals.ContainsKey(file.Name) || !SameMetadata(file, originals[file.Name])))
                        throw new IOException("The installation changed during backup. Close other applications using it and retry.");
                    WriteManifest(Child(staging, Manifest), snapshot);
                    checkGame();
                    cancel.ThrowIfCancellationRequested();
                    Directory.Move(staging, completed);
                    return completed;
                }
            }
            catch (Exception ex)
            {
                if (!started) throw;
                throw new IOException((ex is OperationCanceledException ? "Backup cancelled." : ex.Message) +
                    "\r\n\r\nIncomplete copy kept at:\r\n" + staging, ex);
            }
        }

        static int ReadCount(BinaryReader reader, int remaining)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > remaining) throw new InvalidDataException("Invalid backup entry count.");
            return count;
        }

        public static EpsilonSnapshot ReadBackup(string path, CancellationToken cancel)
        {
            string container = ExistingDirectory(path);
            var snapshot = new EpsilonSnapshot { Root = ExistingDirectory(Child(container, Payload)) };
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dirs = new HashSet<string>(StringComparer.Ordinal);
            using (var stream = new FileStream(Child(container, Manifest), FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new BinaryReader(stream))
            {
                if (container.EndsWith(" (incomplete)", StringComparison.OrdinalIgnoreCase) ||
                    stream.Length > MaxManifest || reader.ReadString() != Format)
                    throw new InvalidDataException("Select a completed backup created by Virgil.");
                int count = ReadCount(reader, MaxEntries);
                for (int i = 0; i < count; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    string name = reader.ReadString();
                    Safety.Relative(name);
                    if (!names.Add(name)) throw new InvalidDataException("Duplicate backup path: " + name);
                    int slash = name.LastIndexOf('/');
                    if (slash >= 0 && !dirs.Contains(name.Substring(0, slash)))
                        throw new InvalidDataException("Missing parent in backup metadata: " + name);
                    dirs.Add(name);
                    snapshot.Directories.Add(name);
                }
                int files = ReadCount(reader, MaxEntries - count);
                for (int i = 0; i < files; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    var file = new EpsilonBackupFile {
                        Name = reader.ReadString(), Length = reader.ReadInt64(), Ticks = reader.ReadInt64(), Hash = reader.ReadString()
                    };
                    Safety.Relative(file.Name);
                    int slash = file.Name.LastIndexOf('/');
                    if (file.Name.Equals(PatchLock, StringComparison.OrdinalIgnoreCase) ||
                        (slash >= 0 && !dirs.Contains(file.Name.Substring(0, slash))) ||
                        !names.Add(file.Name) || file.Length < 0 || file.Ticks < 0 || file.Ticks > DateTime.MaxValue.Ticks ||
                        file.Hash.Length != 64 || file.Hash.Any(ch => !(ch >= '0' && ch <= '9') && !(ch >= 'a' && ch <= 'f')))
                        throw new InvalidDataException("Invalid backup entry: " + file.Name);
                    snapshot.Files.Add(file);
                }
                if (stream.Position != stream.Length || !dirs.Contains("Data", StringComparer.OrdinalIgnoreCase) ||
                    !dirs.Contains("_retail_", StringComparer.OrdinalIgnoreCase) ||
                    !snapshot.Files.Any(file => file.Name.Equals("Epsilon.exe", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Backup metadata does not describe a complete Epsilon installation.");
            }
            return snapshot;
        }

        public static EpsilonBackupVerification Verify(EpsilonSnapshot snapshot, CancellationToken cancel, Action<long> progress)
        {
            var result = new EpsilonBackupVerification();
            var buffer = new byte[BufferSize];
            long bytes = 0;
            foreach (string name in snapshot.Directories)
            {
                cancel.ThrowIfCancellationRequested();
                result.CheckedDirectories++;
                try
                {
                    if (!Directory.Exists(Child(snapshot.Root, name)))
                        result.AddProblem(name, "Folder is missing or inaccessible.");
                }
                catch (IOException ex)
                {
                    result.AddProblem(name, ex.Message);
                }
                catch (UnauthorizedAccessException ex) { result.AddProblem(name, ex.Message); }
                catch (InvalidDataException ex) { result.AddProblem(name, ex.Message); }
            }
            foreach (var file in snapshot.Files)
            {
                cancel.ThrowIfCancellationRequested();
                result.CheckedFiles++;
                try
                {
                    string path = Child(snapshot.Root, file.Name);
                    var before = Inspect(file.Name, path);
                    if (before.Length != file.Length)
                        result.AddProblem(file.Name, "File size differs from the backup record.");
                    else if (HashFile(path, buffer, cancel) != file.Hash)
                        result.AddProblem(file.Name, "SHA-256 checksum differs from the backup record.");
                    else if (!SameMetadata(before, Inspect(file.Name, path)))
                        result.AddProblem(file.Name, "File changed during verification.");
                }
                catch (IOException ex)
                {
                    result.AddProblem(file.Name, ex.Message);
                }
                catch (UnauthorizedAccessException ex) { result.AddProblem(file.Name, ex.Message); }
                catch (InvalidDataException ex) { result.AddProblem(file.Name, ex.Message); }
                bytes += file.Length;
                if (progress != null) progress(bytes);
            }
            cancel.ThrowIfCancellationRequested();
            return result;
        }


        public static EpsilonRepairPlan ScanRepair(string backupFolder, string target, CancellationToken cancel, Action<long> progress)
        {
            string container = ExistingDirectory(backupFolder);
            string installation = Installation(target, true);
            Separate(container, installation);
            var plan = new EpsilonRepairPlan { Backup = ReadBackup(container, cancel), Target = installation };
            var buffer = new byte[BufferSize];
            long scanned = 0;
            foreach (string folder in plan.Backup.Directories)
            {
                cancel.ThrowIfCancellationRequested();
                string path = Child(installation, folder);
                if (File.Exists(path)) throw new IOException("A file blocks a backup folder: " + path);
                if (!Directory.Exists(path)) plan.MissingDirectories.Add(folder);
            }
            foreach (var file in plan.Backup.Files)
            {
                cancel.ThrowIfCancellationRequested();
                string path = Child(installation, file.Name);
                if (Directory.Exists(path)) throw new IOException("A folder blocks a backup file: " + path);
                EpsilonBackupFile current = null;
                if (File.Exists(path))
                {
                    current = Inspect(file.Name, path);
                    current.Hash = HashFile(path, buffer, cancel);
                    if (!SameMetadata(current, Inspect(file.Name, path)))
                        throw new IOException("A file changed during the scan: " + file.Name);
                }
                if (current == null || current.Hash != file.Hash)
                    plan.Files.Add(new EpsilonRepairFile { Backup = file, Current = current });
                scanned += file.Length;
                if (progress != null) progress(scanned);
            }
            return plan;
        }

        public static string Repair(EpsilonRepairPlan plan, bool includeModified, CancellationToken cancel, Action<long> progress,
            Action checkGameClosed = null, Action applying = null)
        {
            var checkGame = checkGameClosed ?? CheckGameClosed;
            string target = Installation(plan.Target, true);
            string parent = Path.GetDirectoryName(target);
            var files = plan.Files.Where(file => includeModified || !file.ModifiedSinceBackup).ToList();
            if (files.Count == 0 && plan.MissingDirectories.Count == 0) return null;
            RequireSpace(parent, files.Sum(file => file.Backup.Length), files.Count + plan.MissingDirectories.Count);
            string recovery = Child(parent, NewName("Epsilon Repair "));
            string staged = Child(recovery, "Staged");
            string originals = Child(recovery, "Originals");
            var buffer = new byte[BufferSize];
            long copied = 0;
            int restored = 0;
            bool started = false;
            var gameCheck = Stopwatch.StartNew();
            try
            {
                checkGame();
                using (HoldPatchLock(target))
                {
                    cancel.ThrowIfCancellationRequested();
                    if (Directory.Exists(recovery)) throw new IOException("Repair work folder already exists.");
                    Directory.CreateDirectory(staged);
                    started = true;
                    // Verify every needed backup file before touching the installation.
                    foreach (var file in files)
                    {
                        cancel.ThrowIfCancellationRequested();
                        string temporary = Child(staged, file.Backup.Name);
                        Directory.CreateDirectory(Path.GetDirectoryName(temporary));
                        CopyVerified(Child(plan.Backup.Root, file.Backup.Name), temporary, file.Backup, buffer, cancel,
                            count => { copied += count; if (progress != null) progress(copied); });
                    }
                    checkGame();
                    if (applying != null) applying();
                    foreach (string folder in plan.MissingDirectories)
                    {
                        cancel.ThrowIfCancellationRequested();
                        Directory.CreateDirectory(Child(target, folder));
                    }
                    foreach (var file in files)
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (gameCheck.ElapsedMilliseconds >= 1000) { checkGame(); gameCheck.Restart(); }
                        string original = Child(target, file.Backup.Name);
                        string replacement = Child(staged, file.Backup.Name);
                        if (file.Current == null)
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(original));
                            File.Move(replacement, original);
                        }
                        else
                        {
                            if (!SameMetadata(file.Current, Inspect(file.Backup.Name, original)) ||
                                HashFile(original, buffer, cancel) != file.Current.Hash)
                                throw new IOException("The installation changed after the repair preview: " + file.Backup.Name);
                            string saved = Child(originals, file.Backup.Name);
                            Directory.CreateDirectory(Path.GetDirectoryName(saved));
                            try { File.Replace(replacement, original, saved, false); }
                        catch (IOException)
                        {
                            if (!File.Exists(original) && File.Exists(saved)) File.Move(saved, original);
                            throw;
                        }
                        }
                        restored++;
                    }
                    return recovery;
                }
            }
            catch (Exception ex)
            {
                if (!started) throw;
                throw new IOException((ex is OperationCanceledException ? "Repair cancelled." : ex.Message) +
                    "\r\nFiles restored: " + restored + "\r\nRepair files kept at:\r\n" + recovery, ex);
            }
        }
    }
}
