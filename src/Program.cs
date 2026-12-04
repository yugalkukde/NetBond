using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace NetBond
{
    static class Program
    {
        const string Version = "1.0.0";
        static volatile Core current;   // the running core, so a crash handler can restore the Windows proxy

        [STAThread]
        static int Main(string[] args)
        {
            Log.Init();
            TaskScheduler.UnobservedTaskException += delegate(object s, UnobservedTaskExceptionEventArgs e) { e.SetObserved(); };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                Log.Warn("Unhandled exception: " + e.ExceptionObject);
                // never leave Windows pointing at a proxy that is about to disappear
                try { Core c = current; if (c != null) c.Stop(); } catch { }
            };

            string cmd;
#if CONSOLE_BUILD
            cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
#else
            cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "tray";
            Log.ToConsole = false;
#endif
            List<string> rest = new List<string>();
            for (int i = 1; i < args.Length; i++) rest.Add(args[i]);

            try
            {
                switch (cmd)
                {
                    case "tray": return RunTray(rest);
                    case "run": return RunConsole(rest);
                    case "adapters": return ShowAdapters();
                    case "calibrate": return DoCalibrate();
                    case "probe": return DoProbe(rest);
                    case "unproxy": return DoUnproxy();
                    case "selftest": return SelfTest.Run();
                    case "version": Console.WriteLine("NetBond " + Version); return 0;
                    default: PrintHelp(); return cmd == "help" || cmd == "--help" || cmd == "-h" || cmd == "/?" ? 0 : 1;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Fatal: " + ex);
                try { Console.Error.WriteLine("Fatal: " + ex.Message); } catch { }
                return 1;
            }
        }

        static void PrintHelp()
        {
            Console.WriteLine("NetBond " + Version + " - spreads your connections across all internet adapters (Ethernet, Wi-Fi, ...)");
            Console.WriteLine();
            Console.WriteLine("  NetBond.exe                  start in the system tray (background)");
            Console.WriteLine("  NetBondCli.exe run [opts]    run in this console");
            Console.WriteLine("      --port N                 listen port (default 1080)");
            Console.WriteLine("      --system-proxy           also set the Windows system proxy while running");
            Console.WriteLine("      --allow-vpn-bypass       force traffic out of the adapters even when a VPN would carry it");
            Console.WriteLine("      --no-auto-suspend        keep running even when only one connection is up (default: pause until 2+)");
            Console.WriteLine("      --replace                if NetBond is already running, stop it and start this one without asking");
            Console.WriteLine("      --verbose                log every connection");
            Console.WriteLine("  NetBondCli.exe adapters      list adapters and why each is used or skipped");
            Console.WriteLine("  NetBondCli.exe calibrate     measure real speed of each adapter and save weights");
            Console.WriteLine("  NetBondCli.exe probe HOST PORT [--no-guard]   test a TCP connect through each adapter");
            Console.WriteLine("  NetBondCli.exe unproxy       restore the Windows proxy settings (after a crash)");
            Console.WriteLine("  NetBondCli.exe selftest      run the built-in tests");
            Console.WriteLine();
            Console.WriteLine("Config: " + Config.FilePath);
        }

        static Config LoadConfig(List<string> opts, out bool systemProxy)
        {
            Config cfg = Config.Load();
            bool? pref = SystemProxy.GetPreference();
            systemProxy = pref.HasValue ? pref.Value : cfg.SystemProxy;
            bool? susp = SystemProxy.GetBoolPref("AutoSuspend");   // the tray toggle wins over config.ini
            if (susp.HasValue) cfg.AutoSuspend = susp.Value;
            for (int i = 0; i < opts.Count; i++)
            {
                string o = opts[i].ToLowerInvariant();
                if (o == "--port" && i + 1 < opts.Count)
                {
                    int p;
                    if (!int.TryParse(opts[++i], out p) || p < 1 || p > 65535) throw new ArgumentException("bad --port");
                    cfg.Port = p;
                }
                else if (o == "--system-proxy") systemProxy = true;
                else if (o == "--allow-vpn-bypass") cfg.VpnGuard = false;
                else if (o == "--no-auto-suspend") cfg.AutoSuspend = false;
                else if (o == "--verbose") Log.Verbose = true;
                else if (o == "--replace") { }   // handled before start-up (Instance.Acquire)
                else throw new ArgumentException("unknown option " + opts[i]);
            }
            return cfg;
        }

        static bool HasFlag(List<string> opts, string flag)
        {
            foreach (string o in opts) if (string.Equals(o, flag, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static int RunTray(List<string> opts)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Interop.EnableDpiAwareness();
            bool wantProxy;
            Config cfg = LoadConfig(opts, out wantProxy);   // validate the options BEFORE stopping anything
            Mutex lk = Instance.Acquire(true, HasFlag(opts, "--replace"));
            if (lk == null) return 2;
            Instance.StartQuitListener(delegate { Instance.QuitRequested = true; });
            try
            {
                Core core = new Core(cfg);
                try { core.Start(wantProxy, true); }
                catch (Exception ex)
                {
                    MessageBox.Show("NetBond could not start: " + ex.Message +
                                    "\r\n\r\nIs another program using port " + cfg.Port + "? Change 'port' in " + Config.FilePath,
                                    "NetBond", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
                current = core;
                AppDomain.CurrentDomain.ProcessExit += delegate { core.Stop(); };
                Application.Run(new TrayContext(core));
                core.Stop();
                return 0;
            }
            finally { GC.KeepAlive(lk); }
        }

        static int RunConsole(List<string> opts)
        {
            bool wantProxy;
            Config cfg = LoadConfig(opts, out wantProxy);   // validate the options BEFORE stopping anything
            Mutex lk = Instance.Acquire(false, HasFlag(opts, "--replace"));
            if (lk == null) return 2;
            ManualResetEvent quit = new ManualResetEvent(false);
            Instance.StartQuitListener(delegate { quit.Set(); });
            Core core = new Core(cfg);
            try { core.Start(wantProxy, true); }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Could not start: " + ex.Message + " (port " + cfg.Port + " in use?)");
                return 1;
            }
            current = core;
            Console.CancelKeyPress += delegate(object s, ConsoleCancelEventArgs e) { e.Cancel = true; quit.Set(); };
            AppDomain.CurrentDomain.ProcessExit += delegate { core.Stop(); };
            Console.WriteLine("Press Ctrl+C to stop.");
            while (!quit.WaitOne(10000))
            {
                if (!Log.Verbose) continue;
                foreach (Adapter a in core.Adapters.Snapshot)
                    Log.Info("  " + a.Name + ": " + a.Active + " conns, down " + Util.Mbps(a.DownBps) + " Mbps, up " + Util.Mbps(a.UpBps) + " Mbps");
            }
            core.Stop();
            GC.KeepAlive(lk);
            return 0;
        }

        static int ShowAdapters()
        {
            Config cfg = Config.Load();
            AdapterManager mgr = new AdapterManager(cfg);
            Console.WriteLine("Network adapters (VPN guard " + (cfg.VpnGuard ? "ON" : "OFF") + "):");
            foreach (string l in mgr.Describe()) Console.WriteLine(l);
            return 0;
        }

        static int DoCalibrate()
        {
            Config cfg = Config.Load();
            Core core = new Core(cfg);
            core.Adapters.Refresh();
            Calibrator.Run(core, delegate(string s) { Console.WriteLine(s); });
            return 0;
        }

        static int DoUnproxy()
        {
            SystemProxy.Disable();
            Console.WriteLine("Windows proxy settings restored.");
            return 0;
        }

        static int DoProbe(List<string> opts)
        {
            if (opts.Count < 2) { Console.WriteLine("usage: probe HOST PORT [--no-guard]"); return 1; }
            string host = opts[0];
            int port;
            if (!int.TryParse(opts[1], out port)) { Console.WriteLine("bad port"); return 1; }
            bool guard = true;
            for (int i = 2; i < opts.Count; i++) if (opts[i].ToLowerInvariant() == "--no-guard") guard = false;

            Config cfg = Config.Load();
            cfg.BypassPrivate = guard;
            cfg.VpnGuard = guard;
            AdapterManager mgr = new AdapterManager(cfg);
            mgr.Refresh();
            Router router = new Router(cfg, mgr);
            IPAddress ip = null;
            foreach (IPAddress x in Dns.GetHostAddresses(host)) if (x.AddressFamily == AddressFamily.InterNetwork) { ip = x; break; }
            if (ip == null) { Console.WriteLine("no IPv4 address for " + host); return 1; }
            if (guard && !router.ShouldBond(ip))
            {
                Console.WriteLine(host + " (" + ip + ") is not routed through a bonded adapter (VPN/LAN guard) - skipped. Use --no-guard to test anyway.");
                return 0;
            }
            int any = 0;
            foreach (Adapter a in mgr.Snapshot)
            {
                if (!a.Present) continue;
                any++;
                Stopwatch sw = Stopwatch.StartNew();
                Socket s = null;
                try
                {
                    s = router.CreateBound(a);
                    Util.ConnectT(s, new IPEndPoint(ip, port), 5000).GetAwaiter().GetResult();
                    IPEndPoint local = (IPEndPoint)s.LocalEndPoint;
                    Console.WriteLine("  " + a.Name + ": connected to " + ip + ":" + port + " in " + sw.ElapsedMilliseconds + " ms (source " + local.Address + ")");
                }
                catch (Exception ex) { Console.WriteLine("  " + a.Name + ": FAILED - " + ex.Message); }
                finally { Util.CloseQuiet(s); }
            }
            if (any == 0) Console.WriteLine("no usable adapters");
            return 0;
        }
    }
}
