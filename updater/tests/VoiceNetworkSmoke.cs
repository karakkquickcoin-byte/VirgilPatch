using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;

namespace VirgilPatch
{
    // Optional network test of Voice Manager (3.5 GB). arg: new scratch folder on a drive with 4 GB free.
    // Downloads the real setup and all 46 voices into a fake Epsilon folder, stopping once and continuing.
    // The setup is checked but never run; nothing is installed or registered.
    static class VoiceNetworkSmoke
    {
        static int Main(string[] args)
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; ServicePointManager.CheckCertificateRevocationList = true;
            string main = Path.Combine(Path.GetFullPath(args[0]), "Epsilon"), patches = Path.Combine(main, "_retail_", "Patches");
            Directory.CreateDirectory(patches); Directory.CreateDirectory(Path.Combine(main, "Data"));
            foreach (var f in new[] { "Epsilon.exe", "_retail_\\Wow.exe", "_retail_\\EpsilonAddon.dll" }) File.WriteAllText(Path.Combine(main, f), "x");
            PatchParking.GameRunningOverride = () => false; VoiceSetup.LocationOverride = VoiceSetup.EngineOverride = () => null;
            var x = VoiceLayout.Resolve(patches);
            using (var stop = new CancellationTokenSource())
                try { VoiceDownload.Fetch(x, p => { }, (d, t) => { if (d > 40000000) stop.Cancel(); }, stop.Token); Console.WriteLine("FAIL did not stop"); return 1; }
                catch (OperationCanceledException) { Console.WriteLine("PASS stopped at " + Directory.GetFiles(x.DownloadVoices, "*.part").Sum(f => new FileInfo(f).Length) + " bytes"); }
            VoiceDownload.Fetch(x, p => Console.WriteLine(p), (d, t) => { }, CancellationToken.None);
            Console.WriteLine((VoiceSetup.Unexpected(x) == null ? "PASS" : "FAIL") + " exactly the expected files");
            VoiceSetup.AdminOverride = () => true; VoiceSetup.SkipLocks = true; VoiceLayout.FormatOverride = () => "NTFS";
            VoiceSetup.RunOverride = (e, a) => { Console.WriteLine("PASS all files checked again while held open; the setup would now run"); return 7; };
            var r = VoiceSetup.Install(patches); Console.WriteLine((r == VoiceResult.SetupFailed ? "PASS" : "FAIL") + " administrator step reached the setup: " + r);
            return r == VoiceResult.SetupFailed ? 0 : 1;
        }
    }
}
