using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace NetBond
{
    class StatusForm : Form
    {
        readonly Core core;
        readonly ListView list;
        readonly Label summary;
        readonly System.Windows.Forms.Timer timer;

        public StatusForm(Core core)
        {
            this.core = core;
            Text = "NetBond - adapter status";
            Width = 960;
            Height = 340;
            StartPosition = FormStartPosition.CenterScreen;
            Font = SystemFonts.MessageBoxFont;

            summary = new Label();
            summary.Dock = DockStyle.Top;
            summary.Height = 44;
            summary.Padding = new Padding(8, 8, 8, 0);
            Controls.Add(summary);

            list = new ListView();
            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.FullRowSelect = true;
            list.GridLines = true;
            list.Columns.Add("Adapter", 150);
            list.Columns.Add("Address", 110);
            list.Columns.Add("State", 90);
            list.Columns.Add("Weight Mbps", 90);
            list.Columns.Add("Conns", 55);
            list.Columns.Add("Down Mbps", 80);
            list.Columns.Add("Up Mbps", 75);
            list.Columns.Add("Total down", 95);
            list.Columns.Add("Total up", 95);
            Controls.Add(list);
            list.BringToFront();

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 1000;
            timer.Tick += delegate { UpdateRows(); };
            timer.Start();
            UpdateRows();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
            base.OnFormClosing(e);
        }

        void UpdateRows()
        {
            if (!Visible) return;
            Adapter[] snap = core.Adapters.Snapshot;
            double down = 0, up = 0;
            int conns = core.Router.DirectActive;
            list.BeginUpdate();
            list.Items.Clear();
            foreach (Adapter a in snap)
            {
                string state = !a.Present ? "offline" : (a.InCooldown ? "cooling down" : "online");
                ListViewItem it = new ListViewItem(a.Name);
                it.SubItems.Add(a.Address == null ? "" : a.Address.ToString());
                it.SubItems.Add(state);
                it.SubItems.Add(a.WeightMbps.ToString("0") + " (" + a.WeightSource + ")");
                it.SubItems.Add(a.Active.ToString());
                it.SubItems.Add(Util.Mbps(a.DownBps));
                it.SubItems.Add(Util.Mbps(a.UpBps));
                it.SubItems.Add(Util.FormatBytes(Interlocked.Read(ref a.BytesDown)));
                it.SubItems.Add(Util.FormatBytes(Interlocked.Read(ref a.BytesUp)));
                list.Items.Add(it);
                down += a.DownBps;
                up += a.UpBps;
                conns += a.Active;
            }
            list.EndUpdate();
            string px = core.SystemProxyActive ? "ON" : (core.SystemProxyWanted && core.Suspended ? "paused" : "off");
            int usable = core.UsableCount();
            summary.Text = (core.Suspended
                               ? "SUSPENDED: only " + usable + " usable connection" + (usable == 1 ? "" : "s") +
                                 ", resumes automatically when a second one is up.   "
                               : "") +
                           "Combined: down " + Util.Mbps(down) + " Mbps, up " + Util.Mbps(up) + " Mbps, " + conns +
                           " open connections.   Proxy 127.0.0.1:" + core.Port + "   (Windows system proxy: " + px + ")";
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && timer != null) timer.Dispose();
            base.Dispose(disposing);
        }
    }

    class TrayContext : ApplicationContext
    {
        readonly Core core;
        readonly NotifyIcon ni;
        readonly ToolStripMenuItem miProxy, miAuto, miCal, miSuspend;
        readonly System.Windows.Forms.Timer timer, quitTimer;
        StatusForm form;
        bool exiting;

        public TrayContext(Core core)
        {
            this.core = core;
            ni = new NotifyIcon();
            ni.Icon = MakeIcon();
            ni.Text = "NetBond";
            ContextMenuStrip m = new ContextMenuStrip();

            ToolStripMenuItem hdr = new ToolStripMenuItem("NetBond  -  127.0.0.1:" + core.Port);
            hdr.Enabled = false;
            m.Items.Add(hdr);
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Show status...", null, delegate { ShowStatus(); });

            miProxy = new ToolStripMenuItem("Use as Windows system proxy");
            miProxy.Click += delegate { ToggleProxy(); };
            m.Items.Add(miProxy);

            miSuspend = new ToolStripMenuItem("Auto-suspend when only one connection");
            miSuspend.Click += delegate { ToggleAutoSuspend(); };
            m.Items.Add(miSuspend);

            miAuto = new ToolStripMenuItem("Start with Windows");
            miAuto.Click += delegate { ToggleAutostart(); };
            m.Items.Add(miAuto);

            miCal = new ToolStripMenuItem("Measure adapter speeds...");
            miCal.Click += delegate { Calibrate(); };
            m.Items.Add(miCal);

            m.Items.Add("Open settings / log folder", null, delegate
            {
                try { Directory.CreateDirectory(Paths.Dir); Process.Start("explorer.exe", "\"" + Paths.Dir + "\""); } catch { }
            });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Exit", null, delegate { ExitApp(); });
            m.Opening += delegate { RefreshChecks(); };

            ni.ContextMenuStrip = m;
            ni.DoubleClick += delegate { ShowStatus(); };
            ni.Visible = true;

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 2000;
            timer.Tick += delegate { UpdateTip(); };
            timer.Start();

            // a newer NetBond asked this one to make room: exit cleanly (restores the Windows proxy)
            quitTimer = new System.Windows.Forms.Timer();
            quitTimer.Interval = 300;
            quitTimer.Tick += delegate { if (Instance.QuitRequested && !exiting) { quitTimer.Stop(); ExitApp(); } };
            quitTimer.Start();
            RefreshChecks();
            UpdateTip();

            SystemEvents.SessionEnding += delegate { try { core.Stop(); } catch { } };
        }

        static Icon MakeIcon()
        {
            using (Bitmap bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.Clear(Color.Transparent);
                    using (Brush b = new SolidBrush(Color.FromArgb(0, 134, 74))) g.FillEllipse(b, 1, 1, 30, 30);
                    using (Font f = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (StringFormat sf = new StringFormat())
                    {
                        sf.Alignment = StringAlignment.Center;
                        sf.LineAlignment = StringAlignment.Center;
                        g.DrawString("N", f, Brushes.White, new RectangleF(0, 0, 32, 32), sf);
                    }
                }
                IntPtr h = bmp.GetHicon();
                try { return (Icon)Icon.FromHandle(h).Clone(); }
                finally { Interop.DestroyIcon(h); }
            }
        }

        void RefreshChecks()
        {
            miProxy.Checked = core.SystemProxyWanted;
            miProxy.Text = "Use as Windows system proxy" + (core.SystemProxyWanted && core.Suspended ? " (paused)" : "");
            miSuspend.Checked = core.Cfg.AutoSuspend;
            miAuto.Checked = Autostart.IsEnabled();
        }

        void ToggleAutoSuspend()
        {
            try
            {
                bool want = !core.Cfg.AutoSuspend;
                core.SetAutoSuspend(want);
                SystemProxy.SetBoolPref("AutoSuspend", want);
            }
            catch (Exception ex) { MessageBox.Show("Could not change auto-suspend: " + ex.Message, "NetBond"); }
            RefreshChecks();
        }

        void UpdateTip()
        {
            double down = 0, up = 0;
            int online = 0;
            foreach (Adapter a in core.Adapters.Snapshot)
            {
                if (a.Present) online++;
                down += a.DownBps;
                up += a.UpBps;
            }
            string t = core.Suspended
                ? "NetBond paused: waiting for a 2nd connection"
                : "NetBond " + online + " adapters  D " + Util.Mbps(down) + " U " + Util.Mbps(up) + " Mbps";
            if (t.Length > 62) t = t.Substring(0, 62);
            ni.Text = t;
        }

        void ShowStatus()
        {
            if (form == null || form.IsDisposed) form = new StatusForm(core);
            form.Show();
            form.WindowState = FormWindowState.Normal;
            form.Activate();
        }

        void ToggleProxy()
        {
            try
            {
                bool want = !core.SystemProxyActive;
                core.SetSystemProxy(want);
                SystemProxy.SetPreference(want);
            }
            catch (Exception ex) { MessageBox.Show("Could not change the system proxy: " + ex.Message, "NetBond"); }
            RefreshChecks();
        }

        void ToggleAutostart()
        {
            try { Autostart.Set(!Autostart.IsEnabled()); }
            catch (Exception ex) { MessageBox.Show("Could not change start-up setting: " + ex.Message, "NetBond"); }
            RefreshChecks();
        }

        void Calibrate()
        {
            miCal.Enabled = false;
            Task.Run(() =>
            {
                StringBuilder sb = new StringBuilder();
                try { Calibrator.Run(core, delegate(string s) { sb.AppendLine(s); }); }
                catch (Exception ex) { sb.AppendLine("Error: " + ex.Message); }
                return sb.ToString();
            }).ContinueWith(delegate(Task<string> t)
            {
                if (exiting) return;
                string text = t.IsFaulted ? "Error: " + t.Exception.GetBaseException().Message : t.Result;
                try
                {
                    if (ni.ContextMenuStrip != null && ni.ContextMenuStrip.IsHandleCreated)
                        ni.ContextMenuStrip.BeginInvoke((MethodInvoker)delegate
                        {
                            miCal.Enabled = true;
                            MessageBox.Show(text, "NetBond - speed measurement");
                        });
                }
                catch { }
            });
        }

        void ExitApp()
        {
            exiting = true;
            ni.Visible = false;
            try { core.Stop(); } catch { }
            ni.Dispose();
            if (form != null && !form.IsDisposed) { form.Dispose(); }
            ExitThread();
        }
    }
}
