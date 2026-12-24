using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace VirgilPatch
{
    // Artwork is embedded in the program so an EXE-only automatic upgrade is complete.
    // The window is laid out on a fixed 1000 x 650 design grid. Dragging an edge or corner resizes it with the aspect
    // ratio locked; every control and font is scaled from its design bounds (DPI included).
    partial class LauncherWindow : Form
    {
        public const int DesignW = 1000, DesignH = 650;
        readonly Image landscape;
        readonly List<KeyValuePair<Control, Rectangle>> design = new List<KeyValuePair<Control, Rectangle>>();
        readonly Dictionary<Control, Font> designFonts = new Dictionary<Control, Font>();
        readonly Dictionary<string, Font> scaledFonts = new Dictionary<string, Font>();
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

        public LauncherWindow()
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("VirgilPatch.LauncherBackground"))
            {
                if (stream == null) throw new InvalidOperationException("The launcher background is missing from this build.");
                using (var original = Image.FromStream(stream)) landscape = new Bitmap(original);
            }
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            FormBorderStyle = FormBorderStyle.None;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Color.FromArgb(21, 17, 14);
            ForeColor = Color.FromArgb(232, 224, 207);
            Font = new Font("Segoe UI", 10f);
            KeyPreview = true;
        }

        float Dpi { get { return DeviceDpi / 96f; } }
        public float LayoutScale { get { return ClientSize.Width / (float)DesignW; } }

        // Call once after the controls are placed in design units: records them, then sizes the window for the DPI.
        protected void CaptureLayout()
        {
            design.Clear(); designFonts.Clear();
            foreach (Control c in Controls)
            {
                c.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                design.Add(new KeyValuePair<Control, Rectangle>(c, c.Bounds));
                designFonts[c] = c.Font;
            }
            var screen = Screen.FromPoint(Cursor.Position).WorkingArea;
            float fit = Math.Min(1f, Math.Min(screen.Width / (DesignW * Dpi), screen.Height / (DesignH * Dpi)));
            MinimumSize = new Size((int)(700 * Dpi * Math.Min(1f, fit / 0.7f)), (int)(455 * Dpi * Math.Min(1f, fit / 0.7f)));
            ClientSize = new Size((int)Math.Round(DesignW * Dpi * fit), (int)Math.Round(DesignH * Dpi * fit));
            ApplyLayout();
        }

        void ApplyLayout()
        {
            if (design.Count == 0) return;
            float s = LayoutScale, fs = s / Dpi;
            SuspendLayout();
            foreach (var item in design)
            {
                var r = item.Value;
                item.Key.SetBounds((int)Math.Round(r.X * s), (int)Math.Round(r.Y * s), Math.Max(1, (int)Math.Round(r.Width * s)), Math.Max(1, (int)Math.Round(r.Height * s)));
                Font f;
                if (designFonts.TryGetValue(item.Key, out f)) item.Key.Font = Scaled(f, fs);
            }
            ResumeLayout(false);
            Invalidate(true);
        }

        Font Scaled(Font f, float fs)
        {
            float size = (float)Math.Round(f.SizeInPoints * fs * 4f) / 4f;
            if (Math.Abs(size - f.SizeInPoints) < .01f) return f;
            var key = f.FontFamily.Name + "|" + size.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + (int)f.Style;
            Font cached;
            if (!scaledFonts.TryGetValue(key, out cached)) scaledFonts[key] = cached = new Font(f.FontFamily, size, f.Style);
            return cached;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState != FormWindowState.Minimized) ApplyLayout();
            SyncVideoPlayback();
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_NCHITTEST = 0x84, WM_SIZING = 0x214;
            if (m.Msg == WM_NCHITTEST && WindowState == FormWindowState.Normal)
            {
                base.WndProc(ref m);
                var p = PointToClient(new Point(unchecked((short)(long)m.LParam), unchecked((short)((long)m.LParam >> 16))));
                int grip = Math.Max(6, (int)(8 * Dpi));
                bool left = p.X < grip, right = p.X >= ClientSize.Width - grip, top = p.Y < grip, bottom = p.Y >= ClientSize.Height - grip;
                if (right && bottom || p.X >= ClientSize.Width - grip * 3 && p.Y >= ClientSize.Height - grip * 3) m.Result = (IntPtr)17;
                else if (left && bottom) m.Result = (IntPtr)16;
                else if (right && top) m.Result = (IntPtr)14;
                else if (left && top) m.Result = (IntPtr)13;
                else if (bottom) m.Result = (IntPtr)15;
                else if (top) m.Result = (IntPtr)12;
                else if (right) m.Result = (IntPtr)11;
                else if (left) m.Result = (IntPtr)10;
                return;
            }
            if (m.Msg == WM_SIZING)
            {
                // Keep the 1000:650 artwork ratio while dragging any edge or corner.
                var r = (RECT)Marshal.PtrToStructure(m.LParam, typeof(RECT));
                int edge = m.WParam.ToInt32();
                int w = Math.Max(MinimumSize.Width, r.Right - r.Left), h = Math.Max(MinimumSize.Height, r.Bottom - r.Top);
                if (edge == 3 || edge == 6) w = (int)Math.Round(h * DesignW / (float)DesignH);
                else h = (int)Math.Round(w * DesignH / (float)DesignW);
                if (edge == 1 || edge == 4 || edge == 7) r.Left = r.Right - w; else r.Right = r.Left + w;
                if (edge == 3 || edge == 4 || edge == 5) r.Top = r.Bottom - h; else r.Bottom = r.Top + h;
                Marshal.StructureToPtr(r, m.LParam, false);
                m.Result = (IntPtr)1;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            var g = e.Graphics;
            // Draw in the same logical coordinates as the DPI-scaled child controls.
            float sx = ClientSize.Width / 1000f, sy = ClientSize.Height / 650f;
            g.ScaleTransform(sx, sy);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            DrawBackgroundMedia(g);
            using (var shade = new LinearGradientBrush(new Rectangle(0, 0, 1000, 650), Color.FromArgb(205, 10, 9, 8), Color.FromArgb(35, 10, 9, 8), 0f))
                g.FillRectangle(shade, 0, 0, 1000, 650);
            using (var shade = new LinearGradientBrush(new Rectangle(0, 0, 1000, 650), Color.FromArgb(20, 10, 9, 8), Color.FromArgb(180, 10, 9, 8), 90f))
                g.FillRectangle(shade, 0, 0, 1000, 650);
            using (var fill = new SolidBrush(Color.FromArgb(204, 15, 14, 12))) g.FillRectangle(fill, 48, 206, 420, 226);
            using (var border = new Pen(Color.FromArgb(105, 167, 130, 75))) g.DrawRectangle(border, 48, 206, 420, 226);
            using (var fill = new SolidBrush(Color.FromArgb(238, 17, 16, 14))) g.FillRectangle(fill, 0, 466, 1000, 184);
            using (var line = new Pen(Color.FromArgb(112, 156, 114, 59))) g.DrawLine(line, 48, 466, 952, 466);
            using (var line = new Pen(Color.FromArgb(100, 173, 130, 65))) g.DrawRectangle(line, 0, 0, 999, 649);
            using (var grip = new Pen(Color.FromArgb(130, 173, 130, 65)))          // resize grip, bottom-right corner
                for (int i = 0; i < 3; i++) g.DrawLine(grip, 996 - i * 5, 646, 996, 646 - i * 5);
            g.ResetTransform();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && e.Y < 190 * ClientSize.Height / 650f) DragWindow();
        }
        protected void DragWindow() { ReleaseCapture(); SendMessage(Handle, 0xA1, new IntPtr(2), IntPtr.Zero); }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { DisposeBackgroundVideo(); landscape.Dispose(); }
            base.Dispose(disposing);
        }
    }

    class LauncherButton : Button
    {
        public bool Primary;
        bool hover, down;
        public LauncherButton()
        {
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            var top = Primary ? Color.FromArgb(157, 100, 37) : Color.FromArgb(42, 36, 27);
            var bottom = Primary ? Color.FromArgb(94, 51, 21) : Color.FromArgb(27, 24, 20);
            if (!Enabled) { top = Color.FromArgb(57, 47, 34); bottom = Color.FromArgb(39, 32, 25); }
            else if (hover || down) { top = ControlPaint.Light(top, down ? .1f : .25f); bottom = ControlPaint.Light(bottom, .1f); }
            using (var brush = new LinearGradientBrush(rect, top, bottom, 90f)) e.Graphics.FillRectangle(brush, rect);
            using (var border = new Pen(Enabled ? Color.FromArgb(161, 119, 61) : Color.FromArgb(77, 66, 47))) e.Graphics.DrawRectangle(border, rect);
            TextRenderer.DrawText(e.Graphics, Text, Font, rect, Enabled ? Color.FromArgb(251, 221, 162) : Color.FromArgb(133, 118, 94),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            if (Focused && ShowFocusCues) { rect.Inflate(-4, -4); ControlPaint.DrawFocusRectangle(e.Graphics, rect); }
        }
    }

    class LauncherProgress : Control
    {
        int value;
        public int Value { get { return value; } set { this.value = Math.Max(0, Math.Min(1000, value)); Invalidate(); } }
        public LauncherProgress() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Color.FromArgb(53, 44, 31));
            if (value > 0) using (var fill = new SolidBrush(Color.FromArgb(221, 167, 79))) e.Graphics.FillRectangle(fill, 0, 0, Width * value / 1000, Height);
        }
    }

    partial class MainForm
    {
        readonly Button details = new Button();
        readonly Button sound = new Button();
        LauncherAmbience ambience;
        bool isBusy;

        void StartAmbience()
        {
            try
            {
                ambience = new LauncherAmbience(Say, delegate(bool ready) {
                    if (IsDisposed || Disposing) return;
                    sound.Enabled = ready;
                    if (!ready) sound.Text = "Sound unavailable";
                });
                ambience.Start(Config.StartAmbienceMuted);
                sound.Text = ambience.Muted ? "Sound off" : "Sound on (40%)";
            }
            catch (Exception ex)
            {
                if (ambience != null) { ambience.Dispose(); ambience = null; }
                sound.Enabled = false; sound.Text = "Sound unavailable";
                Say("Ambience unavailable: " + ex.Message + " Patch updates can continue.");
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && ambience != null) { ambience.Dispose(); ambience = null; }
            base.Dispose(disposing);
        }

        Label Caption(string text, int x, int y, int w, int h, Font font, Color color)
        {
            var label = new Label { Text = text, BackColor = Color.Transparent, ForeColor = color, Font = font, AutoSize = false, UseMnemonic = false };
            label.SetBounds(x, y, w, h);
            Controls.Add(label);
            return label;
        }

        void BuildLauncher()
        {
            Text = "Chronicles of Lordaeron";
            ClientSize = new Size(1000, 650);
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            var gold = Color.FromArgb(220, 180, 112);
            var muted = Color.FromArgb(171, 164, 149);
            var small = new Font("Segoe UI", 9f);
            var normal = new Font("Segoe UI", 10f);
            var heading = Caption("CHRONICLES", 45, 68, 700, 50, new Font("Georgia", 31f), Color.FromArgb(248, 224, 177));
            var title = Caption("OF LORDAERON", 47, 119, 700, 42, new Font("Georgia", 23f), gold);
            var kicker = Caption("P A T C H   L A U N C H E R", 50, 44, 400, 20, small, gold);
            foreach (var label in new[] { heading, title, kicker }) label.MouseDown += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) DragWindow(); };
            Caption("Before you begin", 72, 226, 370, 28, new Font("Georgia", 16f), Color.FromArgb(237, 207, 156));
            Caption("01", 73, 275, 35, 24, normal, gold);
            Caption("Select your Epsilon Patches folder.", 115, 275, 330, 24, normal, ForeColor);
            Caption("02", 73, 316, 35, 24, normal, gold);
            Caption("Close World of Warcraft before updating.", 115, 316, 333, 24, normal, ForeColor);
            Caption("03", 73, 357, 35, 24, normal, gold);
            Caption("Click Update, then choose the patches you want.", 115, 357, 330, 24, normal, ForeColor);
            Caption("Patch files change only after you confirm Update.", 73, 400, 375, 20, small, muted);

            Caption("PATCHES FOLDER", 48, 485, 260, 23, small, gold);
            dirBox.BorderStyle = BorderStyle.FixedSingle;
            dirBox.BackColor = Color.FromArgb(28, 26, 22);
            dirBox.ForeColor = Color.FromArgb(224, 216, 200);
            dirBox.Font = normal;
            dirBox.SetBounds(48, 515, 680, 29);
            dirBox.AccessibleName = "Selected Epsilon Patches folder";
            dirBox.TabIndex = 0;
            browse.Text = "Select folder";
            browse.Font = normal;
            browse.SetBounds(750, 507, 202, 40);
            browse.TabIndex = 1;
            status.BackColor = Color.Transparent;
            status.ForeColor = Color.FromArgb(223, 211, 187);
            status.Font = normal;
            status.SetBounds(48, 565, 680, 37);
            updateBtn.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
            updateBtn.SetBounds(750, 565, 202, 48);
            updateBtn.TabIndex = 2;
            updateBtn.AccessibleName = "Update patches";
            bar.SetBounds(48, 625, 904, 4);
            Caption("Chronicles of Lordaeron  /  " + SelfUpdate.CurrentVersion.ToString(3), 48, 634, 650, 16, new Font("Segoe UI", 8f), Color.FromArgb(130, 122, 107));
            details.Text = "Details";
            details.FlatStyle = FlatStyle.Flat;
            details.FlatAppearance.BorderSize = 0;
            details.BackColor = Color.FromArgb(17, 16, 14);
            details.ForeColor = muted;
            details.Font = small;
            details.Cursor = Cursors.Hand;
            details.SetBounds(648, 478, 80, 28);
            details.TabIndex = 3;
            log.Visible = false;
            log.BorderStyle = BorderStyle.FixedSingle;
            log.BackColor = Color.FromArgb(21, 20, 17);
            log.ForeColor = Color.FromArgb(211, 201, 178);
            log.SetBounds(48, 206, 904, 226);
            log.TabIndex = 4;
            details.Click += delegate { log.Visible = !log.Visible; details.Text = log.Visible ? "Hide details" : "Details"; if (log.Visible) log.BringToFront(); };
            Controls.AddRange(new Control[] { dirBox, browse, status, updateBtn, bar, details, log });
            sound.FlatStyle = FlatStyle.Flat;
            sound.FlatAppearance.BorderSize = 0;
            sound.BackColor = Color.FromArgb(17, 16, 14);
            sound.ForeColor = muted;
            sound.Font = new Font("Segoe UI", 8f);
            sound.Text = "Sound on (40%)";
            sound.AccessibleName = "Mute or unmute launcher ambience at 40 percent";
            sound.Cursor = Cursors.Hand;
            sound.TabIndex = 5;
            sound.SetBounds(812, 630, 140, 20);
            sound.Click += delegate {
                if (ambience == null) return;
                ambience.Muted = !ambience.Muted;
                sound.Text = ambience.Muted ? "Sound off" : "Sound on (40%)";
            };
            Controls.Add(sound);
            var minimize = new Button { Text = "\u2013", AccessibleName = "Minimize", TabStop = false };
            var close = new Button { Text = "\u00d7", AccessibleName = "Close", TabStop = false };
            foreach (var button in new[] { minimize, close })
            {
                button.FlatStyle = FlatStyle.Flat;
                button.FlatAppearance.BorderSize = 0;
                button.BackColor = Color.FromArgb(24, 21, 18);
                button.ForeColor = Color.FromArgb(220, 208, 186);
                button.Font = new Font("Segoe UI", 14f);
                Controls.Add(button);
            }
            minimize.SetBounds(912, 8, 36, 32); close.SetBounds(952, 8, 36, 32);
            minimize.Click += delegate { WindowState = FormWindowState.Minimized; };
            close.Click += delegate { Close(); };

            phasePlaque.SetBounds(752, 56, 200, 74);
            phasePlaque.TabIndex = 6;
            linksBtn.Text = "Guides && Links";
            linksBtn.Font = normal;
            linksBtn.AccessibleName = "Open Chronicles guides and links";
            linksBtn.SetBounds(752, 142, 200, 40);
            linksBtn.TabIndex = 7;
            linksBtn.Click += delegate { ShowLinks(); };
            patchManagerBtn.SetBounds(752, 446, 200, 40);
            patchManagerBtn.Click += delegate { OpenPatchManager(); };
            Controls.Add(patchManagerBtn);
            voiceManagerBtn.SetBounds(752, 398, 200, 40);
            voiceManagerBtn.Click += delegate { OpenVoiceManager(); };
            Controls.Add(voiceManagerBtn);
            Shown += delegate { VoiceHint(); };
            Controls.Add(phasePlaque);
            Controls.Add(linksBtn);
            AcceptButton = updateBtn;
            transferText.SetBounds(48, 604, 594, 19);
            transferText.Font = new Font("Segoe UI", 8.5f);
            transferText.Text = "Ready 0% | Choose patches with Update | ETA --";
            cancelWork.SetBounds(650, 601, 78, 22);
            cancelWork.Font = new Font("Segoe UI", 8f);
            cancelWork.Click += delegate { if (cts != null) { cts.Cancel(); cancelWork.Enabled = false; status.Text = "Cancelling safely; completed files will be kept."; } };
            changesButton.SetBounds(752, 190, 200, 32);
            changesButton.Enabled = false;
            changesButton.Click += delegate { if (lastPlan != null) PatchDialogs.Review(this, lastPlan, false); };
            copyDiagnostics.SetBounds(460, 478, 180, 28);
            copyDiagnostics.Font = small;
            copyDiagnostics.Click += delegate { CopyDiagnostics(); };
            Controls.AddRange(new Control[] { transferText, cancelWork, changesButton, copyDiagnostics });
            var gear = new LauncherButton {Text="\u2699",AccessibleName="Open updater changelog",Font=new Font("Segoe UI Symbol",12f)};
            gear.SetBounds(8,628,32,22);gear.Click+=delegate{PatchDialogs.Changelog(this);};Controls.Add(gear);
            BuildManualInstall(normal, small, gold, muted);
            CaptureLayout();
        }

        readonly PhasePlaque phasePlaque = new PhasePlaque();
        readonly Button linksBtn = new LauncherButton();
        readonly Button patchManagerBtn = new LauncherButton { Text = "Patch Manager", AccessibleName = "Patch Manager: choose which patches Epsilon loads" };

        void OpenPatchManager()
        {
            if (cts != null)
            {
                MessageBox.Show(this, "Wait for the current updater operation to finish before opening Patch Manager.",
                    "Patch Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            PatchManagerWindow.Open(this, state.patches_dir);
            status.Text = "Patch Manager closed. Parked patches are skipped by Update until you turn them back on.";
        }
        LinksWindow links;

        internal bool CanOpenEpsilonBackup()
        {
            if (cts == null) return true;
            MessageBox.Show(this, "Wait for the current updater operation to finish before opening Backup.",
                "Epsilon Backup", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }

        void ShowLinks()
        {
            if (links != null && !links.IsDisposed) { links.Activate(); return; }
            links = new LinksWindow();
            links.FormClosed += delegate { links.Dispose(); links = null; };
            links.StartPosition = FormStartPosition.Manual;
            var area = Screen.FromControl(this).WorkingArea;
            links.Location = new Point(Math.Max(area.Left, Math.Min(area.Right - links.Width, Left + (Width - links.Width) / 2)),
                                       Math.Max(area.Top, Math.Min(area.Bottom - links.Height, Top + (Height - links.Height) / 2)));
            links.Show(this);
        }

        void Post(Action action)
        {
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            try { BeginInvoke(new Action(delegate { if (!IsDisposed && !Disposing) action(); })); }
            catch (InvalidOperationException) { if (!IsDisposed && !Disposing) throw; }
        }
    }
}

namespace VirgilPatch
{
    using System.Diagnostics;
    using System.IO;
    using System.IO.Compression;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    // MANUAL INSTALL (1.5.15): for players whose in-place Update keeps failing. Downloads every file of the chosen
    // patches (each verified against its manifest Git blob SHA-1, exactly like Update), and saves them as one ZIP
    // whose top-level folders are the Patches\<folder> names Update uses. Nothing in the game folder is touched.
    partial class MainForm
    {
        readonly Button manualBtn = new LauncherButton { Text = "Download entire patch", AccessibleName = "Download entire patch as a ZIP for manual install" };

        void BuildManualInstall(Font normal, Font small, Color gold, Color muted)
        {
            Caption("MANUAL INSTALL", 752, 238, 200, 20, small, gold);
            manualBtn.Font = normal;
            manualBtn.SetBounds(752, 260, 200, 40);
            manualBtn.TabIndex = 8;
            manualBtn.Click += delegate { RunManualDownload(); };
            Controls.Add(manualBtn);
            Caption("Update not working? Save the whole patch as a ZIP and unpack it into Patches yourself.", 752, 304, 200, 58, small, muted);
        }

        void RunManualDownload()
        {
            if (isBusy) return;
            var mine = cts = new CancellationTokenSource();
            Busy(true);
            status.Text = "Loading the patch list for a manual download. Your game files are not touched.";
            Phase("Loading patch list");
            var updater = MakeUpdater();
            Task.Factory.StartNew(() => updater.Catalog()).ContinueWith(t => Post(delegate {
                if (t.IsFaulted || t.IsCanceled || mine.IsCancellationRequested)
                {
                    if (t.IsFaulted) Say("Error: " + t.Exception.GetBaseException().Message);
                    status.Text = "Could not load the patch list, or it was cancelled. Open Details or try again.";
                    Busy(false); EndWork(mine); return;
                }
                var catalog = t.Result;
                string[] names = catalog.Patches.Count == 0 ? null : ManualInstall.Choose(this, catalog);
                string zip = names == null || names.Length == 0 ? null : ManualInstall.AskZip(this, catalog, names);
                if (zip == null)
                {
                    Busy(false); EndWork(mine);
                    status.Text = catalog.Patches.Count == 0 ? "No patch folders are currently published." : "Manual download cancelled. Nothing was saved.";
                    return;
                }
                Phase("Downloading entire patch");
                updateBtn.Text = "Downloading...";
                status.Text = "Downloading the full patch ZIP. Please keep the launcher open.";
                var token = mine.Token;
                Task.Factory.StartNew(() => ManualInstall.Build(patchSource, catalog, names, zip, Say, Prog, token), token).ContinueWith(b => Post(delegate {
                    if (b.IsFaulted) { Say("Error: " + b.Exception.GetBaseException().Message); status.Text = "Manual download failed. Open Details, then try again."; bar.Value = 0; }
                    else if (b.IsCanceled || token.IsCancellationRequested) { Say("Manual download cancelled."); status.Text = "Manual download cancelled. The unfinished ZIP was removed."; bar.Value = 0; }
                    else
                    {
                        Phase("Complete"); bar.Value = 1000;
                        transferText.Text = "Complete 100% | ZIP ready | ETA done";
                        status.Text = "Saved: " + zip;
                        try { Process.Start("explorer.exe", "/select,\"" + zip + "\""); } catch (Exception) { }
                        MessageBox.Show(this, "The full patch ZIP is ready:\r\n" + zip + "\r\n\r\n" + ManualInstall.Instructions, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    EndWork(mine); Busy(false);
                }));
            }));
        }
    }

    static class ManualInstall
    {
        internal const string Instructions =
            "How to install:\r\n" +
            "1. Close World of Warcraft.\r\n" +
            "2. Open your Epsilon _retail_\\Patches folder.\r\n" +
            "3. Move any older copy of these patch folders out of Patches (for example to your Desktop).\r\n" +
            "4. Extract this ZIP into Patches, so each patch folder sits directly inside Patches.\r\n" +
            "5. Start the game. Later, Update will check these folders and fetch only what changes.";

        internal static string FolderName(Plan catalog, string key)
        {
            string folder;
            return catalog.InstallFolders.TryGetValue(key, out folder) && !string.IsNullOrEmpty(folder) ? folder : key;
        }

        static long Bytes(Plan catalog, string key)
        {
            return catalog.Files.Values.Where(f => string.Equals(f.Patch, key, StringComparison.OrdinalIgnoreCase)).Sum(f => f.Size);
        }

        internal static string[] Choose(IWin32Window owner, Plan catalog)
        {
            using (var form = PatchDialogs.Window("Download entire patch", 400))
            {
                var intro = new Label { Text = "Choose the patches to save as one ZIP. Every file is downloaded and checked, then you unpack the ZIP into your Patches folder yourself.",
                                        Location = new Point(24, 16), Size = new Size(682, 44), UseMnemonic = false };
                var list = new CheckedListBox { CheckOnClick = true, Location = new Point(24, 66), Size = new Size(682, 230),
                                                BackColor = Color.FromArgb(31, 29, 25), ForeColor = Color.FromArgb(230, 217, 190), BorderStyle = BorderStyle.FixedSingle };
                var total = new Label { Location = new Point(24, 306), Size = new Size(682, 24), UseMnemonic = false };
                foreach (var key in catalog.Patches)
                {
                    string version; catalog.Versions.TryGetValue(key, out version);
                    list.Items.Add(new Item { Key = key, Bytes = Bytes(catalog, key),
                        Label = FolderName(catalog, key) + (string.IsNullOrEmpty(version) ? "" : "   online " + version) }, true);
                }
                Action refresh = delegate {
                    long sum = list.CheckedItems.Cast<Item>().Sum(i => i.Bytes);
                    total.Text = "Selected: " + list.CheckedItems.Count + " patch folder(s), " + PatchDialogs.Size(sum) + " to download.";
                };
                list.ItemCheck += delegate { form.BeginInvoke(refresh); };
                refresh();
                var ok = new Button { Text = "Download to Downloads", DialogResult = DialogResult.OK, Location = new Point(400, 344), Size = new Size(200, 34) };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(610, 344), Size = new Size(96, 34) };
                form.Controls.AddRange(new Control[] { intro, list, total, ok, cancel });
                form.AcceptButton = ok; form.CancelButton = cancel;
                if (form.ShowDialog(owner) != DialogResult.OK) return null;
                return list.CheckedItems.Cast<Item>().Select(i => i.Key).ToArray();
            }
        }

        sealed class Item { public string Key, Label; public long Bytes; public override string ToString() { return Label + "   (" + PatchDialogs.Size(Bytes) + ")"; } }

        internal static string AskZip(IWin32Window owner, Plan catalog, string[] names)
        {
            long need = names.Sum(n => Bytes(catalog, n));
            long biggestFile = catalog.Files.Values.Where(f => names.Contains(f.Patch, StringComparer.OrdinalIgnoreCase)).Select(f => f.Size).DefaultIfEmpty(0).Max();
            string downloads = DownloadsFolder();
            // Default: straight into the player's Downloads folder, no dialog. Ask only if Downloads is missing or too full.
            if (Directory.Exists(downloads))
            {
                long space;
                try { space = new DriveInfo(Path.GetPathRoot(downloads)).AvailableFreeSpace; } catch (Exception) { space = long.MaxValue; }
                if (space >= need + biggestFile + 64L * 1024 * 1024)
                {
                    string stem = "Chronicles-Patches-" + DateTime.Now.ToString("yyyy-MM-dd");
                    string candidate = Path.Combine(downloads, stem + ".zip");
                    for (int n = 2; File.Exists(candidate) || File.Exists(candidate + ".partial"); n++) candidate = Path.Combine(downloads, stem + " (" + n + ").zip");
                    return candidate;
                }
                MessageBox.Show(owner, "Your Downloads folder's drive does not have enough free space (about " + PatchDialogs.Size(need + biggestFile) +
                                " needed).\r\n\r\nChoose another place to save the ZIP.", "Download entire patch", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            using (var d = new SaveFileDialog { Title = "Save the entire patch as a ZIP", Filter = "ZIP archive (*.zip)|*.zip", DefaultExt = "zip",
                                                AddExtension = true, OverwritePrompt = true,
                                                FileName = "Chronicles-Patches-" + DateTime.Now.ToString("yyyy-MM-dd") + ".zip" })
            {
                if (Directory.Exists(downloads)) d.InitialDirectory = downloads;
                while (true)
                {
                    if (d.ShowDialog(owner) != DialogResult.OK) return null;
                    string path = Path.GetFullPath(d.FileName);
                    long biggest = catalog.Files.Values.Where(f => names.Contains(f.Patch, StringComparer.OrdinalIgnoreCase)).Select(f => f.Size).DefaultIfEmpty(0).Max();
                    long free;
                    try { free = new DriveInfo(Path.GetPathRoot(path)).AvailableFreeSpace; } catch (Exception) { free = long.MaxValue; }
                    if (free >= need + biggest + 64L * 1024 * 1024) return path;
                    MessageBox.Show(owner, "That drive does not have enough free space.\r\n\r\nNeeded: about " + PatchDialogs.Size(need + biggest) +
                                    "\r\nFree: " + PatchDialogs.Size(free) + "\r\n\r\nChoose a folder on another drive.", "Download entire patch",
                                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern int SHGetKnownFolderPath([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

        // The real Downloads folder, even when the player moved it to another drive.
        internal static string DownloadsFolder()
        {
            try
            {
                IntPtr p;
                if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out p) == 0)
                    try { var s = System.Runtime.InteropServices.Marshal.PtrToStringUni(p); if (!string.IsNullOrEmpty(s)) return s; }
                    finally { System.Runtime.InteropServices.Marshal.FreeCoTaskMem(p); }
            }
            catch (Exception) { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }

        internal static void Build(ISource source, Plan catalog, string[] names, string zipPath, Action<string> log, Action<long, long> progress, CancellationToken cancel)
        {
            var chosen = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            var files = catalog.Files.Values.Where(f => chosen.Contains(f.Patch))
                               .OrderBy(f => FolderName(catalog, f.Patch), StringComparer.OrdinalIgnoreCase)
                               .ThenBy(f => f.Name == "patch.json" ? 1 : 0).ThenBy(f => f.Name, StringComparer.Ordinal).ToList();
            long total = files.Sum(f => f.Size), done = 0;
            string dir = Path.GetDirectoryName(zipPath);
            string partial = zipPath + ".partial";
            string work = Path.Combine(dir, ".virgil-manual-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            log("Manual download: " + files.Count + " files, " + PatchDialogs.Size(total) + " from commit " + catalog.Commit + ".");
            try
            {
                if (File.Exists(partial)) File.Delete(partial);
                using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20))
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    int index = 0;
                    foreach (var f in files)
                    {
                        cancel.ThrowIfCancellationRequested();
                        index++;
                        string temp = Path.Combine(work, "file.tmp");
                        for (int attempt = 1; ; attempt++)
                        {
                            cancel.ThrowIfCancellationRequested();
                            if (File.Exists(temp)) File.Delete(temp);
                            long fileDone = 0, start = done;
                            try
                            {
                                source.Download(catalog.Commit, f.RepoPath, temp, f.Size, n => {
                                    cancel.ThrowIfCancellationRequested();
                                    fileDone += n; progress(start + Math.Min(fileDone, f.Size), total);
                                });
                                if (new FileInfo(temp).Length != f.Size || Updater.BlobSha(temp, cancel) != f.Sha)
                                    throw new InvalidDataException("Checksum mismatch for " + f.Key + ".");
                                break;
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex)
                            {
                                if (attempt >= 3) throw new InvalidDataException("Could not download " + f.Key + " after 3 tries: " + ex.Message, ex);
                                log("Retrying " + f.Key + " (" + ex.Message + ")");
                                Thread.Sleep(1500 * attempt);
                            }
                        }
                        var entry = zip.CreateEntry(FolderName(catalog, f.Patch) + "/" + f.Name, CompressionLevel.NoCompression);
                        using (var input = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
                        using (var output = entry.Open())
                            input.CopyTo(output, 1 << 20);
                        File.Delete(temp);
                        done += f.Size;
                        progress(done, total);
                        if (index % 500 == 0) log("  " + index + " / " + files.Count + " files saved");
                    }
                    var readme = zip.CreateEntry("HOW TO INSTALL.txt", CompressionLevel.Optimal);
                    using (var w = new StreamWriter(readme.Open()))
                        w.Write("Chronicles of Lordaeron - full patch download\r\nSaved " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") +
                                " from commit " + catalog.Commit + "\r\n\r\n" + Instructions + "\r\n");
                }
                if (File.Exists(zipPath)) File.Delete(zipPath);   // the player confirmed replacing it in the save dialog
                File.Move(partial, zipPath);
                log("Manual download complete: " + zipPath);
            }
            catch
            {
                try { if (File.Exists(partial)) File.Delete(partial); } catch (Exception) { }
                throw;
            }
            finally
            {
                try { Directory.Delete(work, true); } catch (Exception) { }
            }
        }
    }
}
