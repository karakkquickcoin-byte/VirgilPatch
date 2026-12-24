using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace VirgilPatch
{
    sealed class PatchManagerWindow : Form
    {
        readonly string patches;
        readonly PatchManagerSettings settings = PatchManagerSettings.Load();
        readonly CheckedListBox list = new CheckedListBox { CheckOnClick = true, IntegralHeight = false };
        readonly ComboBox loadouts = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        readonly Button useLoadout = new LauncherButton { Text = "Use loadout" };
        readonly Button saveLoadout = new LauncherButton { Text = "Save ticks as loadout…" };
        readonly Button deleteLoadout = new LauncherButton { Text = "Delete loadout" };
        readonly Button apply = new LauncherButton { Text = "Apply changes", Primary = true };
        readonly Button stop = new LauncherButton { Text = "Stop now", Enabled = false };
        readonly Button close = new LauncherButton { Text = "Close" };
        readonly Label status = new Label { AutoEllipsis = true, UseMnemonic = false };
        readonly Label percent = new Label { TextAlign = ContentAlignment.MiddleRight, UseMnemonic = false };
        readonly ProgressBar bar = new ProgressBar { Minimum = 0, Maximum = 100 };
        List<ParkedPatch> entries = new List<ParkedPatch>();
        CancellationTokenSource work;

        internal const string ConsentText =
            "Do you let the Virgil Launcher optimise your patch loadout?\r\n\r\n" +
            "This will not touch anything outside Epsilon. It only uses your Patches folder and one new folder next to it, " +
            "PatchesOFF. Ticked patches stay in Patches; unticked patches are moved, as whole folders, into PatchesOFF so " +
            "Epsilon stops reading them at launch.\r\n\r\n" +
            "Nothing is deleted, downloaded or changed inside a patch. You can move every patch back at any time.";

        internal static bool IsYes(string typed) { return string.Equals(typed, "YES", StringComparison.Ordinal); }

        // Opens the manager after two separate typed YES confirmations. Returns false if the user declined.
        internal static bool Open(IWin32Window owner, string patchesDir)
        {
            string off;
            try { off = PatchParking.OffRoot(patchesDir); }
            catch (Exception ex) { MessageBox.Show(owner, ex.Message, "Patch Manager", MessageBoxButtons.OK, MessageBoxIcon.Warning); return false; }
            string where = "Patches folder:\r\n" + patchesDir + "\r\n\r\nNew folder (created only when a patch is first switched off):\r\n" + off;
            if (!TypeYes(owner, "Patch Manager permission (1 of 2)", ConsentText + "\r\n\r\n" + where)) return false;
            if (!TypeYes(owner, "Patch Manager permission (2 of 2)",
                    "Please confirm once more. Virgil will only move whole patch folders between these two folders:\r\n\r\n" + where)) return false;
            using (var window = new PatchManagerWindow(patchesDir)) window.ShowDialog(owner);
            return true;
        }

        static bool TypeYes(IWin32Window owner, string title, string message)
        {
            using (var dialog = new Form {
                Text = title, StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false, MinimizeBox = false,
                MaximizeBox = false, FormBorderStyle = FormBorderStyle.FixedDialog, AutoScaleMode = AutoScaleMode.Font,
                Font = new Font("Segoe UI", 10f), ClientSize = new Size(600, 400), BackColor = LauncherPalette.Panel, ForeColor = LauncherPalette.Text })
            {
                var text = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Text = message, TabStop = false };
                text.SetBounds(14, 14, 572, 262);
                var label = new Label { Text = "Type YES in capitals to continue:", UseMnemonic = false };
                label.SetBounds(14, 286, 572, 22);
                var input = new TextBox { AccessibleName = "Type YES in capitals", MaxLength = 10 };
                input.SetBounds(14, 312, 572, 26);
                var proceed = new Button { Text = "Continue", DialogResult = DialogResult.OK, Enabled = false };
                proceed.SetBounds(396, 352, 90, 32);
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
                cancel.SetBounds(496, 352, 90, 32);
                input.TextChanged += delegate { proceed.Enabled = IsYes(input.Text); };
                dialog.Controls.AddRange(new Control[] { text, label, input, proceed, cancel });
                dialog.AcceptButton = proceed; dialog.CancelButton = cancel; dialog.ActiveControl = input;
                return dialog.ShowDialog(owner) == DialogResult.OK && IsYes(input.Text);
            }
        }

        public PatchManagerWindow(string patchesDir)
        {
            patches = patchesDir;
            Text = "Patch Manager";
            StartPosition = FormStartPosition.CenterParent; ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.FixedDialog; MinimizeBox = false; MaximizeBox = false;
            AutoScaleMode = AutoScaleMode.Font; Font = new Font("Segoe UI", 10f);
            ClientSize = new Size(640, 560); BackColor = LauncherPalette.Panel; ForeColor = LauncherPalette.Text;

            var intro = new Label { UseMnemonic = false, Text =
                "Ticked = LIVE (in Patches, Epsilon loads it). Unticked = OFFLINE (in PatchesOFF, Epsilon skips it).\r\n" +
                "Epsilon reads every file of every folder in Patches at launch, so parking unused patches speeds it up." };
            intro.SetBounds(16, 12, 608, 44);
            list.SetBounds(16, 62, 608, 250);
            var loadoutLabel = new Label { Text = "Loadout:", UseMnemonic = false }; loadoutLabel.SetBounds(16, 326, 70, 24);
            loadouts.SetBounds(88, 323, 300, 28);
            useLoadout.SetBounds(396, 320, 110, 32);
            deleteLoadout.SetBounds(512, 320, 112, 32);
            saveLoadout.SetBounds(88, 358, 300, 32);
            status.SetBounds(16, 404, 540, 44);
            percent.SetBounds(560, 404, 64, 22);
            bar.SetBounds(16, 452, 608, 18);
            apply.SetBounds(16, 500, 170, 40);
            stop.SetBounds(196, 500, 120, 40);
            close.SetBounds(504, 500, 120, 40);
            Controls.AddRange(new Control[] { intro, list, loadoutLabel, loadouts, useLoadout, deleteLoadout, saveLoadout, status, percent, bar, apply, stop, close });

            list.ItemCheck += (s, e) => {
                var entry = e.Index < entries.Count ? entries[e.Index] : null;
                if (entry != null && entry.Conflict) e.NewValue = e.CurrentValue;   // never touch a folder that exists twice
                if (work != null) e.NewValue = e.CurrentValue;
            };
            useLoadout.Click += delegate { UseLoadout(); };
            saveLoadout.Click += delegate { SaveLoadout(); };
            deleteLoadout.Click += delegate { DeleteLoadout(); };
            apply.Click += async delegate { await ApplyTicks(null); };
            stop.Click += delegate { StopNow(); };
            close.Click += delegate { Close(); };
            FormClosing += (s, e) => {
                if (work == null) return;
                e.Cancel = true;
                MessageBox.Show(this, "Patch Manager is still moving folders. Use Stop now and wait for the current folder to finish.", Text,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            };
            Shown += async delegate { Reload(); SeedDefault(); RefreshLoadouts(); watch.Tick += delegate { NoticeMoves(); }; watch.Start(); await OfferUnfinished(); };
        }

        // Patch folders moved by hand while this window is open are noticed; ticks not applied yet are kept.
        readonly System.Windows.Forms.Timer watch = new System.Windows.Forms.Timer { Interval = 1500 };
        static string Flags(IEnumerable<ParkedPatch> all) { return string.Join("|", all.Select(e => e.Name + (e.InPatches ? "+" : "") + (e.InOff ? "-" : ""))); }
        internal void NoticeMoves()
        {
            if (work != null) return;
            List<ParkedPatch> now;
            try { now = PatchParking.List(patches); } catch (Exception) { return; }
            if (Flags(now) == Flags(entries)) return;
            var before = entries.ToDictionary(e => e.Name, e => e, StringComparer.OrdinalIgnoreCase); var ticked = Ticked();
            Reload();
            for (int i = 0; i < entries.Count; i++)
            {
                ParkedPatch was;
                if (!entries[i].Conflict && before.TryGetValue(entries[i].Name, out was) && was.InPatches == entries[i].InPatches && was.InOff == entries[i].InOff)
                    list.SetItemChecked(i, ticked.Contains(entries[i].Name));
            }
            status.Text = "Your patch folders changed outside Patch Manager. The list is up to date again.";
        }
        protected override void Dispose(bool disposing) { if (disposing) watch.Dispose(); base.Dispose(disposing); }

        void Reload()
        {
            try { entries = PatchParking.List(patches); }
            catch (Exception ex) { entries = new List<ParkedPatch>(); status.Text = ex.Message; }
            list.BeginUpdate(); list.Items.Clear();
            foreach (var e in entries)
                list.Items.Add(e.Name + (e.Conflict ? "   (in BOTH Patches and PatchesOFF - fix by hand, not moved)" : e.InPatches ? "   -  LIVE" : "   -  OFFLINE"), e.InPatches);
            list.EndUpdate();
            int on = entries.Count(e => e.InPatches && !e.Conflict), off = entries.Count(e => !e.InPatches);
            status.Text = on + " live, " + off + " offline. Tick what you want live, then Apply changes.";
        }

        HashSet<string> Ticked()
        {
            var on = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < entries.Count; i++) if (list.GetItemChecked(i)) on.Add(entries[i].Name);
            return on;
        }

        void SeedDefault()
        {
            if (settings.Loadouts.Count != 0) return;
            settings.Loadouts[PatchManagerSettings.DefaultLoadout] = entries.Where(e => e.InPatches && !e.Conflict).Select(e => e.Name).ToList();
            TrySave();
        }

        void RefreshLoadouts(string select = null)
        {
            loadouts.Items.Clear();
            foreach (var name in settings.Loadouts.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)) loadouts.Items.Add(name);
            if (loadouts.Items.Count == 0) return;
            int index = select == null ? -1 : loadouts.Items.IndexOf(select);
            loadouts.SelectedIndex = index >= 0 ? index : 0;
        }

        void UseLoadout()
        {
            var name = loadouts.SelectedItem as string;
            List<string> wanted;
            if (name == null || !settings.Loadouts.TryGetValue(name, out wanted)) return;
            var missing = new List<string>();
            var on = PatchParking.Resolve(wanted, entries, missing);
            for (int i = 0; i < entries.Count; i++)
                if (!entries[i].Conflict) list.SetItemChecked(i, on.Contains(entries[i].Name));
            status.Text = "Loadout \"" + name + "\" ticked. Nothing moves until you press Apply changes." +
                (missing.Count == 0 ? "" : " Not installed: " + string.Join(", ", missing));
        }

        void SaveLoadout()
        {
            string name = AskName(loadouts.SelectedItem as string ?? PatchManagerSettings.DefaultLoadout);
            if (name == null) return;
            if (!settings.Loadouts.ContainsKey(name) && settings.Loadouts.Count >= PatchManagerSettings.MaxLoadouts)
            { status.Text = "You can keep up to " + PatchManagerSettings.MaxLoadouts + " loadouts. Delete one first."; return; }
            if (settings.Loadouts.ContainsKey(name) &&
                MessageBox.Show(this, "Replace the loadout \"" + name + "\" with the current ticks?", Text, MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            settings.Loadouts[name] = Ticked().OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            TrySave(); RefreshLoadouts(name);
            status.Text = "Saved loadout \"" + name + "\" (" + settings.Loadouts[name].Count + " patches on).";
        }

        void DeleteLoadout()
        {
            var name = loadouts.SelectedItem as string;
            if (name == null) return;
            if (MessageBox.Show(this, "Delete the loadout \"" + name + "\"? This only forgets the list of ticks; no patch files are touched.",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            settings.Loadouts.Remove(name); TrySave(); RefreshLoadouts();
            status.Text = "Loadout \"" + name + "\" removed.";
        }

        string AskName(string suggestion)
        {
            using (var dialog = new Form { Text = "Name this loadout", StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false,
                MinimizeBox = false, MaximizeBox = false, FormBorderStyle = FormBorderStyle.FixedDialog, Font = Font, ClientSize = new Size(420, 120) })
            {
                var input = new TextBox { Text = suggestion, MaxLength = PatchManagerSettings.MaxNameLength };
                input.SetBounds(14, 16, 392, 26);
                var ok = new Button { Text = "Save", DialogResult = DialogResult.OK }; ok.SetBounds(220, 72, 90, 32);
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel }; cancel.SetBounds(316, 72, 90, 32);
                dialog.Controls.AddRange(new Control[] { input, ok, cancel });
                dialog.AcceptButton = ok; dialog.CancelButton = cancel;
                if (dialog.ShowDialog(this) != DialogResult.OK) return null;
                string name = PatchManagerSettings.CleanName(input.Text);
                if (name == null) status.Text = "A loadout name needs 1 to " + PatchManagerSettings.MaxNameLength + " normal characters.";
                return name;
            }
        }

        void TrySave()
        {
            try { settings.Save(); }
            catch (Exception ex) { status.Text = "Could not save loadouts: " + ex.Message; }
        }

        async Task OfferUnfinished()
        {
            var left = PatchParking.Unfinished(patches);
            if (left.Count == 0) return;
            var text = "The last Patch Manager run did not finish (it was stopped, or the PC turned off). These moves did not happen yet:\r\n\r\n" +
                string.Join("\r\n", left.Select(m => "  " + m.Describe())) +
                "\r\n\r\nEvery patch folder is still complete; it just sits in Patches or PatchesOFF.\r\nFinish these moves now?";
            if (MessageBox.Show(this, text, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                await ApplyTicks(left);
        }

        void StopNow()
        {
            if (work == null) return;
            if (MessageBox.Show(this,
                    "Stop now?\r\n\r\nWarning: your loadout will be split. Some patches will already be moved and the rest will not, " +
                    "so Patches and PatchesOFF will not match your ticks until you press Apply changes again.\r\n\r\n" +
                    "The folder being moved right now finishes first. Each patch moves as one whole folder, so no single patch is ever left half-moved.",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
            {
                work.Cancel();
                stop.Enabled = false;
                status.Text = "Stopping after the current folder…";
            }
        }

        async Task ApplyTicks(List<PatchMove> resume)
        {
            if (work != null) return;
            List<PatchMove> moves;
            try { moves = resume ?? PatchParking.Plan(patches, Ticked()); }
            catch (Exception ex) { status.Text = ex.Message; return; }
            if (moves.Count == 0) { status.Text = "Nothing to change: Patches already matches your ticks."; return; }
            if (resume == null && MessageBox.Show(this, "Patch Manager will make these moves:\r\n\r\n" +
                    string.Join("\r\n", moves.Select(m => "  " + m.Describe())) +
                    "\r\n\r\nWhole folders only. Nothing is deleted. Continue?", Text, MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

            using (var operation = new CancellationTokenSource())
            {
                work = operation;
                apply.Enabled = close.Enabled = useLoadout.Enabled = saveLoadout.Enabled = deleteLoadout.Enabled = false;
                stop.Enabled = true; bar.Value = 0; percent.Text = "0%";
                var report = new Progress<Tuple<int, int, string>>(p => {
                    int pc = p.Item2 == 0 ? 100 : (int)(p.Item1 * 100L / p.Item2);
                    bar.Value = Math.Max(0, Math.Min(100, pc)); percent.Text = pc + "%";
                    status.Text = "Folder " + Math.Min(p.Item1 + 1, p.Item2) + " of " + p.Item2 + ": " + p.Item3;
                });
                int done = 0;
                try
                {
                    var token = operation.Token;
                    done = await Task.Run(() => PatchParking.Apply(patches, moves, token,
                        (d, total, what) => ((IProgress<Tuple<int, int, string>>)report).Report(Tuple.Create(d, total, what))));
                    status.Text = done == moves.Count ? "Done. " + done + " folders moved. Start Epsilon as usual." :
                        "Stopped. " + done + " of " + moves.Count + " folders moved. Press Apply changes to finish.";
                }
                catch (Exception ex)
                {
                    status.Text = "Stopped safely: " + ex.Message;
                    MessageBox.Show(this, ex.Message + "\r\n\r\nNo folder was half-moved. The patch shown above stayed where it was.",
                        Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                finally
                {
                    work = null;
                    stop.Enabled = false;
                    apply.Enabled = close.Enabled = useLoadout.Enabled = saveLoadout.Enabled = deleteLoadout.Enabled = true;
                    var keepStatus = status.Text;
                    Reload(); status.Text = keepStatus;
                }
            }
        }
    }
}
