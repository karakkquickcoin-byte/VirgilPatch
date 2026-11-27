using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace VirgilPatch
{
    sealed class EpsilonBackupWindow : Form
    {
        readonly Button backup = new LauncherButton { Text = "Create backup", Width = 130, Height = 34 };
        readonly Button repair = new LauncherButton { Text = "Repair from backup", Width = 150, Height = 34 };
        readonly Button verify = new LauncherButton { Text = "Verify Backup", Width = 120, Height = 34 };
        readonly Button close = new LauncherButton { Text = "Close", Width = 95, Height = 34 };
        readonly Label status = new Label { Dock = DockStyle.Fill, AutoEllipsis = true, UseMnemonic = false };
        readonly ProgressBar bar = new ProgressBar { Dock = DockStyle.Fill };
        CancellationTokenSource work;

        public EpsilonBackupWindow()
        {
            Text = "Epsilon Backup";
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            AutoScaleMode = AutoScaleMode.Font;
            Font = new Font("Segoe UI", 10f);
            ClientSize = new Size(570, 222);
            BackColor = LauncherPalette.Panel;
            ForeColor = LauncherPalette.Text;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(16) };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 62));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 43));
            layout.Controls.Add(new Label {
                Text = "Keep a spare copy of a working Epsilon installation. Close Epsilon and WoW first. " +
                       "Choose a separate drive for protection if the installation drive fails.",
                Dock = DockStyle.Fill
            }, 0, 0);
            layout.Controls.Add(status, 0, 1);
            layout.Controls.Add(bar, 0, 2);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(0, 4, 0, 0) };
            actions.Controls.AddRange(new Control[] { backup, repair, verify, close });
            layout.Controls.Add(actions, 0, 3);
            Controls.Add(layout);
            status.Text = "Choose Create backup or Repair from backup.";

            backup.Click += async delegate { await Run(Backup, "Preparing backup…", true); };
            repair.Click += async delegate { await Run(Repair, "Preparing repair…", true); };
            verify.Click += async delegate { await Run(VerifyBackup, "Reading backup records…", false); };
            close.Click += delegate { if (work == null) Close(); else work.Cancel(); };
            FormClosing += delegate(object sender, FormClosingEventArgs e) {
                if (work != null) { e.Cancel = true; work.Cancel(); }
            };
        }

        string ChooseFolder(string description, bool allowNew = false)
        {
            using (var folder = new FolderBrowserDialog { Description = description, ShowNewFolderButton = allowNew })
                return folder.ShowDialog(this) == DialogResult.OK ? folder.SelectedPath : null;
        }

        bool Ask(string title, string message)
        {
            return MessageBox.Show(this, message, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        internal static bool IsConfirmation(string typed)
        {
            return string.Equals(typed, "CONFIRM", StringComparison.Ordinal);
        }

        bool TypeConfirmation(string action, string target)
        {
            using (var dialog = new Form {
                Text = "Confirm " + action, StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false,
                MinimizeBox = false, MaximizeBox = false, FormBorderStyle = FormBorderStyle.FixedDialog,
                AutoScaleMode = AutoScaleMode.Font, Font = Font, ClientSize = new Size(535, 157)
            })
            {
                var label = new Label { Text = "Type CONFIRM in capitals to " + action + ".\r\n\r\n" + target, UseMnemonic = false };
                label.SetBounds(14, 12, 506, 64);
                var input = new TextBox { AccessibleName = "Type CONFIRM in capitals", MaxLength = 30 };
                input.SetBounds(14, 79, 506, 24);
                var proceed = new Button { Text = "Confirm", DialogResult = DialogResult.OK, Enabled = false };
                proceed.SetBounds(340, 114, 85, 29);
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
                cancel.SetBounds(435, 114, 85, 29);
                input.TextChanged += delegate { proceed.Enabled = IsConfirmation(input.Text); };
                dialog.Controls.AddRange(new Control[] { label, input, proceed, cancel });
                dialog.AcceptButton = proceed;
                dialog.CancelButton = cancel;
                dialog.ActiveControl = input;
                return dialog.ShowDialog(this) == DialogResult.OK && IsConfirmation(input.Text);
            }
        }

        Action<long> Progress(string label, long total)
        {
            int previous = -1;
            var observer = new Progress<int>(percent => {
                if (work == null || IsDisposed) return;
                bar.Value = percent;
                status.Text = label + " (" + percent + "%)";
            });
            bar.Style = ProgressBarStyle.Continuous;
            bar.Value = 0;
            status.Text = label;
            return bytes => {
                int percent = total <= 0 ? 0 : Math.Min(100, (int)(bytes * 100d / total));
                if (percent != previous)
                {
                    ((IProgress<int>)observer).Report(percent);
                    previous = percent;
                }
            };
        }

        async Task Run(Func<CancellationToken, Task<string>> action, string preparing, bool needsClosedGame)
        {
            if (work != null) return;
            using (var operation = new CancellationTokenSource())
            {
                work = operation;
                backup.Enabled = repair.Enabled = verify.Enabled = false;
                close.Text = "Cancel";
                bar.Style = ProgressBarStyle.Marquee;
                status.Text = preparing;
                try
                {
                    if (needsClosedGame) await Task.Run(() => EpsilonBackup.CheckGameClosed(), work.Token);
                    status.Text = await action(work.Token);
                }
                catch (OperationCanceledException) { status.Text = "Cancelled."; }
                catch (Exception ex)
                {
                    status.Text = "Operation stopped. Review the details and try again.";
                    MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                finally
                {
                    bar.Style = ProgressBarStyle.Continuous;
                    bar.Value = 0;
                    backup.Enabled = repair.Enabled = verify.Enabled = true;
                    close.Text = "Close";
                    work = null;
                }
            }
        }

        async Task<string> Backup(CancellationToken cancel)
        {
            string selected = ChooseFolder("Select the main Epsilon folder containing Epsilon.exe.");
            if (selected == null) return "Backup cancelled.";
            string source = EpsilonBackup.Installation(selected, false);
            selected = ChooseFolder("Select where to store the spare. Virgil creates a new backup folder here.", true);
            if (selected == null) return "Backup cancelled.";
            string destination = EpsilonBackup.BackupDestination(source, selected);
            status.Text = "Calculating the size of the Epsilon installation…";
            var snapshot = await Task.Run(() => EpsilonBackup.Scan(source, cancel), cancel);
            long bytes = snapshot.Bytes;
            ulong available = EpsilonBackup.Available(destination);
            string summary = "Installation\r\n" + source + "\r\n\r\nBackup location\r\n" + destination +
                "\r\n\r\nSize to copy    " + EpsilonBackup.DisplaySize(bytes) + " across " + snapshot.Files.Count.ToString("N0") + " files" +
                "\r\nFree space    " + EpsilonBackup.DisplaySize((long)Math.Min(available, (ulong)long.MaxValue));
            try { EpsilonBackup.RequireSpace(destination, bytes, snapshot.Files.Count + snapshot.Directories.Count); }
            catch (IOException ex) { throw new IOException(summary + "\r\n\r\n" + ex.Message, ex); }
            if (!Ask("Backup space check (1 of 2)", summary + "\r\n\r\nDo you have enough space and want to continue?") ||
                !Ask("Confirm backup (2 of 2)", summary + "\r\n\r\nAre you sure you want to create this backup?") ||
                !TypeConfirmation("create the backup", destination))
                return "Backup cancelled.";
            var progress = Progress("Copying and verifying backup", bytes);
            string completed = await Task.Run(() => EpsilonBackup.Create(snapshot, destination, cancel, progress), cancel);
            MessageBox.Show(this, "Verified backup saved at\r\n\r\n" + completed, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return "Backup complete.";
        }

        async Task<string> VerifyBackup(CancellationToken cancel)
        {
            string folder = ChooseFolder("Select the dated Epsilon Backup folder you want to verify.");
            if (folder == null) return "Verification cancelled.";
            var snapshot = await Task.Run(() => EpsilonBackup.ReadBackup(folder, cancel), cancel);
            var progress = Progress("Reading and verifying the spare copy", snapshot.Bytes);
            var result = await Task.Run(() => EpsilonBackup.Verify(snapshot, cancel, progress), cancel);
            string summary = result.CheckedFiles.ToString("N0") + " files and " +
                result.CheckedDirectories.ToString("N0") + " folders checked.";
            if (result.Problems == 0)
            {
                MessageBox.Show(this, "Backup verified.\r\n\r\n" + summary + "\r\nAll files match the recorded SHA-256 checksums.",
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return "Backup verified.";
            }

            ShowVerificationProblems(result, summary);
            return "Backup verification found " + result.Problems.ToString("N0") + " problems.";
        }

        void ShowVerificationProblems(EpsilonBackupVerification result, string summary)
        {
            using (var dialog = new Form {
                Text = "Backup verification found problems", StartPosition = FormStartPosition.CenterParent,
                ShowInTaskbar = false, MinimizeBox = false, MaximizeBox = false,
                AutoScaleMode = AutoScaleMode.Font, Font = Font, MinimumSize = new Size(520, 270),
                ClientSize = new Size(635, 380)
            })
            {
                var label = new Label { Dock = DockStyle.Top, Height = 56, Padding = new Padding(10),
                    Text = summary + " " + result.Problems.ToString("N0") + " problems found." +
                        "\r\nKeep a fresh backup of a working installation before relying on this copy." };
                var details = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
                    ScrollBars = ScrollBars.Both, WordWrap = false, AccessibleName = "Backup verification problems",
                    Text = string.Join("\r\n", result.Details) + (result.Details.Count < result.Problems ?
                        "\r\n\r\nShowing the first " + result.Details.Count + " problems." : "") };
                var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft,
                    Height = 46, Padding = new Padding(8) };
                var done = new Button { Text = "Close", DialogResult = DialogResult.OK };
                bottom.Controls.Add(done);
                dialog.Controls.AddRange(new Control[] { details, bottom, label });
                dialog.AcceptButton = dialog.CancelButton = done;
                dialog.ShowDialog(this);
            }
        }


        async Task<string> Repair(CancellationToken cancel)
        {
            string source = ChooseFolder("Select the dated Epsilon Backup folder created by Virgil.");
            if (source == null) return "Repair cancelled.";
            string target = ChooseFolder("Select the damaged Epsilon installation, or create an empty folder to restore a full copy.", true);
            if (target == null) return "Repair cancelled.";
            status.Text = "Checking installation files against the backup. This can take a while…";
            var plan = await Task.Run(() => EpsilonBackup.ScanRepair(source, target, cancel, null), cancel);
            if (plan.Files.Count == 0 && plan.MissingDirectories.Count == 0)
                return "All files and folders present in this backup match the selected installation.";
            bool includeModified;
            if (!ReviewRepair(plan, source, out includeModified)) return "Repair cancelled.";
            var files = plan.Files.Where(file => includeModified || !file.ModifiedSinceBackup).ToList();
            if (files.Count == 0 && plan.MissingDirectories.Count == 0) return "Files changed since the backup were kept.";
            long bytes = files.Sum(file => file.Backup.Length);
            EpsilonBackup.RequireSpace(Path.GetDirectoryName(plan.Target), bytes, files.Count + plan.MissingDirectories.Count);
            if (!TypeConfirmation("repair this installation", plan.Target)) return "Repair cancelled.";
            var progress = Progress("Copying and verifying files for repair", bytes);
            var applying = new Progress<bool>(_ => {
                status.Text = "Restoring verified files and keeping replaced originals…";
                bar.Style = ProgressBarStyle.Marquee;
            });
            string recovery = await Task.Run(() => EpsilonBackup.Repair(plan, includeModified, cancel, progress,
                applying: () => ((IProgress<bool>)applying).Report(true)), cancel);
            string details = files.Count.ToString("N0") + " files restored.\r\n\r\nRepair folder for replaced originals\r\n" + recovery;
            int skipped = plan.Files.Count - files.Count;
            if (skipped != 0) details += "\r\n\r\n" + skipped.ToString("N0") + " files changed since the backup were kept.";
            MessageBox.Show(this, details, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return "Repair complete.";
        }

        bool ReviewRepair(EpsilonRepairPlan plan, string source, out bool includeModified)
        {
            int modified = plan.Files.Count(file => file.ModifiedSinceBackup);
            int missing = plan.Files.Count(file => file.Current == null);
            int corrupted = plan.Files.Count - modified - missing;
            long defaultBytes = plan.Files.Where(file => !file.ModifiedSinceBackup).Sum(file => file.Backup.Length);
            long allBytes = plan.Files.Sum(file => file.Backup.Length);
            using (var dialog = new Form {
                Text = "Review Epsilon repair", StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false,
                MinimizeBox = false, MaximizeBox = false, FormBorderStyle = FormBorderStyle.FixedDialog,
                AutoScaleMode = AutoScaleMode.Font, Font = Font, ClientSize = new Size(640, 410)
            })
            {
                var paths = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                    Text = "Backup\r\n" + source + "\r\n\r\nInstallation\r\n" + plan.Target };
                paths.SetBounds(14, 14, 612, 112);
                var explanation = new Label { Text = missing + " missing files, " + corrupted + " mismatches with unchanged timestamps, " +
                    plan.MissingDirectories.Count + " missing folders.\r\n" + modified + " other mismatches have different timestamps and may be newer files or edits. " +
                    "Replaced originals are kept beside the installation." };
                explanation.SetBounds(14, 135, 612, 57);
                var listed = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, WordWrap = false,
                    Text = string.Join("\r\n", plan.Files.OrderByDescending(file => file.ModifiedSinceBackup).Take(100).Select(file =>
                        (file.ModifiedSinceBackup ? "Changed: " : file.Current == null ? "Missing: " : "Mismatch: ") + file.Backup.Name)) +
                        (plan.Files.Count > 100 ? "\r\n… Preview limited to 100 files." : "") };
                listed.SetBounds(14, 198, 612, 117);
                var changed = new CheckBox { Text = "Also restore files with different timestamps", Enabled = modified != 0 };
                changed.SetBounds(14, 323, 612, 24);
                var size = new Label { Text = "Data to copy    " + EpsilonBackup.DisplaySize(defaultBytes) };
                size.SetBounds(14, 365, 345, 28);
                changed.CheckedChanged += delegate { size.Text = "Data to copy    " + EpsilonBackup.DisplaySize(changed.Checked ? allBytes : defaultBytes); };
                var proceed = new Button { Text = "Continue", DialogResult = DialogResult.OK };
                proceed.SetBounds(438, 362, 88, 30);
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
                cancel.SetBounds(538, 362, 88, 30);
                dialog.Controls.AddRange(new Control[] { paths, explanation, listed, changed, size, proceed, cancel });
                dialog.CancelButton = cancel;
                dialog.ActiveControl = cancel;
                bool accepted = dialog.ShowDialog(this) == DialogResult.OK;
                includeModified = changed.Checked;
                return accepted;
            }
        }
    }
}
