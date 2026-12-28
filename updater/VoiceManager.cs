using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace VirgilPatch
{
    // Voice Manager: installs the Spoken Players addon and its race voices into the selected Epsilon installation.
    // Safety model:
    //  * Every folder is derived from ONE validated Epsilon installation (all six layout markers). There is no way to
    //    name another destination, and every write is checked to be inside the five folders listed in VoiceLayout.
    //  * Only files whose size and SHA-256 are compiled into this program (VoicePins) can be installed or run.
    //  * Downloads: two fixed https hosts; only Hugging Face may redirect, and only to its own file servers.
    //  * The administrator step takes one argument (the Patches folder), repeats every check itself, keeps the checked
    //    files open so they cannot be swapped, and creates the voice folder read-only for normal programs.
    sealed class VoiceLayout
    {
        public string Patches, Main, Retail, Interface, AddOns, Addon, Backups, Stage, Download, DownloadVoices, Voices;

        internal static VoiceLayout Resolve(string patches)
        {
            if (string.IsNullOrWhiteSpace(patches)) throw new InvalidDataException("Choose your Epsilon _retail_\\Patches folder first.");
            var found = InstallationFolders.Inspect(patches.TrimEnd((char)92, (char)47));
            if (!found.Valid)
                throw new InvalidDataException("This is not a complete Epsilon installation, so nothing was installed. " +
                    "Epsilon.exe, Data, _retail_\\Wow.exe, _retail_\\EpsilonAddon.dll and _retail_\\Patches must all be there.");
            if (!Regex.IsMatch(found.Main, @"\A[A-Za-z]:\\")) throw new InvalidDataException("Epsilon must be on a drive of this PC.");
            var x = new VoiceLayout { Patches = found.Root.TrimEnd('\\'), Main = found.Main, Retail = found.Retail };
            x.Interface = Path.Combine(x.Retail, "Interface");
            x.AddOns = Path.Combine(x.Interface, "AddOns");
            x.Addon = Path.Combine(x.AddOns, "SpokenPlayers");
            x.Backups = Path.Combine(x.Interface, "SpokenPlayersBackups");
            x.Stage = Path.Combine(x.Interface, "SpokenPlayersNew");
            x.Download = Path.Combine(x.Main, "SpokenPlayers-Download");
            x.DownloadVoices = Path.Combine(x.Download, "voices");
            x.Voices = Path.Combine(x.Main, "SpokenPlayers-Voices");
            return x;
        }

        // Only NTFS can keep the installed voice engine read-only for normal programs.
        internal static Func<string> FormatOverride;   // tests
        internal bool CanLock() { return (FormatOverride != null ? FormatOverride() : new DriveInfo(Main.Substring(0, 2)).DriveFormat) == "NTFS"; }

        // The folder lock: refuses any path outside this installation's own voice folders, and any link on the way.
        internal string Guard(string path)
        {
            string full = Path.GetFullPath(path);
            bool inside = new[] { Addon, Backups, Stage, Download, Voices }.Any(root =>
                full.Equals(root, StringComparison.OrdinalIgnoreCase) || full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase));
            if (!inside) throw new InvalidDataException("Voice Manager may only write inside its own folders in Epsilon.");
            Safety.NoLinks(full);
            return full;
        }
    }

    static class VoiceHash
    {
        internal static string Of(Stream stream, CancellationToken cancel = default(CancellationToken), Action<long> read = null)
        {
            using (var sha = SHA256.Create())
            {
                var buffer = new byte[1 << 20]; int n;
                while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    sha.TransformBlock(buffer, 0, n, null, 0);
                    if (read != null) read(n);
                }
                sha.TransformFinalBlock(buffer, 0, 0);
                return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
            }
        }

        internal static string OfFile(string path)
        {
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) return Of(f);
        }
    }

    // ---------------------------------------------------------------- the addon (embedded in this program)
    enum AddonState { Missing, Current, Different, Newer }

    static class VoiceAddon
    {
        internal const string Resource = "VirgilPatch.SpokenPlayersAddon";
        internal static Func<Stream> OpenOverride;   // tests

        internal static Dictionary<string, byte[]> Load()
        {
            var bytes = new MemoryStream();
            using (var s = OpenOverride != null ? OpenOverride() : typeof(VoiceAddon).Assembly.GetManifestResourceStream(Resource))
            {
                if (s == null) throw new InvalidDataException("The voice addon is missing from this launcher.");
                s.CopyTo(bytes);
            }
            bytes.Position = 0;
            if (VoiceHash.Of(bytes) != VoicePins.AddonZip) throw new InvalidDataException("The voice addon inside this launcher is damaged or was changed.");
            var pins = VoicePins.AddonFiles.Select(p => p.Split('|')).ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);
            var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            bytes.Position = 0;
            using (var zip = new ZipArchive(bytes, ZipArchiveMode.Read))
                foreach (var entry in zip.Entries)
                {
                    Safety.Relative(entry.FullName);
                    string pin;
                    if (!pins.TryGetValue(entry.FullName, out pin) || entry.Length > 4 * 1024 * 1024 ||
                        !new[] { ".lua", ".toc", ".tga", ".md" }.Contains(Path.GetExtension(entry.FullName)))
                        throw new InvalidDataException("Unexpected file in the voice addon.");
                    var data = new MemoryStream();
                    using (var s = entry.Open()) s.CopyTo(data);
                    data.Position = 0;
                    if (VoiceHash.Of(data) != pin) throw new InvalidDataException("A voice addon file does not match its fingerprint.");
                    files.Add(entry.FullName, data.ToArray());
                }
            if (files.Count != pins.Count) throw new InvalidDataException("The voice addon is incomplete.");
            return files;
        }

        static int Revision(string version)
        {
            var m = Regex.Match(version ?? "", @"-epsilon(\d{1,6})\z");
            return m.Success ? int.Parse(m.Groups[1].Value) : 0;
        }

        internal static AddonState State(VoiceLayout x)
        {
            Safety.NoLinks(x.Addon);
            if (!Directory.Exists(x.Addon)) return AddonState.Missing;
            string toc = Path.Combine(x.Addon, "SpokenPlayers.toc");
            if (File.Exists(toc) && new FileInfo(toc).Length < 65536)
            {
                var m = Regex.Match(File.ReadAllText(toc), @"^## Version:[ \t]*(\S+)", RegexOptions.Multiline);
                if (m.Success && Revision(m.Groups[1].Value) > Revision(VoicePins.AddonVersion)) return AddonState.Newer;
            }
            var pins = VoicePins.AddonFiles.Select(p => p.Split('|')).ToList();
            var disk = Directory.GetFiles(x.Addon, "*", SearchOption.AllDirectories);
            return disk.Length == pins.Count && pins.All(p => Matches(Path.Combine(x.Addon, p[0].Replace('/', '\\')), p[1]))
                ? AddonState.Current : AddonState.Different;
        }

        static bool Matches(string path, string pin) { return File.Exists(path) && VoiceHash.OfFile(path) == pin; }

        // The installed addon is an older version than this launcher's. Reads one small file.
        internal static bool Outdated(VoiceLayout x)
        {
            Safety.NoLinks(x.Addon);
            string toc = Path.Combine(x.Addon, "SpokenPlayers.toc");
            if (!File.Exists(toc) || new FileInfo(toc).Length >= 65536) return false;
            var m = Regex.Match(File.ReadAllText(toc), @"^## Version:[ \t]*(\S+)", RegexOptions.Multiline);
            return m.Success && Revision(m.Groups[1].Value) < Revision(VoicePins.AddonVersion);
        }

        // Returns the backup folder of a replaced copy, or null. The old copy is always kept.
        internal static string Install(VoiceLayout x, Action<int, int> progress)
        {
            var state = State(x);
            if (state == AddonState.Current || state == AddonState.Newer) { if (progress != null) progress(1, 1); return null; }
            var files = Load();
            Safety.NoLinks(x.AddOns);
            Directory.CreateDirectory(x.AddOns);
            Safety.NoLinks(x.AddOns);
            string staged = x.Guard(Path.Combine(x.Stage, Guid.NewGuid().ToString("N")));
            string backup = null;
            try
            {
                int done = 0;
                foreach (var file in files)
                {
                    string path = x.Guard(Safety.Under(staged, file.Key));
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    using (var f = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { f.Write(file.Value, 0, file.Value.Length); f.Flush(true); }
                    if (progress != null) progress(++done, files.Count);
                }
                foreach (var p in VoicePins.AddonFiles.Select(p => p.Split('|')))
                    if (!Matches(Safety.Under(staged, p[0]), p[1])) throw new InvalidDataException("A voice addon file changed while it was being written.");
                if (Directory.Exists(x.Guard(x.Addon)))
                {
                    Directory.CreateDirectory(x.Guard(x.Backups));
                    backup = x.Guard(Path.Combine(x.Backups, "SpokenPlayers-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 4)));
                    Directory.Move(x.Addon, backup);
                }
                try { Directory.Move(staged, x.Guard(x.Addon)); }
                catch
                {
                    if (backup != null && !Directory.Exists(x.Addon)) { Directory.Move(backup, x.Addon); backup = null; }
                    throw;
                }
                if (State(x) != AddonState.Current) throw new InvalidDataException("The installed addon did not pass its final check. Try again.");
                return backup;
            }
            finally
            {
                // Only this run's own new, unfinished copy.
                try
                {
                    if (Directory.Exists(staged))
                    {
                        foreach (var name in files.Keys) Safety.DeleteTemp(Path.Combine(staged, name.Replace('/', '\\')));
                        foreach (var dir in Directory.GetDirectories(staged, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length)) Directory.Delete(dir, false);
                        Directory.Delete(staged, false);
                    }
                    if (Directory.Exists(x.Stage) && !Directory.EnumerateFileSystemEntries(x.Stage).Any()) Directory.Delete(x.Stage, false);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    // ---------------------------------------------------------------- downloads
    sealed class VoiceFile
    {
        public string Name, Url, Sha256; public long Bytes;
        internal const string SetupName = "SpokenPlayersVoicepack-Setup.exe";
        internal const string Site = "https://spokenplayers.sahnet.ee";
        // The author's site serves only the newest setup, so a new release there used to break this download. The checked
        // setup is therefore kept in our own repository and fetched by commit: that address can never serve another file.
        internal const string SetupCommit = "d295fb425c6a4377c781c5753f9e21cdb6ea838e";   // branch and tag voice-setup-1
        internal const string SetupFolder = "https://raw.githubusercontent.com/" + Config.Owner + "/" + Config.Repo + "/" + SetupCommit + "/";

        internal static List<VoiceFile> All()
        {
            var list = new List<VoiceFile> { new VoiceFile { Name = SetupName, Url = SetupFolder + SetupName, Sha256 = VoicePins.Setup, Bytes = VoicePins.SetupBytes } };
            foreach (var p in VoicePins.Models.Select(m => m.Split('|')))
                list.Add(new VoiceFile { Name = "voices/" + p[0] + "-" + p[1].Substring(0, 12) + ".onnx", Sha256 = p[1], Bytes = long.Parse(p[2]),
                    Url = "https://huggingface.co/sahnetee/spoken-players/resolve/" + VoicePins.Revision + "/" + p[0] + "/model.onnx" });
            return list;
        }
        internal static Func<List<VoiceFile>> AllOverride;   // tests
        internal static List<VoiceFile> Wanted() { return AllOverride != null ? AllOverride() : All(); }
    }

    sealed class VoiceResponse : IDisposable
    {
        public int Status; public string Location; public Stream Body; public long From; public IDisposable Owner;
        public void Dispose() { if (Body != null) Body.Dispose(); if (Owner != null) Owner.Dispose(); }
    }

    static class VoiceDownload
    {
        internal static Func<Uri, long, VoiceResponse> OpenOverride;   // tests

        static bool Plain(Uri u) { return u != null && u.IsAbsoluteUri && u.Scheme == "https" && u.IsDefaultPort && u.UserInfo.Length == 0; }
        internal static bool MayStart(Uri u) { return Plain(u) && (u.Host == "huggingface.co" || u.AbsoluteUri.StartsWith(VoiceFile.SetupFolder, StringComparison.Ordinal)); }
        internal static bool MayRedirect(Uri from, Uri to)
        {
            return Plain(from) && Plain(to) && (from.Host == "huggingface.co" || from.Host.EndsWith(".hf.co", StringComparison.Ordinal)) &&
                (to.Host == "huggingface.co" || to.Host.EndsWith(".hf.co", StringComparison.Ordinal));
        }

        static VoiceResponse Http(Uri uri, long from)
        {
            var r = (HttpWebRequest)WebRequest.Create(uri);
            r.AllowAutoRedirect = false; r.UserAgent = Config.UserAgent; r.Timeout = 30000; r.ReadWriteTimeout = 60000;
            if (from > 0) r.AddRange(from);
            HttpWebResponse a;
            try { a = (HttpWebResponse)r.GetResponse(); }
            catch (WebException e) { a = e.Response as HttpWebResponse; if (a == null) throw; }
            long start = 0;
            var range = Regex.Match(a.Headers["Content-Range"] ?? "", @"\Abytes (\d+)-");
            if (range.Success) long.TryParse(range.Groups[1].Value, out start);
            return new VoiceResponse { Status = (int)a.StatusCode, Location = a.Headers["Location"], Body = a.GetResponseStream(), From = start, Owner = a };
        }

        static VoiceResponse Open(string url, long from)
        {
            var uri = new Uri(url);
            if (!MayStart(uri)) throw new InvalidDataException("Refused a voice download from an unknown address.");
            for (int hop = 0; hop < 4; hop++)
            {
                var r = OpenOverride != null ? OpenOverride(uri, from) : Http(uri, from);
                if (r.Status == 200 || r.Status == 206 || r.Status == 416) return r;
                string location = r.Location; int status = r.Status;
                r.Dispose();
                Uri next;
                if (status < 301 || status > 308 || location == null || !Uri.TryCreate(uri, location, out next))
                    throw new WebException("The voice server answered with error " + status + ".");
                if (!MayRedirect(uri, next)) throw new InvalidDataException("The voice server tried to send the download to an unknown address (" + next.Host + "). Stopped.");
                uri = next;
            }
            throw new InvalidDataException("Too many redirects while downloading a voice.");
        }

        // Downloads what is missing. Finished files are re-checked, part files are continued.
        internal static void Fetch(VoiceLayout x, Action<string> phase, Action<long, long> progress, CancellationToken cancel)
        {
            var wanted = VoiceFile.Wanted();
            long total = wanted.Sum(f => f.Bytes), done = 0;
            Directory.CreateDirectory(x.Guard(x.DownloadVoices));
            int index = 0;
            foreach (var file in wanted)
            {
                index++;
                string label = "(" + index + " of " + wanted.Count + ")";
                string path = x.Guard(Safety.Under(x.Download, file.Name));
                long before = done;
                Action<long> at = n => progress(before + Math.Min(n, file.Bytes), total);
                if (File.Exists(path))
                {
                    phase("Checking what is already downloaded " + label);
                    if (Good(path, file, cancel)) { done += file.Bytes; progress(done, total); continue; }
                    File.Delete(path);
                }
                phase((file.Name == VoiceFile.SetupName ? "Downloading the voice setup " : "Downloading voice " + Path.GetFileName(file.Name).Split('-')[0].Replace('_', ' ') + " ") + label);
                for (int attempt = 1; ; attempt++)
                {
                    try { One(x, path, file, at, cancel); break; }
                    catch (OperationCanceledException) { throw; }
                    catch (InvalidDataException) { throw; }
                    catch (Exception e)
                    {
                        if (!(e is WebException || e is IOException) || attempt >= 5 || DiskFull(e)) throw;
                        phase("Connection lost, trying again " + label);
                        if (cancel.WaitHandle.WaitOne(RetryDelay * attempt)) cancel.ThrowIfCancellationRequested();
                    }
                }
                done += file.Bytes; progress(done, total);
            }
        }
        internal static int RetryDelay = 2000;
        static bool DiskFull(Exception e) { int code = e.HResult & 0xffff; return e is IOException && (code == 112 || code == 39); }

        static bool Good(string path, VoiceFile file, CancellationToken cancel)
        {
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                return f.Length == file.Bytes && VoiceHash.Of(f, cancel) == file.Sha256;
        }

        static void One(VoiceLayout x, string path, VoiceFile file, Action<long> at, CancellationToken cancel)
        {
            string part = x.Guard(path + ".part");
            using (var f = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                if (f.Length > file.Bytes) f.SetLength(0);
                bool resumed = f.Length > 0;   // the old part may be the damaged one, so a bad result gets one fresh start
                if (f.Length < file.Bytes)
                    using (var r = Open(file.Url, f.Length))
                    {
                        if (r.Status == 416) { f.SetLength(0); f.Flush(true); throw new IOException("The server could not continue this download."); }
                        if (r.Status == 200 || r.From != f.Length) { if (r.Status == 206) { f.SetLength(0); throw new IOException("Unexpected download position."); } f.SetLength(0); resumed = false; }
                        f.Position = f.Length; at(f.Length);
                        var buffer = new byte[1 << 17]; int n;
                        while ((n = r.Body.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            cancel.ThrowIfCancellationRequested();
                            if (f.Length + n > file.Bytes) { f.SetLength(0); throw Mismatch(file, resumed); }
                            f.Write(buffer, 0, n); at(f.Length);
                        }
                    }
                if (f.Length < file.Bytes) throw new IOException("The connection closed early.");
                f.Position = 0;
                if (VoiceHash.Of(f, cancel) != file.Sha256) { f.SetLength(0); throw Mismatch(file, resumed); }
                f.Flush(true);
            }
            File.Move(part, path);
        }

        // An IOException is tried again from the first byte; an InvalidDataException stops at once.
        static Exception Mismatch(VoiceFile file, bool resumed)
        { return resumed ? new IOException(Changed(file)) : (Exception)new InvalidDataException(Changed(file)); }

        static string Changed(VoiceFile file)
        {
            return "The downloaded file " + Path.GetFileName(file.Name) + " is not the one this launcher checked, so it was thrown away and nothing was run. " +
                "Press Try again to download it anew. If this keeps happening, an antivirus, proxy or network filter may be changing the download.";
        }
    }

    // ---------------------------------------------------------------- installing the voices (administrator)
    enum VoiceResult { Ok = 0, NotAdministrator = 20, BadFolder = 21, GameRunning = 22, UnexpectedFile = 23, WrongFile = 24, UnsafeVoiceFolder = 25,
                       SetupFailed = 26, CheckFailed = 27, AlreadyElsewhere = 28, Failed = 29, SteadyFailed = 30 }


    static class VoiceSetup
    {
        internal const string Switch = "--voice-setup";
        const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{761B8789-B864-4C4E-98B1-5A0519A0DAA9}_is1";
        const string EngineKey = @"SOFTWARE\Classes\CLSID\{055bf9e8-68b3-4cb2-8090-50895f4bcc68}\InprocServer32";
        internal const string Components = @"alliance\human,alliance\dwarf,alliance\nightelf,alliance\gnome,alliance\draenei,alliance\worgen,alliance\voidelf," +
            @"alliance\darkiron,alliance\kultiran,alliance\mechagnome,horde\orc,horde\undead,horde\tauren,horde\troll,horde\bloodelf,horde\goblin," +
            @"horde\nightborne,horde\zandalari,horde\vulpera,both\pandaren,both\dracthyr,both\earthen,raid\leaders,raid\murloc";
        internal static readonly SecurityIdentifier Admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        internal static readonly SecurityIdentifier LocalSystem = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        static readonly SecurityIdentifier Users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

        // Test seams: a test cannot be administrator or touch this PC's real voice registration.
        internal static Func<string, string, int> RunOverride;
        internal static Func<bool> AdminOverride;
        internal static Func<string> LocationOverride, EngineOverride;
        internal static bool SkipLocks;

        static string Machine(string key, string value)
        {
            using (var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var k = hive.OpenSubKey(key)) return k == null ? null : k.GetValue(value) as string;
        }
        internal static string EnginePath() { return EngineOverride != null ? EngineOverride() : Machine(EngineKey, ""); }

        // Folder of working installed voices on this PC, or null.
        internal static string Installed()
        {
            string folder = LocationOverride != null ? LocationOverride() : Machine(UninstallKey, "InstallLocation");
            if (string.IsNullOrEmpty(folder)) return null;
            folder = folder.TrimEnd('\\');
            string engine = EnginePath();
            string dll = Path.Combine(folder, "spoken_voice.dll");
            return engine != null && string.Equals(engine, dll, StringComparison.OrdinalIgnoreCase) && File.Exists(dll) ? folder : null;
        }

        internal static DirectorySecurity LockedRules(bool owner)
        {
            var s = new DirectorySecurity();
            if (owner) s.SetOwner(Admins);
            s.SetAccessRuleProtection(true, false);
            var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            foreach (var who in new[] { Admins, LocalSystem })
                s.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            s.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
            return s;
        }

        internal static bool OnlyAdminsCanWrite(FileSystemSecurity s)
        {
            var owner = s.GetOwner(typeof(SecurityIdentifier));
            if (!Admins.Equals(owner) && !LocalSystem.Equals(owner)) return false;
            // Read, execute, synchronise, and the generic read/execute bits. Anything else is a way to change files.
            const int harmless = (int)(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize) | unchecked((int)0x80000000) | 0x20000000;
            foreach (FileSystemAccessRule rule in s.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                if (rule.AccessControlType == AccessControlType.Allow && !Admins.Equals(rule.IdentityReference) &&
                    !LocalSystem.Equals(rule.IdentityReference) && ((int)rule.FileSystemRights & ~harmless) != 0) return false;
            return true;
        }

        // The download folder may hold exactly the wanted files. Returns the first unexpected name, or null.
        internal static string Unexpected(VoiceLayout x)
        {
            var names = new HashSet<string>(VoiceFile.Wanted().Select(f => Path.Combine(x.Download, f.Name.Replace('/', '\\'))), StringComparer.OrdinalIgnoreCase);
            foreach (var entry in Directory.EnumerateFileSystemEntries(x.Download).Concat(Directory.EnumerateFileSystemEntries(x.DownloadVoices)))
                if (!names.Contains(entry) && !entry.Equals(x.DownloadVoices, StringComparison.OrdinalIgnoreCase)) return Path.GetFileName(entry);
            return null;
        }

        static void LockDownload(VoiceLayout x, bool on)
        {
            if (SkipLocks) return;
            foreach (var dir in new[] { x.Download, x.DownloadVoices })
            {
                DirectorySecurity s;
                if (on) s = LockedRules(true); else { s = new DirectorySecurity(); s.SetAccessRuleProtection(false, false); }
                Directory.SetAccessControl(x.Guard(dir), s);
            }
        }

        // Entry point of the administrator process. Never shows a window; the launcher explains the result.
        internal static int RunHelper(string[] args)
        {
            try { return (int)(args.Length != 2 ? VoiceResult.Failed : args[0] == Switch ? Install(args[1]) : args[0] == VoiceSteady.Switch ? VoiceSteady.Run(args[1]) : VoiceResult.Failed); }
            catch { return (int)VoiceResult.Failed; }
        }

        internal static bool IsAdmin()
        { return AdminOverride != null ? AdminOverride() : new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }

        internal static VoiceResult Install(string patches)
        {
            if (!IsAdmin()) return VoiceResult.NotAdministrator;
            VoiceLayout x;
            try
            {
                x = VoiceLayout.Resolve(patches);
                if (!x.CanLock()) return VoiceResult.BadFolder;
                x.Guard(x.DownloadVoices); x.Guard(x.Voices);
                if (!Directory.Exists(x.DownloadVoices)) return VoiceResult.WrongFile;
            }
            catch { return VoiceResult.BadFolder; }
            if (PatchParking.GameRunning()) return VoiceResult.GameRunning;
            string installed = Installed();
            if (installed != null && !installed.Equals(x.Voices, StringComparison.OrdinalIgnoreCase)) return VoiceResult.AlreadyElsewhere;

            var held = new List<FileStream>();
            var result = VoiceResult.Failed;
            try
            {
                // 1. No one else can add or change files here from now on; then look at what is in it.
                LockDownload(x, true);
                if (Unexpected(x) != null) return result = VoiceResult.UnexpectedFile;
                // 2. Open every file so that nobody can write, rename or replace it, and check those very files.
                try
                {
                    foreach (var file in VoiceFile.Wanted())
                    {
                        var f = new FileStream(x.Guard(Safety.Under(x.Download, file.Name)), FileMode.Open, FileAccess.Read, FileShare.Read);
                        held.Add(f);
                        if (f.Length != file.Bytes || VoiceHash.Of(f) != file.Sha256) return result = VoiceResult.WrongFile;
                    }
                }
                catch (IOException) { return result = VoiceResult.WrongFile; }
                // 3. A voice folder that is born read-only for normal programs. One that someone else prepared is refused.
                if (!Directory.Exists(x.Voices)) { if (SkipLocks) Directory.CreateDirectory(x.Voices); else Directory.CreateDirectory(x.Voices, LockedRules(true)); }
                x.Guard(x.Voices);
                if (!SkipLocks && !OnlyAdminsCanWrite(Directory.GetAccessControl(x.Voices))) return result = VoiceResult.UnsafeVoiceFolder;
                // 4. The checked setup, with its temporary files inside the locked folder.
                string temp = x.Guard(Path.Combine(x.Voices, "setup-temp"));
                Directory.CreateDirectory(temp);
                string setup = x.Guard(Path.Combine(x.Download, VoiceFile.SetupName));
                string arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR=\"" + x.Voices + "\" /LOG=\"" + Path.Combine(x.Voices, "install.log") +
                    "\" /COMPONENTS=\"" + Components + "\"";
                if (Run(setup, arguments, temp) != 0) return result = VoiceResult.SetupFailed;
                try { Directory.Delete(temp, false); } catch (IOException) { }
                // 5. What Windows now loads is our file, in our folder, and still protected.
                if (!Verify(x)) return result = VoiceResult.CheckFailed;
                // 6. A steadier speaking pace. The voices work without it; the launcher offers it again.
                try { VoiceSteady.Apply(x); } catch (Exception) { }
                return result = VoiceResult.Ok;
            }
            finally
            {
                foreach (var f in held) f.Dispose();
                try { if (result == VoiceResult.Ok) RemoveDownload(x); else LockDownload(x, false); } catch (Exception) { }
            }
        }

        static int Run(string setup, string arguments, string temp)
        {
            if (RunOverride != null) return RunOverride(setup, arguments);
            var info = new ProcessStartInfo(setup, arguments) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory };
            info.EnvironmentVariables["TEMP"] = temp; info.EnvironmentVariables["TMP"] = temp;
            using (var p = Process.Start(info)) { p.WaitForExit(); return p.ExitCode; }
        }

        internal static bool Verify(VoiceLayout x)
        {
            string dll = Path.Combine(x.Voices, "spoken_voice.dll");
            if (!string.Equals(EnginePath(), dll, StringComparison.OrdinalIgnoreCase) || !File.Exists(dll) || VoiceHash.OfFile(dll) != VoicePins.Engine) return false;
            if (!SkipLocks && (!OnlyAdminsCanWrite(Directory.GetAccessControl(x.Voices)) || !OnlyAdminsCanWrite(File.GetAccessControl(dll)))) return false;
            foreach (var p in VoicePins.Models.Select(m => m.Split('|')))
            {
                var model = new FileInfo(Path.Combine(x.Voices, "voices", p[0], "model.onnx"));
                if (!model.Exists || model.Length != long.Parse(p[2])) return false;
            }
            return true;
        }

        // Deletes only the files this launcher downloaded, by name.
        internal static void RemoveDownload(VoiceLayout x)
        {
            foreach (var file in VoiceFile.Wanted()) File.Delete(x.Guard(Safety.Under(x.Download, file.Name)));
            Directory.Delete(x.Guard(x.DownloadVoices), false);
            Directory.Delete(x.Guard(x.Download), false);
        }

        internal static string Explain(int code)
        {
            switch ((VoiceResult)code)
            {
                case VoiceResult.NotAdministrator: return "Windows did not give the setup administrator rights.";
                case VoiceResult.BadFolder: return "The Epsilon folder did not pass the safety checks (it must be a complete installation on an NTFS drive, without links).";
                case VoiceResult.GameRunning: return "Close WoW and the Epsilon launcher first, then try again.";
                case VoiceResult.UnexpectedFile: return "There is a file in SpokenPlayers-Download that does not belong there, so the setup was not run.";
                case VoiceResult.WrongFile: return "A downloaded file is missing or was changed after it was checked, so the setup was not run. Try again to download it anew.";
                case VoiceResult.UnsafeVoiceFolder: return "A SpokenPlayers-Voices folder that this launcher did not protect already exists in Epsilon. Rename it, then try again.";
                case VoiceResult.SetupFailed: return "The voice setup reported an error. Details are in SpokenPlayers-Voices\\install.log.";
                case VoiceResult.CheckFailed: return "The voices were installed but did not pass the final check. Uninstall \"Spoken Players Voicepack\" in Windows' Apps settings, then try again.";
                case VoiceResult.SteadyFailed: return "The voices work, but their speaking pace could not be made steadier.";
                case VoiceResult.AlreadyElsewhere: return "The voices are already installed in another folder on this PC.";
                default: return "The voice setup stopped unexpectedly (code " + code + ").";
            }
        }
    }

    // ---------------------------------------------------------------- a steadier speaking pace (administrator)
    // One number in each voice's voice.json: "noise_w", how much the length of every sound varies at random. The author's
    // 0.65 makes speech speed up and slow down; 0.1 halves that. Only in the voice folder this launcher made and protects.
    static class VoiceSteady
    {
        internal const string Switch = "--voice-steady";
        const string Wanted = "0.1";
        static readonly Regex Setting = new Regex("(\"noise_w\"\\s*:\\s*)([0-9]{1,2}(?:\\.[0-9]{1,6})?)(?=\\s*[,}\\r\\n])");

        static IEnumerable<string> Files(VoiceLayout x)
        {
            return VoicePins.Models.Select(m => Path.Combine(x.Voices, "voices", m.Split('|')[0], "voice.json")).Where(File.Exists);
        }

        // The file's text with the steadier setting, or null when it has it already (or has none to change).
        static string Steadier(string path)
        {
            if (new FileInfo(path).Length > 65536) return null;
            string text = File.ReadAllText(path);
            var found = Setting.Matches(text);
            if (found.Count != 1 || double.Parse(found[0].Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) <= 0.1) return null;
            return Setting.Replace(text, m => m.Groups[1].Value + Wanted);
        }

        // True when this Epsilon's own voices still have the uneven pace. Never throws.
        internal static bool Needed(VoiceLayout x)
        {
            try { return string.Equals(VoiceSetup.Installed(), x.Voices, StringComparison.OrdinalIgnoreCase) && Files(x).Any(f => Steadier(f) != null); }
            catch (Exception) { return false; }
        }

        internal static void Apply(VoiceLayout x)
        {
            foreach (var file in Files(x))
            {
                x.Guard(file);
                string text = Steadier(file);
                if (text == null) continue;
                string fresh = x.Guard(file + ".new");
                Safety.DeleteTemp(fresh);
                using (var f = new FileStream(fresh, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { var b = new System.Text.UTF8Encoding(false).GetBytes(text); f.Write(b, 0, b.Length); f.Flush(true); }
                File.Replace(fresh, file, null);
            }
        }

        internal static VoiceResult Run(string patches)
        {
            if (!VoiceSetup.IsAdmin()) return VoiceResult.NotAdministrator;
            VoiceLayout x;
            try { x = VoiceLayout.Resolve(patches); if (!x.CanLock()) return VoiceResult.BadFolder; x.Guard(x.Voices); }
            catch { return VoiceResult.BadFolder; }
            if (PatchParking.GameRunning()) return VoiceResult.GameRunning;
            if (!string.Equals(VoiceSetup.Installed(), x.Voices, StringComparison.OrdinalIgnoreCase)) return VoiceResult.AlreadyElsewhere;
            if (!VoiceSetup.SkipLocks && !VoiceSetup.OnlyAdminsCanWrite(Directory.GetAccessControl(x.Voices))) return VoiceResult.UnsafeVoiceFolder;
            try { Apply(x); } catch (Exception) { return VoiceResult.SteadyFailed; }
            return Needed(x) ? VoiceResult.SteadyFailed : VoiceResult.Ok;
        }
    }

    // ---------------------------------------------------------------- the whole one-click job
    static class VoiceJob
    {
        internal const long InstalledBytes = 3700L * 1024 * 1024;
        internal static Func<string, long> FreeOverride;                  // tests
        internal static Func<VoiceLayout, Action<double>, int> ElevateOverride;   // tests
        internal static Func<VoiceLayout, int> SteadyOverride;                    // tests

        internal static long DownloadBytes { get { return VoiceFile.Wanted().Sum(f => f.Bytes); } }

        static long AlreadyHere(VoiceLayout x)
        {
            return VoiceFile.Wanted().Sum(f => {
                string path = Path.Combine(x.Download, f.Name.Replace('/', '\\'));
                return File.Exists(path) ? new FileInfo(path).Length : File.Exists(path + ".part") ? new FileInfo(path + ".part").Length : 0;
            });
        }

        internal static void NeedSpace(VoiceLayout x)
        {
            long need = Math.Max(0, DownloadBytes - AlreadyHere(x)) + InstalledBytes;
            long free = FreeOverride != null ? FreeOverride(x.Main) : new DriveInfo(x.Main.Substring(0, 2)).AvailableFreeSpace;
            if (free < need) throw new IOException("Not enough free space on drive " + x.Main.Substring(0, 2) + ". The voices need " + PatchDialogs.Size(need) +
                " while installing (about half of that is freed afterwards), and " + PatchDialogs.Size(free) + " is free.");
        }

        static void GameClosed()
        { if (PatchParking.GameRunning()) throw new IOException("Close WoW and the Epsilon launcher first, then try again."); }

        // progress: 0..1000 over everything. Returns a line that says what was done.
        internal static string Run(string patches, bool voices, Action<string> phase, Action<int, string> progress, CancellationToken cancel)
        {
            bool mine;
            using (var single = new Mutex(true, "Local\\VirgilVoiceManager", out mine))
            {
                if (!mine) throw new IOException("Another Voice Manager is already installing.");
                try
                {
                    var x = VoiceLayout.Resolve(patches);
                    GameClosed();
                    string have = voices ? VoiceSetup.Installed() : null;
                    bool wanted = voices && have == null;
                    if (wanted)
                    {
                        if (!x.CanLock()) throw new IOException("Epsilon is on a drive that cannot protect files (it is not NTFS), so the launcher will not install the voices there. Use \"Addon only\" and the author's own setup instead.");
                        NeedSpace(x);
                    }
                    phase("Installing the voice addon");
                    int addonEnd = wanted ? 10 : 1000;
                    string backup = VoiceAddon.Install(x, (d, t) => progress(addonEnd * d / t, ""));
                    string text = "The voice addon is installed." + (backup == null ? "" : " Your previous copy is kept in Interface\\SpokenPlayersBackups.");
                    if (!voices) return text;
                    if (!wanted)
                    {
                        text += " The race voices were already installed in " + have + ".";
                        if (!VoiceSteady.Needed(x)) return text;
                        phase("Steadying the voices. Click Yes when Windows asks");
                        string problem = null;
                        try { int steady = SteadyOverride != null ? SteadyOverride(x) : Elevate(x, VoiceSteady.Switch, p => { }); if (steady != 0) problem = VoiceSetup.Explain(steady); }
                        catch (IOException e) { problem = e.Message; }
                        return text + (problem == null ? " They now speak at a steadier pace." : " Not done: the steadier speaking pace. " + problem);
                    }
                    cancel.ThrowIfCancellationRequested();

                    VoiceDownload.Fetch(x, phase, (d, t) => progress(10 + (int)(870 * d / t), PatchDialogs.Size(d) + " of " + PatchDialogs.Size(t)), cancel);
                    cancel.ThrowIfCancellationRequested();
                    GameClosed();
                    string odd = VoiceSetup.Unexpected(x);
                    if (odd != null) throw new InvalidDataException("There is a file that does not belong in SpokenPlayers-Download: " + odd + ". Move it away, then try again.");
                    phase("Installing the voices. Click Yes when Windows asks");
                    progress(880, "");
                    int code = (ElevateOverride ?? ((l, p) => Elevate(l, VoiceSetup.Switch, p)))(x, part => progress(880 + (int)(119 * part), ""));
                    if (code != 0) throw new IOException(VoiceSetup.Explain(code));
                    if (VoiceSetup.Installed() == null) throw new IOException(VoiceSetup.Explain((int)VoiceResult.CheckFailed));
                    progress(1000, "");
                    return text + " All race voices are installed.";
                }
                finally { single.ReleaseMutex(); }
            }
        }

        static int Elevate(VoiceLayout x, string what, Action<double> progress)
        {
            Process p;
            try
            {
                p = Process.Start(new ProcessStartInfo(System.Windows.Forms.Application.ExecutablePath, what + " " + SelfUpdate.QuoteArgument(x.Patches))
                    { UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.SystemDirectory });
            }
            catch (System.ComponentModel.Win32Exception e)
            {
                if (e.NativeErrorCode == 1223) throw new IOException("Windows' permission prompt was answered with No" + (what == VoiceSetup.Switch ? ", so the voices were not installed. The downloads are kept for next time." : ".") + "");
                throw;
            }
            using (p)
            {
                double total = VoicePins.Models.Sum(m => (double)long.Parse(m.Split('|')[2]));
                while (!p.WaitForExit(500))
                {
                    double sum = 0;
                    foreach (var m in VoicePins.Models)
                    {
                        var file = new FileInfo(Path.Combine(x.Voices, "voices", m.Split('|')[0], "model.onnx"));
                        try { if (file.Exists) sum += file.Length; } catch (IOException) { }
                    }
                    progress(Math.Min(1, sum / total));
                }
                return p.ExitCode;
            }
        }
    }
}
