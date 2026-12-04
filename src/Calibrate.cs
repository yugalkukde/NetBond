using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NetBond
{
    /// <summary>Measures each adapter's real download speed (all adapters at once, like real bonded use).</summary>
    static class Calibrator
    {
        const int Seconds = 8;
        const int StreamsPerAdapter = 4;

        class StreamResult { public long Bytes; public long FirstByteTicks; }

        public static Dictionary<string, double> Run(Core core, Action<string> report)
        {
            Dictionary<string, double> result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            Uri uri;
            if (!Uri.TryCreate(core.Cfg.CalibrateUrl, UriKind.Absolute, out uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            {
                report("calibrateUrl is not a valid http/https URL.");
                return result;
            }
            List<Adapter> adapters = new List<Adapter>();
            foreach (Adapter a in core.Adapters.Snapshot) if (a.Present) adapters.Add(a);
            if (adapters.Count == 0) { report("No usable adapters found."); return result; }

            IPAddress ip = null;
            try
            {
                foreach (IPAddress x in Dns.GetHostAddresses(uri.Host))
                    if (x.AddressFamily == AddressFamily.InterNetwork) { ip = x; break; }
            }
            catch (Exception ex) { report("DNS lookup for " + uri.Host + " failed: " + ex.Message); return result; }
            if (ip == null) { report("No IPv4 address for " + uri.Host); return result; }

            if (!core.Router.ShouldBond(ip))
            {
                report("Skipped: Windows routes " + uri.Host + " through a non-bonded adapter (VPN guard). " +
                       "Calibration would bypass that route. Set weights manually in config.ini instead.");
                return result;
            }

            report("Measuring " + adapters.Count + " adapter(s) at the same time for " + Seconds + " s using " + uri.Host + " ...");
            long deadline = Stopwatch.GetTimestamp() + Seconds * Stopwatch.Frequency;
            List<Task<StreamResult>>[] tasks = new List<Task<StreamResult>>[adapters.Count];
            for (int i = 0; i < adapters.Count; i++)
            {
                tasks[i] = new List<Task<StreamResult>>();
                for (int s = 0; s < StreamsPerAdapter; s++)
                {
                    Adapter a = adapters[i];
                    tasks[i].Add(Task.Run(() => OneStream(core, a, ip, uri, deadline)));
                }
            }
            double total = 0, max = 0;
            for (int i = 0; i < adapters.Count; i++)
            {
                long bytes = 0, first = long.MaxValue;
                string err = null;
                foreach (Task<StreamResult> t in tasks[i])
                {
                    try
                    {
                        StreamResult r = t.Result;
                        bytes += r.Bytes;
                        if (r.Bytes > 0 && r.FirstByteTicks < first) first = r.FirstByteTicks;
                    }
                    catch (AggregateException ae) { err = ae.GetBaseException().Message; }
                }
                double mbps = 0;
                if (bytes > 0 && first != long.MaxValue && deadline > first)
                    mbps = bytes * 8.0 / ((deadline - first) / (double)Stopwatch.Frequency) / 1e6;
                if (mbps > 0)
                {
                    result[adapters[i].Name] = Math.Max(mbps, 1);
                    total += mbps;
                    if (mbps > max) max = mbps;
                    report("  " + adapters[i].Name + ": " + mbps.ToString("0.0") + " Mbps");
                }
                else report("  " + adapters[i].Name + ": no data" + (err != null ? " (" + err + ")" : ""));
            }
            if (result.Count > 0)
            {
                AdapterManager.SaveCalibration(result);
                core.Adapters.ReloadCalibrationAndRefresh();
                report("Combined: " + total.ToString("0.0") + " Mbps. Weights saved.");
                if (result.Count > 1 && max > 0 && total < max * 1.25)
                    report("Note: the combined speed is barely above the fastest single adapter, so these adapters most likely share the same internet line. Bonding will not help much.");
            }
            return result;
        }

        static async Task<StreamResult> OneStream(Core core, Adapter a, IPAddress ip, Uri uri, long deadline)
        {
            StreamResult res = new StreamResult();
            Socket s = core.Router.CreateBound(a);
            try
            {
                await Util.ConnectT(s, new IPEndPoint(ip, uri.Port), core.Cfg.ConnectTimeoutMs);
                Stream st = new NetworkStream(s, false);
                if (uri.Scheme == "https")
                {
                    SslStream ssl = new SslStream(st, false);
                    string host = uri.Host;
                    Task auth = Task.Factory.FromAsync(
                        new Func<AsyncCallback, object, IAsyncResult>(delegate(AsyncCallback cb, object state)
                        { return ssl.BeginAuthenticateAsClient(host, null, SslProtocols.Tls12, false, cb, state); }),
                        new Action<IAsyncResult>(ssl.EndAuthenticateAsClient), (object)null);
                    await auth;
                    st = ssl;
                }
                string req = "GET " + uri.PathAndQuery + " HTTP/1.1\r\nHost: " + uri.Authority +
                             "\r\nUser-Agent: NetBond\r\nAccept: */*\r\nConnection: close\r\n\r\n";
                byte[] rb = Encoding.ASCII.GetBytes(req);
                await st.WriteAsync(rb, 0, rb.Length);

                byte[] buf = new byte[65536];
                bool headerDone = false;
                byte[] head = new byte[16384];
                int headLen = 0;
                while (true)
                {
                    long remainTicks = deadline - Stopwatch.GetTimestamp();
                    if (remainTicks <= 0) break;
                    int ms = (int)Math.Max(50, remainTicks * 1000 / Stopwatch.Frequency);
                    int n;
                    try { n = await Util.ReadT(st, buf, 0, buf.Length, ms); }
                    catch (TimeoutException) { break; }
                    if (n <= 0) break;
                    if (!headerDone)
                    {
                        // skip the response header so only body bytes are counted
                        int take = Math.Min(n, head.Length - headLen);
                        Buffer.BlockCopy(buf, 0, head, headLen, take);
                        headLen += take;
                        int end = HttpParse.FindHeaderEnd(head, headLen);
                        if (end < 0) { if (headLen >= head.Length) break; continue; }
                        headerDone = true;
                        int bodyInThisRead = headLen - end;
                        if (bodyInThisRead > 0) { res.Bytes += bodyInThisRead; res.FirstByteTicks = Stopwatch.GetTimestamp(); }
                        continue;
                    }
                    if (res.Bytes == 0) res.FirstByteTicks = Stopwatch.GetTimestamp();
                    res.Bytes += n;
                }
            }
            finally
            {
                Util.CloseQuiet(s);
            }
            return res;
        }
    }
}
