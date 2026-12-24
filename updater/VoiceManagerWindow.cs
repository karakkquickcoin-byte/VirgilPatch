using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace VirgilPatch
{
    // One question, one progress bar: "Install voices?" Yes / No, or the addon alone plus the author's website.
    sealed class VoiceManagerWindow : Form
    {
        readonly string patches;
        readonly Label question = new Label { UseMnemonic = false };
        readonly Label about = new Label { UseMnemonic = false };
        readonly Label status = new Label { UseMnemonic = false };
        readonly Label amount = new Label { UseMnemonic = false };
        readonly Label percent = new Label { UseMnemonic = false, TextAlign = ContentAlignment.MiddleRight };
        readonly LauncherProgress bar = new LauncherProgress();
        internal readonly Button Yes = new LauncherButton { Text = "Yes, install", Primary = true };
        internal readonly Button No = new LauncherButton { Text = "No" };
        internal readonly Button Website = new LauncherButton { Text = "Addon only, open website for voices" };
        CancellationTokenSource work;
        bool finished;
        internal Action<string> OpenSite;           // tests
        internal Func<string, string, bool> Ask;    // tests
        internal string StatusText { get { return status.Text; } }
        internal string PercentText { get { return percent.Text; } }
        internal bool Working { get { return work != null; } }

        internal static bool Open(IWin32Window owner, string patchesDir)
        {
            try { VoiceLayout.Resolve(patchesDir); }
            catch (Exception ex) { MessageBox.Show(owner, ex.Message, "Voice Manager", MessageBoxButtons.OK, MessageBoxIcon.Warning); return false; }
            using (var window = new VoiceManagerWindow(patchesDir)) window.ShowDialog(owner);
            return true;
        }

        internal VoiceManagerWindow(string patchesDir)
        {
            patches = patchesDir;
            var x = VoiceLayout.Resolve(patchesDir);
            string installed = VoiceSetup.Installed();
            AddonState addon = VoiceAddon.State(x);
            Text = "Voice Manager";
            StartPosition = FormStartPosition.CenterParent; ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.FixedDialog; MinimizeBox = false; MaximizeBox = false;
            AutoScaleDimensions = new SizeF(96f, 96f); AutoScaleMode = AutoScaleMode.Dpi; Font = new Font("Segoe UI", 10f);
            ClientSize = new Size(640, 470); BackColor = LauncherPalette.Panel; ForeColor = LauncherPalette.Text;

            question.Font = new Font("Georgia", 17f); question.ForeColor = LauncherPalette.Cream;
            bool steady = VoiceSteady.Needed(x), update = installed != null && addon != AddonState.Missing;
            question.Text = update ? "Update character voices?" : "Install character voices?";
            question.SetBounds(24, 18, 592, 36);
            bool ready = installed != null && (addon == AddonState.Current || addon == AddonState.Newer) && !steady;
            if (ready) question.Text = "Character voices";
            about.Text = ready
                ? "The addon and the race voices are already installed.\r\n\r\nVoices: " + installed
                : update
                ? "Yes updates the Spoken Players addon: one lasting voice per character, natural pauses, tone, and better names. " +
                  "Your settings stay, and the old copy is kept." + (steady ? "\r\n\r\nIt also makes the voices speak at a steadier pace. Windows asks for permission once for that." : "") +
                  "\r\n\r\nThe race voices are already on this PC:\r\n" + installed + "\r\n\r\nClose WoW and the Epsilon launcher first."
                : "Players and NPCs speak their chat out loud, each race in its own voice.\r\n\r\n" +
                  (installed != null
                    ? "Yes installs the Spoken Players addon. The race voices are already on this PC:\r\n" + installed + "\r\n\r\n"
                    : "Yes installs everything: the Spoken Players addon and all race voices. The download is " + PatchDialogs.Size(VoiceJob.DownloadBytes) +
                      ". You can cancel and continue later.\r\n\r\n" +
                      "Windows will ask for permission once. The voices come from the addon's author, sahnetee. Their setup adds the author's own certificate " +
                      "to the ones Windows trusts, because WoW only loads signed voices. Uninstalling the voices removes it.\r\n\r\n") +
                  "All files go into this Epsilon folder and nowhere else:\r\n" + x.Main + "\r\n\r\nClose WoW and the Epsilon launcher first.";
            if (update) Yes.Text = "Yes, update";
            about.SetBounds(24, 62, 592, 262);
            status.ForeColor = LauncherPalette.Gold; status.SetBounds(24, 330, 520, 40);
            percent.Font = new Font("Segoe UI", 12f, FontStyle.Bold); percent.SetBounds(546, 330, 70, 26);
            bar.SetBounds(24, 374, 592, 10);
            amount.ForeColor = LauncherPalette.Muted; amount.SetBounds(24, 388, 592, 20);
            Yes.SetBounds(24, 416, 160, 38); No.SetBounds(194, 416, 110, 38); Website.SetBounds(336, 416, 280, 38);
            Yes.Enabled = !ready; Website.Visible = installed == null;
            if (ready) No.Text = "Close";
            Controls.AddRange(new Control[] { question, about, status, percent, bar, amount, Yes, No, Website });
            AcceptButton = Yes;

            Yes.Click += async delegate { await Install(true); };
            Website.Click += async delegate { await Install(false); };
            No.Click += delegate { if (work == null) Close(); else CancelWork(); };
            FormClosing += (s, e) => { if (work != null) { e.Cancel = true; CancelWork(); } };
        }

        bool Confirm(string text) { return Ask != null ? Ask(Text, text) : MessageBox.Show(this, text, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes; }

        void CancelWork()
        {
            if (work == null || work.IsCancellationRequested || !No.Enabled) return;
            work.Cancel(); No.Enabled = false; status.Text = "Stopping…";
        }

        void OpenWebsite()
        {
            if (OpenSite != null) { OpenSite(VoiceFile.Site); return; }
            try { Process.Start(new ProcessStartInfo(VoiceFile.Site) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(this, "Open this page in your browser:\r\n" + VoiceFile.Site + "\r\n\r\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Information); }
        }

        internal async Task Install(bool voices)
        {
            if (work != null || finished) return;
            string failure = null; bool cancelled = false;
            using (var operation = new CancellationTokenSource())
            {
                work = operation;
                Yes.Enabled = Website.Enabled = false; No.Text = "Cancel"; No.Enabled = true;
                IProgress<Tuple<int, string>> report = new Progress<Tuple<int, string>>(p => {
                    if (work == null) return;
                    bar.Value = Math.Max(0, Math.Min(1000, p.Item1)); percent.Text = bar.Value / 10 + "%"; amount.Text = p.Item2;
                });
                IProgress<string> phase = new Progress<string>(p => {
                    if (work == null || operation.IsCancellationRequested) return;
                    status.Text = p;
                    if (p.StartsWith("Installing the voices", StringComparison.Ordinal) || p.StartsWith("Steadying", StringComparison.Ordinal)) No.Enabled = false;   // the setup must not be cut off
                });
                report.Report(Tuple.Create(0, ""));
                try
                {
                    var token = operation.Token;
                    string done = await Task.Run(() => VoiceJob.Run(patches, voices, phase.Report, (v, t) => report.Report(Tuple.Create(v, t)), token));
                    finished = true;
                    work = null;
                    bar.Value = 1000; percent.Text = "100%"; amount.Text = "";
                    question.Text = voices ? "Done. Start Epsilon." : "Addon installed";
                    status.Text = "";
                    about.Text = done + "\r\n\r\n" + (voices
                        ? "Type /sp test in game to hear it, or /sp for settings.\r\n\r\nIf the addon is off, tick Spoken Players in the AddOns list on the character screen."
                        : "The author's website is opening. Download the setup there and run it yourself, then start Epsilon and type /sp test.\r\n\r\n" + VoiceFile.Site);
                }
                catch (OperationCanceledException) { cancelled = true; }
                catch (Exception ex) { failure = ex.Message; }
                finally { work = null; }
            }
            No.Enabled = true; No.Text = "Close";
            if (finished) { if (!voices) OpenWebsite(); return; }
            Yes.Enabled = Website.Enabled = true;
            Yes.Text = "Try again";
            if (cancelled) { status.Text = "Stopped. What was downloaded is kept; press Continue to go on."; Yes.Text = "Continue"; return; }
            status.Text = "Not finished.";
            if (voices && VoiceSetup.Installed() == null)
            {
                if (Confirm(failure + "\r\n\r\nOpen the author's website to download the voices yourself instead?")) OpenWebsite();
            }
            else if (Ask != null) Ask(Text, failure);
            else MessageBox.Show(this, failure, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    partial class MainForm
    {
        readonly Button voiceManagerBtn = new LauncherButton { Text = "Voice Manager", AccessibleName = "Voice Manager: install character voices for Epsilon" };

        void OpenVoiceManager()
        {
            if (isBusy || cts != null)
            {
                MessageBox.Show(this, "Wait for the current updater operation to finish before opening Voice Manager.",
                    "Voice Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (string.IsNullOrEmpty(state.patches_dir) && !PickFolder()) return;
            if (VoiceManagerWindow.Open(this, state.patches_dir)) status.Text = "Voice Manager closed.";
            VoiceHint();
        }

        // Tells players who have the voices that there is a newer version. Nothing is installed by itself.
        internal void VoiceHint()
        {
            bool update = false;
            try { var x = VoiceLayout.Resolve(state.patches_dir); update = VoiceAddon.Outdated(x) || (Directory.Exists(x.Addon) && VoiceSteady.Needed(x)); }
            catch (Exception) { }
            voiceManagerBtn.Text = update ? "Voice Manager: update" : "Voice Manager";
        }
    }
}
