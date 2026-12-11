using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using VirgilPatch;

// Offline checks for MANUAL INSTALL / "Download entire patch" (1.5.15). Synthetic data only; never touches a game folder.
class ManualFixture : ISource
{
    public Dictionary<string, byte[]> Data = new Dictionary<string, byte[]>();
    public HashSet<string> Corrupt = new HashSet<string>();
    public int Downloads;
    public Action OnDownload;
    public string ResolveCommit() { return "local"; }
    public string Describe() { return "offline manual-install test"; }
    public byte[] Get(string commit, string path) { return Data[path]; }
    public void Download(string commit, string path, string dest, long max, Action<long> progress)
    {
        Interlocked.Increment(ref Downloads);
        if (OnDownload != null) OnDownload();
        var bytes = Data[path];
        if (Corrupt.Contains(path)) { bytes = (byte[])bytes.Clone(); bytes[0] ^= 0xFF; }
        using (var input = new MemoryStream(bytes))
        using (var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write)) GitHubSource.CopyLimited(input, output, max, progress);
    }
    static object Info(byte[] data, int id)
    {
        using (var sha = SHA1.Create()) return new { size = data.Length, id = id,
            sha = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes("blob " + data.Length + "\0").Concat(data).ToArray())).Replace("-", "").ToLowerInvariant() };
    }
    public void Publish()
    {
        var js = new JavaScriptSerializer();
        var rnd = new Random(7);
        var patches = new Dictionary<string, object>();
        int id = 1;
        foreach (var p in new[] { new { Key = "Chronicles-Test", Version = "5.0.0.3" }, new { Key = "Chronicles-Other", Version = "5.0.0" } })
        {
            string dir = "patches/" + p.Key + "(" + p.Version + ")";
            var files = new Dictionary<string, object>();
            var listed = new List<object>();
            foreach (var name in new[] { "Sound/a.ogg", "Sound/Deep/b.ogg", "big.ogg" })
            {
                var bytes = new byte[name == "big.ogg" ? 5 * 1024 * 1024 + 17 : 1000 + id];
                rnd.NextBytes(bytes);
                Data[dir + "/" + name] = bytes;
                files[name] = Info(bytes, id);
                listed.Add(new { file = name, id = id });
                id++;
            }
            var meta = Encoding.UTF8.GetBytes(js.Serialize(new { name = p.Key, version = p.Version, files = listed }));
            Data[dir + "/patch.json"] = meta;
            patches[p.Key] = new { repo_dir = dir, version = p.Version, patch_json = Info(meta, 0), files = files };
        }
        Data["index.json"] = Encoding.UTF8.GetBytes(js.Serialize(new { format = 2, published = "manual test", patches = patches }));
    }
}

class ManualInstallTests
{
    static int passed;
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL: " + what); passed++; Console.WriteLine("PASS " + what); }

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            string root = args[0]; Directory.CreateDirectory(root);
            Config.StateDir = Path.Combine(root, "state");
            var src = new ManualFixture(); src.Publish();
            var plan = new Updater(src, State.Load()).Catalog();
            Check(ManualInstall.FolderName(plan, "Chronicles-Test") == "Chronicles-Test(5.0.0)", "ZIP folder uses the same Patches folder name Update installs to");

            // 1. full download of both patches
            string outDir = Path.Combine(root, "out"); Directory.CreateDirectory(outDir);
            string zip = Path.Combine(outDir, "all.zip");
            long lastDone = -1, lastTotal = -1;
            ManualInstall.Build(src, plan, plan.Patches.ToArray(), zip, s => { }, (d, t) => { lastDone = d; lastTotal = t; }, CancellationToken.None);
            Check(File.Exists(zip), "ZIP saved");
            Check(!File.Exists(zip + ".partial") && Directory.GetDirectories(outDir).Length == 0, "no partial file or work folder left behind");
            Check(lastDone == lastTotal && lastTotal == plan.Files.Values.Sum(f => f.Size), "progress reaches 100%");
            using (var a = ZipFile.OpenRead(zip))
            {
                foreach (var f in plan.Files.Values)
                {
                    var e = a.GetEntry(ManualInstall.FolderName(plan, f.Patch) + "/" + f.Name);
                    if (e == null) throw new Exception("FAIL: missing " + f.Key);
                    using (var s = e.Open()) using (var m = new MemoryStream()) { s.CopyTo(m); if (!m.ToArray().SequenceEqual(src.Data[f.RepoPath])) throw new Exception("FAIL: bytes differ " + f.Key); }
                }
                Check(true, "all " + plan.Files.Count + " files (assets + patch.json) present and byte-identical");
                Check(a.GetEntry("HOW TO INSTALL.txt") != null, "install instructions included");
                Check(a.Entries.Count == plan.Files.Count + 1, "nothing extra in the ZIP");
            }

            // 1b. extracting into a Patches folder gives exactly the layout Update expects, and Update then has nothing to fetch
            string patches = Path.Combine(root, "Epsilon", "_retail_", "Patches"); Directory.CreateDirectory(patches);
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(patches), "Wow.exe"), "");
            ZipFile.ExtractToDirectory(zip, patches);
            File.Delete(Path.Combine(patches, "HOW TO INSTALL.txt"));
            var st = State.Load(); st.patches_dir = patches;
            int before = src.Downloads;
            var check = new Updater(src, st).Check();
            Check(check.Fetch.Count == 0, "after manual install, Update finds nothing to download (" + check.Fetch.Count + " to fetch)");

            // 2. one patch only
            string one = Path.Combine(outDir, "one.zip");
            ManualInstall.Build(src, plan, new[] { "Chronicles-Other" }, one, s => { }, (d, t) => { }, CancellationToken.None);
            using (var a = ZipFile.OpenRead(one)) Check(a.Entries.All(e => e.FullName.StartsWith("Chronicles-Other(5.0.0)/") || e.FullName == "HOW TO INSTALL.txt") && a.Entries.Count == 5, "single-patch selection contains only that patch");

            // 3. a corrupt download is retried, then fails without leaving a ZIP
            src.Corrupt.Add(plan.Files.Values.First(f => f.Name == "big.ogg").RepoPath);
            string bad = Path.Combine(outDir, "bad.zip"); bool threw = false;
            try { ManualInstall.Build(src, plan, plan.Patches.ToArray(), bad, s => { }, (d, t) => { }, CancellationToken.None); } catch (InvalidDataException) { threw = true; }
            Check(threw && !File.Exists(bad) && !File.Exists(bad + ".partial") && Directory.GetDirectories(outDir).Length == 0, "checksum mismatch rejected; no ZIP, partial or work folder left");
            src.Corrupt.Clear();

            // 4. cancellation
            var cts = new CancellationTokenSource(); int n = 0;
            src.OnDownload = () => { if (++n == 3) cts.Cancel(); };
            string can = Path.Combine(outDir, "cancel.zip"); threw = false;
            try { ManualInstall.Build(src, plan, plan.Patches.ToArray(), can, s => { }, (d, t) => { }, cts.Token); } catch (OperationCanceledException) { threw = true; }
            Check(threw && !File.Exists(can) && !File.Exists(can + ".partial") && Directory.GetDirectories(outDir).Length == 0, "cancel removes the unfinished ZIP");
            src.OnDownload = null;

            // 5. Downloads folder resolves
            Check(Directory.Exists(ManualInstall.DownloadsFolder()), "Downloads folder found: " + ManualInstall.DownloadsFolder());

            // 6. the button is on the main page, enabled when idle, disabled while busy; optional screenshot
            using (var form = new MainForm(src, null, true))
            {
                form.Opacity = 0; form.ShowInTaskbar = false; form.Show();
                var until = DateTime.Now.AddSeconds(10);
                var busy = typeof(MainForm).GetField("isBusy", BindingFlags.NonPublic | BindingFlags.Instance);
                while ((bool)busy.GetValue(form) && DateTime.Now < until) { Application.DoEvents(); Thread.Sleep(20); }
                var btn = (Button)typeof(MainForm).GetField("manualBtn", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(form);
                Check(btn.Parent == form && btn.Visible && btn.Enabled && btn.Text == "Download entire patch", "\"Download entire patch\" button on main page and enabled");
                Check(form.Controls.OfType<Label>().Any(l => l.Text == "MANUAL INSTALL"), "MANUAL INSTALL heading on main page");
                typeof(MainForm).GetMethod("Busy", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(form, new object[] { true });
                Check(!btn.Enabled, "button disabled while another job runs");
                typeof(MainForm).GetMethod("Busy", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(form, new object[] { false });
                if (args.Length > 1)
                    using (var bmp = new Bitmap(form.ClientSize.Width, form.ClientSize.Height)) { form.DrawToBitmap(bmp, new Rectangle(Point.Empty, form.ClientSize)); bmp.Save(args[1]); }
                form.Close();
            }
            Console.WriteLine("ALL " + passed + " CHECKS PASSED");
            return 0;
        }
        catch (Exception ex) { Console.WriteLine(ex); return 1; }
    }
}
