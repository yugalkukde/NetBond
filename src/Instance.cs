using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace NetBond
{
    /// <summary>
    /// Single-instance handling: detects an older NetBond, asks whether to replace it, stops it
    /// (politely first, forcefully only if it does not react) and takes over.
    /// </summary>
    static class Instance
    {
        const string MutexName = "Local\\NetBond.Instance";
        const string QuitName = "Local\\NetBond.Quit";
        const int GracefulWaitMs = 8000;
        const int ForcedWaitMs = 5000;

        /// <summary>Set when another NetBond asked this one to exit.</summary>
        public static volatile bool QuitRequested;

        static EventWaitHandle quitHandle;   // kept alive for the lifetime of the process

        public static Mutex TryLock()
        {
            bool created;
            Mutex m = new Mutex(true, MutexName, out created);
            if (!created) { m.Dispose(); return null; }
            return m;
        }

        static Mutex WaitForLock(int ms)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (true)
            {
                Mutex m = TryLock();
                if (m != null) return m;
                if (sw.ElapsedMilliseconds >= ms) return null;
                Thread.Sleep(150);
            }
        }

        /// <summary>The other NetBond processes of this Windows session (never this process).</summary>
        static List<Process> FindOthers()
        {
            List<Process> list = new List<Process>();
            int me, session;
            using (Process self = Process.GetCurrentProcess()) { me = self.Id; session = self.SessionId; }
            foreach (string name in new[] { "NetBond", "NetBondCli" })
            {
                foreach (Process p in Process.GetProcessesByName(name))
                {
                    bool keep = false;
                    try { keep = p.Id != me && p.SessionId == session; } catch { }
                    if (keep) list.Add(p); else p.Dispose();
                }
            }
            return list;
        }

        static string Describe(List<Process> others)
        {
            StringBuilder sb = new StringBuilder("NetBond is already running");
            if (others.Count == 0) return sb.Append(" (the process could not be identified).").ToString();
            sb.Append(":\r\n");
            foreach (Process p in others)
            {
                sb.Append("\r\n  ").Append(p.ProcessName).Append(".exe  PID ").Append(p.Id);
                try { sb.Append(", started ").Append(p.StartTime.ToString("HH:mm:ss")); } catch { }
                try { sb.Append("\r\n  ").Append(p.MainModule.FileName); } catch { }
            }
            return sb.ToString();
        }

        static bool AskGui(string text)
        {
            return MessageBox.Show(text + "\r\n\r\nStop the older one and start this one instead?",
                                   "NetBond is already running", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                                   MessageBoxDefaultButton.Button1) == DialogResult.Yes;
        }

        static bool AskConsole(string text)
        {
            Console.WriteLine(text);
            Console.Write("\r\nStop the older one and start this one instead? [y/N] ");
            // Never hang a script forever: give up after 30 s.
            Task<string> t = Task.Run(() => Console.ReadLine());
            string answer = null;
            try { if (t.Wait(30000)) answer = t.Result; } catch { }
            Console.WriteLine();
            return answer != null && answer.Trim().ToLowerInvariant().StartsWith("y", StringComparison.Ordinal);
        }

        static void Tell(bool gui, string text)
        {
            if (gui) MessageBox.Show(text, "NetBond", MessageBoxButtons.OK, MessageBoxIcon.Error);
            else Console.Error.WriteLine(text);
        }

        static void SignalQuit()
        {
            EventWaitHandle h;
            if (EventWaitHandle.TryOpenExisting(QuitName, out h))
                using (h) h.Set();
        }

        /// <summary>
        /// Returns the instance lock for this process, or null if another NetBond is running and the user
        /// declined (or it could not be stopped). 'replaceWithoutAsking' skips the question (--replace).
        /// </summary>
        public static Mutex Acquire(bool gui, bool replaceWithoutAsking)
        {
            Mutex lk = TryLock();
            if (lk != null) return lk;

            List<Process> others = FindOthers();
            string text = Describe(others);
            foreach (Process p in others) p.Dispose();

            bool yes = replaceWithoutAsking || (gui ? AskGui(text) : AskConsole(text));
            if (!yes)
            {
                if (!gui) Console.Error.WriteLine("Leaving the older NetBond running.");
                return null;
            }

            Log.Info("Stopping the older NetBond instance...");
            SignalQuit();                       // polite: it restores the Windows proxy and exits
            lk = WaitForLock(GracefulWaitMs);
            if (lk == null)
            {
                // An older build without the quit signal, or a hung instance: force it.
                Log.Warn("The older NetBond did not exit by itself; stopping it forcefully.");
                List<Process> victims = FindOthers();
                foreach (Process p in victims)
                {
                    try { p.Kill(); }
                    catch (Exception ex) { Log.Warn("could not stop PID " + p.Id + ": " + ex.Message); }
                }
                foreach (Process p in victims)
                {
                    try { p.WaitForExit(ForcedWaitMs); } catch { }
                    p.Dispose();
                }
                lk = WaitForLock(ForcedWaitMs);
            }
            if (lk == null)
            {
                Tell(gui, "Could not stop the older NetBond (it may be running as administrator or in another Windows " +
                          "session). Close it from its tray icon, then start NetBond again.");
                return null;
            }
            Log.Info("The older instance is gone; starting this one.");
            return lk;
        }

        /// <summary>Lets a newer NetBond ask this one to exit cleanly.</summary>
        public static void StartQuitListener(Action onQuit)
        {
            try
            {
                quitHandle = new EventWaitHandle(false, EventResetMode.AutoReset, QuitName);
                quitHandle.Reset();   // ignore a stale signal left over from before we started
                Thread t = new Thread(delegate()
                {
                    try { quitHandle.WaitOne(); } catch { return; }
                    Log.Info("Another NetBond asked this one to exit.");
                    onQuit();
                });
                t.IsBackground = true;
                t.Name = "NetBond quit listener";
                t.Start();
            }
            catch (Exception ex) { Log.Warn("quit listener unavailable: " + ex.Message); }
        }
    }
}
