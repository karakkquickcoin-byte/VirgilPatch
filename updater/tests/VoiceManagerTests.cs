using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;

namespace VirgilPatch
{
    // Offline tests for Voice Manager. args: new scratch folder, PNG prefix.
    // Fake Epsilon folders, fake downloads and a fake setup only: never the real game, network, registry or voices.
    static class VoiceManagerTests
    {
        static int failures, count;
        static void Check(bool ok, string what) { count++; Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) failures++; }
        static string Error(Action a) { try { a(); return null; } catch (Exception e) { return e.GetBaseException().GetType().Name + ": " + e.GetBaseException().Message; } }
        static void Refuses(Action a, string part, string what) { string e = Error(a); Check(e != null && e.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0, what + (e == null ? " [no error]" : "")); if (e != null && e.IndexOf(part, StringComparison.OrdinalIgnoreCase) < 0) Console.WriteLine("     got: " + e); }

        static string Fake(string root)
        {
            string main = Path.Combine(root, "Epsilon"), retail = Path.Combine(main, "_retail_");
            Directory.CreateDirectory(Path.Combine(retail, "Patches")); Directory.CreateDirectory(Path.Combine(main, "Data"));
            File.WriteAllText(Path.Combine(main, "Epsilon.exe"), "x"); File.WriteAllText(Path.Combine(retail, "Wow.exe"), "x"); File.WriteAllText(Path.Combine(retail, "EpsilonAddon.dll"), "x");
            Directory.CreateDirectory(Path.Combine(retail, "WTF")); File.WriteAllText(Path.Combine(retail, "WTF", "keep.txt"), "mine");
            Directory.CreateDirectory(Path.Combine(retail, "Interface", "AddOns", "Other")); File.WriteAllText(Path.Combine(retail, "Interface", "AddOns", "Other", "o.lua"), "mine");
            return Path.Combine(retail, "Patches");
        }

        static readonly Dictionary<string, byte[]> server = new Dictionary<string, byte[]>();
        static List<VoiceFile> small;
        static readonly List<string> asked = new List<string>();
        static int cutAfter; static bool ignoreRange;
        static VoiceResponse Serve(Uri u, long from)
        {
            asked.Add(u + "@" + from);
            var data = server[u.ToString()];
            if (ignoreRange) from = 0;
            if (from >= data.Length) return new VoiceResponse { Status = 416, Body = new MemoryStream() };
            int n = data.Length - (int)from;
            if (cutAfter > 0) { n = Math.Min(n, cutAfter); cutAfter = 0; }
            return new VoiceResponse { Status = from > 0 ? 206 : 200, From = from, Body = new MemoryStream(data, (int)from, n) };
        }
        static VoiceFile Item(string name, string url, int seed, int size)
        {
            var b = new byte[size]; new Random(seed).NextBytes(b); server[url] = b;
            return new VoiceFile { Name = name, Url = url, Bytes = size, Sha256 = VoiceHash.Of(new MemoryStream(b)) };
        }
        static string Tree(string dir) { return string.Join("|", Directory.GetFiles(dir, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).Select(f => f.Substring(dir.Length) + VoiceHash.OfFile(f))); }
        static void Fetch(VoiceLayout x, CancellationToken c = default(CancellationToken)) { VoiceDownload.Fetch(x, p => { }, (d, t) => { }, c); }

        // Asks Windows itself (AccessCheck) what this ordinary, non-elevated process could do. No disk involved.
        [StructLayout(LayoutKind.Sequential)] struct Mapping { public uint R, W, X, All; }
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool AccessCheck(byte[] sd, IntPtr token, uint want, ref Mapping map, byte[] privileges, ref int size, out uint granted, out bool ok);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool DuplicateToken(IntPtr token, int level, out IntPtr copy);
        static bool Windows(DirectorySecurity rules, int right)
        {
            rules.SetGroup(VoiceSetup.Admins);
            IntPtr token; if (!DuplicateToken(WindowsIdentity.GetCurrent().Token, 2, out token)) throw new System.ComponentModel.Win32Exception();
            var map = new Mapping { R = 0x120089, W = 0x120116, X = 0x1200a0, All = 0x1f01ff }; int size = 1024; uint granted; bool ok;
            if (!AccessCheck(rules.GetSecurityDescriptorBinaryForm(), token, (uint)right, ref map, new byte[size], ref size, out granted, out ok)) throw new System.ComponentModel.Win32Exception();
            return ok;
        }

        [STAThread]
        static int Main(string[] args)
        {
            string scratch = Path.GetFullPath(args[0]); Directory.CreateDirectory(scratch);
            if (Directory.EnumerateFileSystemEntries(scratch).Any()) { Console.WriteLine("Scratch must be empty."); return 2; }
            Config.StateDir = Path.Combine(scratch, "state");
            bool running = false; PatchParking.GameRunningOverride = () => running;
            VoiceSetup.LocationOverride = () => null; VoiceSetup.EngineOverride = () => null;
            VoiceDownload.RetryDelay = 1;

            // ---- folder lock
            string patches = Fake(Path.Combine(scratch, "a")); var x = VoiceLayout.Resolve(patches);
            Check(x.Main == Path.Combine(scratch, "a", "Epsilon") && x.Voices.StartsWith(x.Main + "\\") && x.Download.StartsWith(x.Main + "\\"), "Every folder is inside the selected Epsilon");
            foreach (var marker in new[] { "Epsilon.exe", "_retail_\\Wow.exe", "_retail_\\EpsilonAddon.dll" })
            {
                string p = Fake(Path.Combine(scratch, "m" + marker.GetHashCode().ToString("x"))); File.Delete(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(p)), marker));
                Refuses(() => VoiceLayout.Resolve(p), "not a complete Epsilon", "Refuses a folder without " + marker);
            }
            string nodata = Fake(Path.Combine(scratch, "nodata")); Directory.Delete(Path.Combine(scratch, "nodata", "Epsilon", "Data"));
            Refuses(() => VoiceLayout.Resolve(nodata), "not a complete Epsilon", "Refuses a folder without Data");
            foreach (var bad in new[] { null, "", scratch, "C:\\Windows\\System32", "\\\\server\\share\\_retail_\\Patches", patches + "\\..\\..\\..\\..", patches + "\" /DIR=C:\\Windows \"" })
                Check(Error(() => VoiceLayout.Resolve(bad)) != null, "Refuses as Epsilon: " + (bad == null ? "(null)" : bad.Replace(scratch, "<scratch>")));
            Check(VoiceLayout.Resolve(patches + "\\").Voices == x.Voices, "A trailing backslash gives the same folders");
            foreach (var bad in new[] { x.Main, x.Retail, x.AddOns, Path.Combine(x.AddOns, "Other", "o.lua"), Path.Combine(x.Retail, "WTF", "keep.txt"), x.Voices + "Evil\\a.dll", x.Addon + "\\..\\Other\\o.lua", "C:\\Windows\\a.dll", Path.Combine(x.Main, "Epsilon.exe"), patches })
                Refuses(() => x.Guard(bad), "only write inside", "Guard refuses " + bad.Replace(x.Main, "<Epsilon>"));
            Check(Error(() => x.Guard(Path.Combine(x.Voices, "voices", "a"))) == null, "Guard allows the voice folder");
            // Read-only checks against a junction every Windows has. Nothing is written there.
            const string junction = "C:\\Documents and Settings";
            Check((File.GetAttributes(junction) & FileAttributes.ReparsePoint) != 0, "The junction used for the next checks is one");
            Refuses(() => VoiceLayout.Resolve(Path.Combine(junction, "_retail_", "Patches")), "not a complete Epsilon", "Refuses Epsilon reached through a junction");
            var link = VoiceLayout.Resolve(patches); link.Addon = link.Voices = link.Download = link.DownloadVoices = junction;
            Refuses(() => VoiceAddon.Install(link, null), "junctions are not supported", "Refuses an addon folder that is a junction");
            Refuses(() => link.Guard(link.Voices), "junctions are not supported", "Refuses a voice folder that is a junction");
            VoiceFile.AllOverride = () => new List<VoiceFile>(); Refuses(() => Fetch(link), "junctions are not supported", "Refuses a download folder that is a junction"); VoiceFile.AllOverride = null;

            // ---- addon
            string others = Tree(Path.Combine(x.AddOns, "Other")) + Tree(Path.Combine(x.Retail, "WTF"));
            Check(VoiceAddon.State(x) == AddonState.Missing, "Addon starts missing");
            Check(VoiceAddon.Install(x, null) == null && VoiceAddon.State(x) == AddonState.Current, "Addon installs and verifies");
            Check(Directory.GetFiles(x.Addon, "*", SearchOption.AllDirectories).Length == VoicePins.AddonFiles.Length, "All " + VoicePins.AddonFiles.Length + " addon files are present, nothing else");
            Check(!Directory.Exists(x.Stage) && !Directory.Exists(x.Backups), "No leftovers after a first install");
            DateTime stamp = Directory.GetLastWriteTimeUtc(x.Addon);
            Check(VoiceAddon.Install(x, null) == null && Directory.GetLastWriteTimeUtc(x.Addon) == stamp, "A second install changes nothing");
            File.AppendAllText(Path.Combine(x.Addon, "Core.lua"), "-- edited"); string edited = Tree(x.Addon);
            Check(VoiceAddon.State(x) == AddonState.Different, "An edited addon file is noticed");
            string backup = VoiceAddon.Install(x, null);
            Check(backup != null && Tree(backup) == edited && VoiceAddon.State(x) == AddonState.Current, "The old copy is kept whole and the addon is repaired");
            File.WriteAllText(Path.Combine(x.Addon, "Extra.lua"), "evil"); Check(VoiceAddon.State(x) == AddonState.Different, "An added file is noticed");
            VoiceAddon.Install(x, null); Check(!File.Exists(Path.Combine(x.Addon, "Extra.lua")), "A repair leaves no added file active");
            string toc = Path.Combine(x.Addon, "SpokenPlayers.toc"); File.WriteAllText(toc, File.ReadAllText(toc).Replace(VoicePins.AddonVersion, "0.24.1-epsilon99"));
            string newer = Tree(x.Addon); VoiceAddon.Install(x, null); Check(Tree(x.Addon) == newer, "A newer addon is never downgraded");
            using (File.Open(Path.Combine(x.Addon, "Core.lua"), FileMode.Open, FileAccess.Read, FileShare.None))
            { File.Delete(toc); Check(Error(() => VoiceAddon.Install(x, null)) != null && Directory.Exists(x.Addon), "A file in use fails safely"); }
            Check(others == Tree(Path.Combine(x.AddOns, "Other")) + Tree(Path.Combine(x.Retail, "WTF")), "Other addons and WTF settings are untouched");
            byte[] zip; using (var s = typeof(VoiceAddon).Assembly.GetManifestResourceStream(VoiceAddon.Resource)) { var m = new MemoryStream(); s.CopyTo(m); zip = m.ToArray(); }
            zip[zip.Length / 2] ^= 1; VoiceAddon.OpenOverride = () => new MemoryStream(zip);
            var t0 = VoiceLayout.Resolve(Fake(Path.Combine(scratch, "tamper")));
            Refuses(() => VoiceAddon.Install(t0, null), "damaged or was changed", "A changed addon inside the launcher is refused"); Check(!Directory.Exists(t0.Addon), "and nothing is installed");
            VoiceAddon.OpenOverride = null;

            // ---- pins and addresses
            var all = VoiceFile.All();
            Check(all.Count == 47 && all.All(f => f.Sha256.Length == 64 && f.Bytes > 0 && VoiceDownload.MayStart(new Uri(f.Url))), "46 voices and the setup, all pinned, all from the two allowed sites");
            Check(all.Skip(1).All(f => f.Url.Contains("/resolve/" + VoicePins.Revision + "/")), "Voice addresses are fixed to one revision");
            Check(all[0].Url == "https://raw.githubusercontent.com/karakkquickcoin-byte/VirgilPatch/" + VoiceFile.SetupCommit + "/" + VoiceFile.SetupName && VoiceFile.SetupCommit.Length == 40 && VoiceFile.SetupCommit.All(c => "0123456789abcdef".IndexOf(c) >= 0), "The setup comes from one fixed commit of our own repository");
            Check(!all.Any(f => f.Url.Contains("sahnet.ee")), "Nothing is downloaded from an address whose file can be replaced");
            foreach (var bad in new[] { "https://spokenplayers.sahnet.ee/download/" + VoiceFile.SetupName, "https://raw.githubusercontent.com/karakkquickcoin-byte/VirgilPatch/main/" + VoiceFile.SetupName,
                "https://raw.githubusercontent.com/another/VirgilPatch/" + VoiceFile.SetupCommit + "/a", VoiceFile.SetupFolder + "../main/a", VoiceFile.SetupFolder.Replace(".com/", ".com:444/") + "a", VoiceFile.SetupFolder.Replace("https", "http") + "a" })
                Check(!VoiceDownload.MayStart(new Uri(bad)), "Refuses to download from " + bad);
            foreach (var bad in new[] { "http://huggingface.co/a", "https://huggingface.co.evil.com/a", "https://evil.com/a", "https://huggingface.co:8443/a", "https://u:p@huggingface.co/a", "https://xhuggingface.co/a", "file:///C:/a", "ftp://huggingface.co/a" })
                Check(!VoiceDownload.MayStart(new Uri(bad)), "Refuses to download from " + bad);
            var hf = new Uri("https://huggingface.co/x");
            Check(VoiceDownload.MayRedirect(hf, new Uri("https://us.aws.cdn.hf.co/y?z")), "Hugging Face may send us to its own servers");
            foreach (var bad in new[] { "http://cdn.hf.co/a", "https://evilhf.co/a", "https://hf.co.evil.com/a", "https://cdn.hf.co:444/a", "https://evil.com/a", "file:///C:/a" })
                Check(!VoiceDownload.MayRedirect(hf, new Uri(bad)), "Refuses a redirect to " + bad);
            Check(!VoiceDownload.MayRedirect(new Uri(VoiceFile.SetupFolder + "a"), hf), "The setup address may not redirect");

            // ---- downloads
            const string B = "https://huggingface.co/t/";
            small = new List<VoiceFile> { Item(VoiceFile.SetupName, VoiceFile.SetupFolder + "s", 1, 5000), Item("voices/orc-1.onnx", B + "orc", 2, 400000), Item("voices/troll-2.onnx", B + "troll", 3, 300000) };
            VoiceFile.AllOverride = () => small; VoiceDownload.OpenOverride = Serve;
            var d1 = VoiceLayout.Resolve(Fake(Path.Combine(scratch, "d1")));
            cutAfter = 0; long last = 0; bool backwards = false;
            VoiceDownload.Fetch(d1, p => { }, (d, t) => { if (d < last) backwards = true; last = d; }, CancellationToken.None);
            Check(last == 705000 && !backwards && VoiceSetup.Unexpected(d1) == null, "Downloads everything; progress reaches the total and never runs back");
            asked.Clear(); Fetch(d1); Check(asked.Count == 0, "Finished files are not downloaded again");
            var bytes = File.ReadAllBytes(Path.Combine(d1.DownloadVoices, "orc-1.onnx")); bytes[9] ^= 1; File.WriteAllBytes(Path.Combine(d1.DownloadVoices, "orc-1.onnx"), bytes);
            Fetch(d1); Check(asked.Count == 1 && VoiceHash.OfFile(Path.Combine(d1.DownloadVoices, "orc-1.onnx")) == small[1].Sha256, "A damaged finished file is replaced");
            var d2 = VoiceLayout.Resolve(Fake(Path.Combine(scratch, "d2"))); asked.Clear(); cutAfter = 3000;
            Fetch(d2); Check(asked[0].EndsWith("@0") && asked[1].EndsWith("@3000") && VoiceSetup.Unexpected(d2) == null, "A broken connection continues where it stopped");
            var d3 = VoiceLayout.Resolve(Fake(Path.Combine(scratch, "d3")));
            using (var c = new CancellationTokenSource())
                Check((Error(() => VoiceDownload.Fetch(d3, p => { }, (d, t) => { if (d > 150000) c.Cancel(); }, c.Token)) ?? "").Contains("Cancel"), "Cancel stops the download");
            long part = new FileInfo(Path.Combine(d3.DownloadVoices, "orc-1.onnx.part")).Length; asked.Clear(); Fetch(d3);
            Check(part > 0 && asked[0] == B + "orc@" + part && VoiceSetup.Unexpected(d3) == null, "After cancel it continues from the same byte");
            var d4 = VoiceLayout.Resolve(Fake(Path.Combine(scratch, "d4"))); cutAfter = 3000; ignoreRange = true; Fetch(d4); ignoreRange = false;
            Check(VoiceSetup.Unexpected(d4) == null, "A server that cannot continue starts the file again");
            var d6 = VoiceLayout.Resolve(Fake(Path.Combine(scratch, "d6"))); int delay = VoiceDownload.RetryDelay; VoiceDownload.RetryDelay = 1;
            Directory.CreateDirectory(d6.DownloadVoices); File.WriteAllBytes(Path.Combine(d6.Download, VoiceFile.SetupName + ".part"), new byte[1234]); asked.Clear();
            Fetch(d6); Check(asked[0].EndsWith("@1234") && asked[1].EndsWith("s@0") && VoiceSetup.Unexpected(d6) == null, "A damaged or outdated part file is replaced by itself");
            VoiceDownload.RetryDelay = delay;
            var good = server[B + "troll"]; server[B + "troll"] = good.Select(v => (byte)(v ^ 1)).ToArray();
            var d5 = VoiceLayout.Resolve(Fake(Path.Combine(scratch, "d5"))); Refuses(() => Fetch(d5), "not the one this launcher checked", "A swapped voice file is thrown away");
            Check(!File.Exists(Path.Combine(d5.DownloadVoices, "troll-2.onnx")), "and never gets its final name");
            server[B + "troll"] = good.Concat(new byte[10]).ToArray(); Refuses(() => Fetch(d5), "not the one this launcher checked", "A file that is too long is refused");
            server[B + "troll"] = good;
            VoiceDownload.OpenOverride = (u, f) => u.Host == "huggingface.co" ? new VoiceResponse { Status = 302, Location = "https://evil.com/x" } : Serve(u, f);
            Refuses(() => Fetch(d5), "unknown address", "A redirect to a stranger stops the download");
            VoiceDownload.OpenOverride = (u, f) => u.Host == "huggingface.co" ? new VoiceResponse { Status = 302, Location = "https://huggingface.co/loop" } : Serve(u, f);
            Refuses(() => Fetch(d5), "Too many redirects", "A redirect loop stops");
            int errors = 0; VoiceDownload.OpenOverride = (u, f) => { errors++; return new VoiceResponse { Status = 503 }; };
            Refuses(() => Fetch(d5), "error 503", "A broken server gives a clear error"); Check(errors == 5, "after five tries");
            VoiceDownload.OpenOverride = Serve;

            // ---- administrator step (fake setup)
            Check(VoiceSetup.RunHelper(new[] { VoiceSetup.Switch, d1.Patches }) == (int)VoiceResult.NotAdministrator, "Refuses to run without administrator rights");
            Check(VoiceSetup.RunHelper(new[] { VoiceSetup.Switch }) == 29 && VoiceSetup.RunHelper(new[] { VoiceSetup.Switch, d1.Patches, "C:\\x" }) == 29, "Accepts exactly one argument");
            VoiceSetup.AdminOverride = () => true; VoiceLayout.FormatOverride = () => "exFAT";
            Check(VoiceSetup.Install(d1.Patches) == VoiceResult.BadFolder, "A drive that cannot protect files is refused"); VoiceLayout.FormatOverride = () => "NTFS";
            VoiceSetup.SkipLocks = true;
            int runs = 0; string ranArgs = null, ranExe = null; bool swapBlocked = false, renameBlocked = false; string engine = null, location = null;
            VoiceSetup.EngineOverride = () => engine; VoiceSetup.LocationOverride = () => location;
            var realModels = VoicePins.Models;
            VoiceSetup.RunOverride = (exe, a) => {
                runs++; ranExe = exe; ranArgs = a;
                swapBlocked = Error(() => File.WriteAllText(exe, "evil")) != null && Error(() => File.Delete(exe)) != null && Error(() => File.WriteAllText(Path.Combine(d1.DownloadVoices, "orc-1.onnx"), "evil")) != null;
                renameBlocked = Error(() => Directory.Move(d1.Download, d1.Download + "2")) != null && Error(() => Directory.Move(d1.Main, d1.Main + "2")) != null;
                return 7;
            };
            Check(VoiceSetup.Install(patches + "x") == VoiceResult.BadFolder && VoiceSetup.Install("C:\\Windows") == VoiceResult.BadFolder && runs == 0, "Administrator step refuses other folders");
            running = true; Check(VoiceSetup.Install(d1.Patches) == VoiceResult.GameRunning && runs == 0, "Administrator step waits for WoW to close"); running = false;
            File.WriteAllText(Path.Combine(d1.Download, "version.dll"), "evil"); Check(VoiceSetup.Install(d1.Patches) == VoiceResult.UnexpectedFile && runs == 0, "A planted DLL beside the setup stops everything"); File.Delete(Path.Combine(d1.Download, "version.dll"));
            var exeBytes = File.ReadAllBytes(Path.Combine(d1.Download, VoiceFile.SetupName)); var evil = (byte[])exeBytes.Clone(); evil[0] ^= 1;
            File.WriteAllBytes(Path.Combine(d1.Download, VoiceFile.SetupName), evil); Check(VoiceSetup.Install(d1.Patches) == VoiceResult.WrongFile && runs == 0, "A swapped setup is never run"); File.WriteAllBytes(Path.Combine(d1.Download, VoiceFile.SetupName), exeBytes);
            using (File.Open(Path.Combine(d1.DownloadVoices, "orc-1.onnx"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) Check(VoiceSetup.Install(d1.Patches) == VoiceResult.WrongFile && runs == 0, "A file another program holds open for writing is refused");
            Check(VoiceSetup.Install(d1.Patches) == VoiceResult.SetupFailed && runs == 1, "A failing setup is reported");
            Check(swapBlocked, "While the setup runs, nobody can overwrite or delete the checked files"); Check(renameBlocked, "or rename the Epsilon folder underneath them");
            Check(ranExe == Path.Combine(d1.Download, VoiceFile.SetupName) && ranArgs.Contains("/DIR=\"" + d1.Voices + "\"") && !ranArgs.Contains("skyborne"), "The setup is told to install inside Epsilon only");
            Check(File.Exists(ranExe), "Downloads are kept after a failure");
            VoiceSetup.RunOverride = (exe, a) => { runs++; Directory.CreateDirectory(d1.Voices); File.WriteAllText(Path.Combine(d1.Voices, "spoken_voice.dll"), "wrong"); engine = Path.Combine(d1.Voices, "spoken_voice.dll"); location = d1.Voices + "\\"; return 0; };
            Check(VoiceSetup.Install(d1.Patches) == VoiceResult.CheckFailed, "An unknown voice engine fails the final check");
            engine = Path.Combine(scratch, "elsewhere", "spoken_voice.dll"); location = Path.Combine(scratch, "elsewhere"); Directory.CreateDirectory(location); File.WriteAllText(engine, "x");
            Check(VoiceSetup.Install(d1.Patches) == VoiceResult.AlreadyElsewhere, "Voices installed elsewhere are left alone");
            Check(VoiceSetup.Installed() == location, "Installed voices are recognised"); engine = "C:\\other.dll"; Check(VoiceSetup.Installed() == null, "A registration pointing somewhere else does not count");
            engine = location = null;
            string stray = Path.Combine(d1.Download, "mine.txt"); File.WriteAllText(stray, "mine"); Error(() => VoiceSetup.RemoveDownload(d1)); Check(File.Exists(stray), "Clean-up never deletes a file it did not download");

            // ---- permissions
            Check(VoiceSetup.OnlyAdminsCanWrite(VoiceSetup.LockedRules(true)), "The voice folder's rules let only administrators write");
            var rules = VoiceSetup.LockedRules(true); rules.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), FileSystemRights.AppendData, AccessControlType.Allow));
            Check(!VoiceSetup.OnlyAdminsCanWrite(rules), "One extra write permission is noticed");
            rules = VoiceSetup.LockedRules(true); rules.SetOwner(WindowsIdentity.GetCurrent().User); Check(!VoiceSetup.OnlyAdminsCanWrite(rules), "A folder owned by a normal user is noticed");
            foreach (int right in new[] { 2, 4, 0x40, 0x10000, 0x40000, 0x80000, 0x100, 0x10 })   // add file, add folder, delete child, delete, permissions, owner, attributes
                Check(!Windows(VoiceSetup.LockedRules(true), right), "Windows denies a normal program right 0x" + right.ToString("x") + " on the voice folder");
            Check(Windows(VoiceSetup.LockedRules(true), 0x1200a9), "but lets WoW read and run from it");

            // ---- whole job
            var j = VoiceLayout.Resolve(Fake(Path.Combine(scratch, "job"))); int percent = -1; bool fell = false; int elevated = 0;
            Func<bool, CancellationToken, string> job = (v, c) => VoiceJob.Run(j.Patches, v, p => { }, (n, t) => { if (n < percent) fell = true; percent = n; }, c);
            VoiceJob.ElevateOverride = (l, p) => { elevated++; p(.5); Directory.CreateDirectory(l.Voices); location = l.Voices; engine = Path.Combine(l.Voices, "spoken_voice.dll"); File.WriteAllText(engine, "x"); VoiceSetup.RemoveDownload(l); p(1); return 0; };
            VoiceJob.FreeOverride = m => 1000; Refuses(() => job(true, CancellationToken.None), "Not enough free space", "Too little disk space is said up front"); Check(!Directory.Exists(j.Addon) && !Directory.Exists(j.Download), "before anything is written"); VoiceJob.FreeOverride = m => long.MaxValue;
            running = true; Refuses(() => job(true, CancellationToken.None), "Close WoW", "Asks to close WoW first"); running = false;
            percent = -1; string text = job(true, CancellationToken.None);
            Check(percent == 1000 && !fell && elevated == 1 && VoiceAddon.State(j) == AddonState.Current && !Directory.Exists(j.Download), "One click installs addon and voices, 0 to 100%, and clears the download");
            percent = -1; text = job(true, CancellationToken.None); Check(elevated == 1 && text.Contains("already installed"), "Running it again does not reinstall");
            location = engine = null; var k = j; j = VoiceLayout.Resolve(Fake(Path.Combine(scratch, "job2"))); percent = -1; asked.Clear(); job(false, CancellationToken.None);
            Check(elevated == 1 && asked.Count == 0 && percent == 1000 && VoiceAddon.State(j) == AddonState.Current, "Addon only downloads nothing and needs no permission prompt");
            VoiceJob.ElevateOverride = (l, p) => (int)VoiceResult.SetupFailed; percent = -1; Refuses(() => job(true, CancellationToken.None), "install.log", "A setup error is explained");
            foreach (VoiceResult r in Enum.GetValues(typeof(VoiceResult))) if (r != VoiceResult.Ok && r != VoiceResult.Failed) Check(!VoiceSetup.Explain((int)r).Contains("unexpectedly"), "Explains " + r);

            // ---- steadier pace and updates for players who have the voices
            VoiceJob.ElevateOverride = null; location = engine = null;
            var st = VoiceLayout.Resolve(Fake(Path.Combine(scratch, "steady"))); const string json = "{\r\n  \"name\": \"x\",\r\n  \"inference\": {\r\n    \"noise_scale\": 0.6,\r\n    \"noise_w\": 0.65\r\n  }\r\n}";
            Func<string, string> vj = m => Path.Combine(st.Voices, "voices", m, "voice.json"); var names = VoicePins.Models.Select(m => m.Split('|')[0]).ToArray();
            foreach (var m in names) { Directory.CreateDirectory(Path.GetDirectoryName(vj(m))); File.WriteAllText(vj(m), json); }
            string strange = Path.Combine(st.Voices, "voices", "someone_else"); Directory.CreateDirectory(strange); File.WriteAllText(Path.Combine(strange, "voice.json"), json);
            Check(!VoiceSteady.Needed(st), "No pace change offered without registered voices");
            location = st.Voices; engine = Path.Combine(st.Voices, "spoken_voice.dll"); File.WriteAllText(engine, "x"); Check(VoiceSteady.Needed(st), "Voices with the uneven pace are noticed");
            VoiceSetup.AdminOverride = () => false; Check(VoiceSetup.RunHelper(new[] { VoiceSteady.Switch, st.Patches }) == (int)VoiceResult.NotAdministrator, "The pace step needs administrator rights"); VoiceSetup.AdminOverride = () => true;
            Check(VoiceSteady.Run("C:\\Windows") == VoiceResult.BadFolder && VoiceSteady.Run(d1.Patches) == VoiceResult.AlreadyElsewhere, "and only touches this Epsilon's own voices");
            running = true; Check(VoiceSteady.Run(st.Patches) == VoiceResult.GameRunning, "and waits for WoW to close"); running = false;
            VoiceSetup.SkipLocks = false; Check(VoiceSteady.Run(st.Patches) == VoiceResult.UnsafeVoiceFolder && File.ReadAllText(vj(names[0])) == json, "and refuses a voice folder that is not protected"); VoiceSetup.SkipLocks = true;
            using (File.Open(vj(names[5]), FileMode.Open, FileAccess.Read, FileShare.Read)) Check(VoiceSteady.Run(st.Patches) == VoiceResult.SteadyFailed && VoiceSteady.Needed(st), "A file in use is reported, to try again");
            int asksteady = 0; VoiceJob.SteadyOverride = l => { asksteady++; return VoiceSetup.RunHelper(new[] { VoiceSteady.Switch, l.Patches }); };
            string said = VoiceJob.Run(st.Patches, true, p => { }, (n, t) => { }, CancellationToken.None);
            Check(asksteady == 1 && said.Contains("steadier pace") && names.All(m => File.ReadAllText(vj(m)) == json.Replace("0.65", "0.1")) && !VoiceSteady.Needed(st), "Yes makes all " + names.Length + " voices steadier and changes only that number");
            Check(File.ReadAllText(Path.Combine(strange, "voice.json")) == json && Directory.GetFiles(st.Voices, "*.new", SearchOption.AllDirectories).Length == 0, "Other files are left alone, nothing left behind");
            said = VoiceJob.Run(st.Patches, true, p => { }, (n, t) => { }, CancellationToken.None); Check(asksteady == 1 && !said.Contains("steadier"), "Done once, it is not asked again");
            foreach (var odd in new[] { "{}", "{\"noise_w\": \"x\"}", "{\"noise_w\": 0.05}", "{\"noise_w\": 0.65, \"noise_w\": 0.65}", new string(' ', 70000) + json }) { File.WriteAllText(vj(names[0]), odd); VoiceSteady.Apply(st); Check(File.ReadAllText(vj(names[0])) == odd, "Left as it is: " + odd.Trim().Substring(0, Math.Min(30, odd.Trim().Length)).Replace("\r\n", " ")); }
            File.WriteAllText(vj(names[0]), json); VoiceJob.SteadyOverride = l => { throw new IOException("Windows' permission prompt was answered with No."); };
            said = VoiceJob.Run(st.Patches, true, p => { }, (n, t) => { }, CancellationToken.None); Check(said.Contains("addon is installed") && said.Contains("answered with No"), "No at Windows' prompt still leaves the addon updated, and says so");
            string stoc = Path.Combine(st.Addon, "SpokenPlayers.toc"); Check(!VoiceAddon.Outdated(st), "The shipped addon is not outdated"); File.WriteAllText(stoc, File.ReadAllText(stoc).Replace(VoicePins.AddonVersion, "0.24.1-epsilon8")); Check(VoiceAddon.Outdated(st), "epsilon8 is outdated");
            VoiceJob.SteadyOverride = null; location = engine = null;

            // ---- window
            Application.EnableVisualStyles(); WindowsFormsSynchronizationContext.AutoInstall = false; SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            var w = VoiceLayout.Resolve(Fake(Path.Combine(scratch, "gui"))); string site = null, asks = null; bool answer = true;
            Action<VoiceManagerWindow, string> shot = (f, name) => { using (var b = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(b, new Rectangle(0, 0, f.Width, f.Height)); b.Save(args[1] + "-" + name + ".png"); } };
            Func<VoiceManagerWindow, bool> fits = f => f.Controls.OfType<Label>().All(l => l.Text.Length == 0 || TextRenderer.MeasureText(l.Text, l.Font, new Size(l.Width, 0), TextFormatFlags.WordBreak).Height <= l.Height + 2);
            Action<Func<bool>> pump = until => { var s = Stopwatch.StartNew(); while (!until() && s.Elapsed.TotalSeconds < 20) { Application.DoEvents(); Thread.Sleep(5); } };
            Func<VoiceManagerWindow> show = () => { var f = new VoiceManagerWindow(w.Patches) { StartPosition = FormStartPosition.Manual, Location = new Point(-4000, -4000), OpenSite = u => site = u, Ask = (t, m) => { asks = m; return answer; } }; f.Show(); Application.DoEvents(); return f; };
            VoiceFile.AllOverride = null; using (var f = show()) { shot(f, "ask"); Check(fits(f), "First page: no text is cut off"); } VoiceFile.AllOverride = () => small;
            using (var f = show())
            {
                Check(f.Yes.Enabled && f.No.Enabled && f.No.Text == "No", "The window asks Yes or No");
                VoiceDownload.OpenOverride = (u, o) => { Thread.Sleep(80); return Serve(u, o); };
                VoiceJob.ElevateOverride = (l, p) => { p(.4); Thread.Sleep(400); Directory.CreateDirectory(l.Voices); location = l.Voices; engine = Path.Combine(l.Voices, "spoken_voice.dll"); File.WriteAllText(engine, "x"); VoiceSetup.RemoveDownload(l); return 0; };
                f.Yes.PerformClick(); pump(() => f.PercentText != "0%" && f.PercentText != ""); Check(f.Working && f.No.Text == "Cancel" && !f.Yes.Enabled, "While working: percentage and Cancel");
                pump(() => f.StatusText.StartsWith("Installing the voices")); Application.DoEvents(); Check(!f.No.Enabled, "Cancel is off while the setup itself runs"); shot(f, "working"); f.Close(); Check(f.Visible, "and the window cannot be closed then");
                pump(() => !f.Working); shot(f, "done"); Check(f.PercentText == "100%" && f.Controls.OfType<Label>().Any(l => l.Text.Contains("All race voices are installed")) && fits(f), "Finishes at 100%");
            }
            string oldToc = Path.Combine(w.Addon, "SpokenPlayers.toc"), current = File.ReadAllText(oldToc); File.WriteAllText(oldToc, current.Replace(VoicePins.AddonVersion, "0.24.1-epsilon8"));
            string uneven = Path.Combine(w.Voices, "voices", names[0], "voice.json"); Directory.CreateDirectory(Path.GetDirectoryName(uneven)); File.WriteAllText(uneven, json);
            using (var f = show())
            {
                Check(f.Yes.Enabled && fits(f) && f.Controls.OfType<Label>().Any(l => l.Text == "Update character voices?"), "An older version is offered as an update"); shot(f, "update");
                VoiceJob.SteadyOverride = l => VoiceSetup.RunHelper(new[] { VoiceSteady.Switch, l.Patches }); f.Yes.PerformClick(); pump(() => !f.Working); Application.DoEvents();
                Check(f.Controls.OfType<Label>().Any(l => l.Text.Contains("They now speak at a steadier pace")) && fits(f) && VoiceAddon.State(w) == AddonState.Current && !VoiceSteady.Needed(w), "and Yes brings both up to date"); shot(f, "updated"); VoiceJob.SteadyOverride = null;
            }
            using (var f = show()) { Check(!f.Yes.Enabled && f.No.Text == "Close", "Already installed is shown as such"); shot(f, "installed"); }
            location = engine = null; w = VoiceLayout.Resolve(Fake(Path.Combine(scratch, "gui2")));
            using (var f = show()) { f.Website.PerformClick(); pump(() => site != null); Check(site == "https://spokenplayers.sahnet.ee" && VoiceAddon.State(w) == AddonState.Current && !Directory.Exists(w.Download), "Addon only, then the author's website opens"); }
            site = null; VoiceDownload.OpenOverride = (u, o) => new VoiceResponse { Status = 503 };
            using (var f = show()) { f.Yes.PerformClick(); pump(() => asks != null && !f.Working); Application.DoEvents(); Check(asks != null && asks.Contains("error 503") && site != null && f.Yes.Text == "Try again" && f.Yes.Enabled, "If the download fails it offers the website and a retry"); }
            VoiceDownload.OpenOverride = (u, o) => { Thread.Sleep(200); return Serve(u, o); };
            using (var f = show()) { f.Yes.PerformClick(); pump(() => f.StatusText.StartsWith("Downloading")); f.No.PerformClick(); pump(() => !f.Working); Application.DoEvents(); Check(f.Yes.Text == "Continue" && f.Yes.Enabled, "Cancel can be continued"); }

            Console.WriteLine(failures == 0 ? "ALL " + count + " VOICE MANAGER CHECKS PASSED" : failures + " of " + count + " FAILED");
            return failures == 0 ? 0 : 1;
        }
    }
}
