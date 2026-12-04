# NetBond

NetBond spreads your internet connections across **all** of your network adapters (Ethernet, Wi-Fi, USB or phone
tethering, ...) so that, when many connections are open at once, the total throughput approaches the **sum** of what
each adapter can deliver.

It is a small Windows program (about 110 KB, no installer, no admin rights, no drivers, no third-party libraries).
It runs in the system tray, or in a console window, and works as a local proxy that Windows and your apps can use.

> **Read "Limits" before expecting miracles.** One single download still travels over one adapter. The gain comes
> from *many* connections (browsers, download managers, torrents, several apps) and from *independent* internet lines.

---

## Contents

1. [Quick start](#1-quick-start)
2. [How it works](#2-how-it-works)
3. [Features](#3-features)
   - [Per-connection load balancing](#31-per-connection-load-balancing)
   - [Automatic adapter detection](#32-automatic-adapter-detection)
   - [Fail-over](#33-fail-over)
   - [Auto-suspend / auto-resume](#34-auto-suspend--auto-resume)
   - [Replace an older running copy](#35-replace-an-older-running-copy)
   - [Windows system proxy with safe restore](#36-windows-system-proxy-with-safe-restore)
   - [VPN guard](#37-vpn-guard)
   - [Speed measurement (calibrate)](#38-speed-measurement-calibrate)
   - [Site pinning](#39-site-pinning)
   - [Tray app and status window](#310-tray-app-and-status-window)
4. [Using it with specific apps](#4-using-it-with-specific-apps)
5. [Command line](#5-command-line)
6. [Configuration](#6-configuration)
7. [Files, registry and network behaviour](#7-files-registry-and-network-behaviour)
8. [Limits](#8-limits)
9. [Troubleshooting](#9-troubleshooting)
10. [Testing and what has been verified](#10-testing-and-what-has-been-verified)
11. [Building and source layout](#11-building-and-source-layout)
12. [Security and privacy](#12-security-and-privacy)
13. [Change history](#13-change-history)

---

## 1. Quick start

1. **Build** (once). Nothing to install, it uses the C# compiler that ships with Windows:

   ```powershell
   powershell -ExecutionPolicy Bypass -File build.ps1
   ```

   This produces two files next to the script:

   | File | What it is |
   |---|---|
   | `NetBond.exe` | Tray / background version, no console window. Double-click to start. |
   | `NetBondCli.exe` | The same program with a console, for `run`, `adapters`, `calibrate`, `probe`, `unproxy`, `selftest`. |

2. **Start** `NetBond.exe`. A green **N** appears in the system tray.
3. Right-click the icon and tick **Use as Windows system proxy**. Browsers and most apps now go through NetBond.
   For apps that ignore the Windows setting, point them at `127.0.0.1:1080` yourself ([section 4](#4-using-it-with-specific-apps)).
4. Optional but recommended:
   - **Measure adapter speeds...** so faster adapters receive proportionally more connections.
   - **Start with Windows** to run it in the background at every sign-in.

To stop it, right-click the icon and choose **Exit**. Your previous Windows proxy settings are restored.

To confirm it works, open `http://127.0.0.1:1080/` in a browser. The page lists every adapter with its open
connections and transferred bytes, and says whether NetBond is active or suspended.

---

## 2. How it works

```
 your apps ──► 127.0.0.1:1080 (NetBond proxy: SOCKS5 + HTTP/HTTPS on one port)
                    │
                    │  for every NEW connection pick an adapter
                    ▼
        ┌───────────┴───────────┐
   Ethernet (source IP A)   Wi-Fi (source IP B)   ...    each socket is bound to that adapter's address
        │                       │                        AND forced onto its interface (IP_UNICAST_IF),
        ▼                       ▼                        so Windows cannot reroute it
     ISP line 1              ISP line 2
```

- The proxy accepts SOCKS5 and HTTP/HTTPS (`CONNECT`) on the same port, detected from the first byte.
- For each new connection NetBond opens the outgoing socket **pinned to one physical adapter**: it binds to the
  adapter's IPv4 address and sets the `IP_UNICAST_IF` socket option. Windows' normal "weak host" routing would
  otherwise send the packet out of whichever adapter has the best route; the option removes that freedom.
- Data is then relayed in both directions with byte-exact accounting per adapter.
- It works at the connection level (TCP). It does **not** split one connection across lines (see [Limits](#8-limits)).

---

## 3. Features

### 3.1 Per-connection load balancing

Each new connection goes to the adapter with the lowest score:

```
score = (open connections + 1 + 8 × utilisation) / weight(Mbps)
```

- **Weight** comes from, in order: `weight=` in `config.ini` → measured speed from `calibrate` → the adapter's
  link speed (clamped to 1..1000 Mbps; 10 if unknown).
- **Utilisation** is the share of the adapter's weight currently in use (smoothed throughput), so a saturated
  adapter is avoided.
- **Idle adapters win first.** An adapter with no open connection is always preferred over a busy one (the faster
  idle one first). Without this rule, with Ethernet rated 3× faster than Wi-Fi, the first three connections would
  all land on Ethernet, which is exactly what happens with a handful of long downloads.
- A burst of simultaneous new connections still spreads out: the chosen adapter is reserved atomically.
- Ties rotate round-robin.

Result: with weights 300 : 100 and 40 open connections the split is 30 : 10; with equal weights it is exactly even.

### 3.2 Automatic adapter detection

The adapter list is re-scanned every **5 seconds**, so plugging in or removing Ethernet, USB tethering or a
Wi-Fi network is picked up without a restart. An adapter is used when it:

- is **Up**, is not a loopback or tunnel interface,
- has a real **IPv4 address** (not `169.254.x.x`),
- has an **IPv4 default gateway** (i.e. an internet route),
- does **not** look virtual or VPN. These words in the adapter name or description exclude it:
  `vpn, pangp, globalprotect, anyconnect, fortinet, forticlient, openvpn, wireguard, wintun, tailscale, zerotier,
  nordlynx, tap-windows, virtual, vmware, virtualbox, vbox, hyper-v, vethernet, docker, wsl, bluetooth, npcap,
  teredo, isatap, 6to4, loopback, pseudo`.

Override with `exclude=` (add words), or `include=` (use *only* the named adapters, which also bypasses the word
filter for them). Run `NetBondCli.exe adapters` to see every adapter and the reason it is used or skipped.

NetBond also warns when two adapters share the **same gateway**: they almost certainly share one internet line,
so combining them cannot add speed.

### 3.3 Fail-over

- Connecting is attempted on the best adapter first; if it fails, the next adapter is tried (up to 2 addresses per
  adapter, overall limit about 20 s, per-attempt timeout `connectTimeoutMs`, default 8 s).
- Errors are classified so a dead *website* does not punish your adapters:
  - *connection refused / reset* → the destination's fault, the adapter is not penalised;
  - *address not available, network down/unreachable, access denied* → the adapter's fault, penalised at once;
  - *timeouts* → ambiguous: an adapter is penalised only if another adapter then reached the same destination.
- **3 consecutive failures** put an adapter into a **30 s cooldown** (it is skipped; if every adapter is cooling
  down they are all tried anyway).
- If **every** adapter fails for local reasons, the connection falls back to normal Windows routing instead of failing.

### 3.4 Auto-suspend / auto-resume

*On by default.* With fewer than **2** usable internet connections there is nothing to combine, so NetBond suspends itself:

| While suspended | Detail |
|---|---|
| Windows proxy | Restored to your previous settings (if NetBond had set it). |
| New connections | Use normal Windows routing, not pinned to an adapter. |
| Open connections | Keep running undisturbed. |
| Proxy port | Stays open, so apps configured manually keep working. |
| Your choice | "Use as Windows system proxy" is remembered and re-applied on resume. |

- When a second connection comes up, NetBond **resumes by itself**.
- A change needs **two consecutive checks** (about 10 s) so a flapping Wi-Fi does not toggle it. At start-up the
  decision is immediate, and so is toggling the option.
- Zero connections counts as suspended too.
- Where to see it: tray tooltip ("paused"), the status window, `http://127.0.0.1:1080/` (`Mode: SUSPENDED`), and the log.
- Switch it off with the tray item **Auto-suspend when only one connection** (remembered), `autoSuspend=false` in
  `config.ini`, or `--no-auto-suspend`. The tray choice wins over the config file.

> Auto-suspend counts *adapters that are up*. Whether traffic is actually bonded also depends on the
> [VPN guard](#37-vpn-guard).

### 3.5 Replace an older running copy

Only one NetBond runs per Windows sign-in. Starting another does not stack up: it detects the running one and asks.

- **Tray build:** a popup shows the process name, PID, start time and path of the older copy and asks
  *"Stop the older one and start this one instead?"* **Yes** replaces it, **No** leaves it running and exits (exit code 2).
- **Console build:** the same question as `[y/N]` (gives up after 30 s).
- **`--replace`:** skip the question (for shortcuts and scripts).
- **How the old copy is stopped:** first politely, through a named Windows event: it exits cleanly and restores your
  proxy settings. If it has not gone within **8 s** (a hung instance, or a build from before this feature) it is
  stopped forcefully. A leftover Windows proxy setting is repaired by the new copy on start-up.
- **Options are validated first**, so a mistyped option never stops the old copy.
- **Limits:** a copy running as administrator or in another Windows session cannot be stopped; you get a message to
  close it from its own tray icon. If the new copy then fails to start (for example another program uses the
  port), the old one stays stopped.
- The same question appears if **Start with Windows** launches a copy while another one is already running.

### 3.6 Windows system proxy with safe restore

Ticking **Use as Windows system proxy** (or `--system-proxy`, or `systemProxy=true`) sets the per-user WinINET proxy:

- `ProxyServer = 127.0.0.1:<port>`, `ProxyEnable = 1`;
- `ProxyOverride` lists loopback, LAN ranges and `<local>`, so intranet traffic is not sent through NetBond;
- a PAC script (`AutoConfigURL`) is removed while NetBond runs, because it would take precedence.

The **previous values are backed up** (`HKCU\Software\NetBond\ProxyBackup`) and restored exactly, including values
that did not exist, when you untick the option, exit, suspend, or on logoff/shutdown.

Safety nets:

- A crash handler restores the setting even if NetBond dies with an unhandled error.
- After a hard kill, simply start NetBond again (it repairs a leftover setting) or run `NetBondCli.exe unproxy`.
- Enabling twice never overwrites the saved original settings.

The tray toggle is **remembered** and applied at every start. Apps that ignore the Windows proxy are not affected
([section 4](#4-using-it-with-specific-apps)). If IT enforces proxy settings by policy, Windows may overwrite them.
The machine-wide WinHTTP proxy (`netsh winhttp`) is deliberately not touched.

### 3.7 VPN guard

*On by default.* Forcing traffic out of a physical adapter would **bypass your VPN**, which can break company policy
and expose traffic. So for every destination NetBond asks Windows which interface it would use
(`GetBestInterface`). If that is not one of the bonded adapters (a VPN), the connection is left alone.

- On a **full-tunnel VPN** (such as a corporate GlobalProtect) all internet traffic goes through the VPN, so
  bonding stays **inactive** until the VPN is disconnected. NetBond logs this clearly at start-up.
- Split-tunnel VPNs: traffic the VPN carries is untouched, everything else is bonded.
- LAN, loopback, link-local, CGNAT (`100.64.0.0/10`) and multicast destinations are always left to Windows
  (`bypassPrivate=true`).
- Override with `vpnGuard=false` or `--allow-vpn-bypass`. **Only if your VPN policy allows bypassing it.**

### 3.8 Speed measurement (calibrate)

`NetBondCli.exe calibrate` or the tray item **Measure adapter speeds...**:

- measures **all adapters at the same time** (4 parallel streams each, 8 s) from `calibrateUrl`
  (default `https://speed.cloudflare.com/__down?bytes=100000000`, TLS 1.2, plain `http://` also supported);
- saves the result to `%APPDATA%\NetBond\calibration.ini`, which then becomes the weights;
- reports the combined speed. If it is barely above the fastest single adapter it tells you the adapters most
  likely share one internet line;
- is skipped under the VPN guard when Windows routes the test server through a VPN (it would bypass it);
  set weights manually instead.

This is the only feature that contacts the internet on its own, and only when you start it.

### 3.9 Site pinning

Some sites (banking, logins) dislike seeing a different public IP during one session. Pin them in `config.ini`:

```
pin=mybank.com:Ethernet
```

The site **and its sub-domains** always use that adapter (when it is up; otherwise normal balancing). Pins apply to
host *names* (SOCKS5 domain / HTTP host), not to IP literals.

### 3.10 Tray app and status window

Tray icon (green **N**), right-click menu:

| Item | What it does |
|---|---|
| Show status... (or double-click) | Window with, per adapter: address, state, weight, connections, live down/up Mbps, totals; plus the combined speed and system-proxy state. |
| Use as Windows system proxy | Toggle, remembered. Shows "(paused)" while suspended. |
| Auto-suspend when only one connection | Toggle, remembered. |
| Start with Windows | Adds/removes `HKCU\...\Run\NetBond`. |
| Measure adapter speeds... | Runs the speed measurement and shows the result. |
| Open settings / log folder | Opens `%APPDATA%\NetBond`. |
| Exit | Restores the Windows proxy and quits. |

The tooltip shows the number of adapters and live Mbps, or "paused".

---

## 4. Using it with specific apps

**Apps that follow the Windows proxy** (Edge, Chrome, many others) work once **Use as Windows system proxy** is on.

**Apps that ignore it** (many download managers, games, some launchers) need the proxy entered by hand:

- Type **HTTP** or **SOCKS5**, host `127.0.0.1`, port `1080` (or your `port`), no user name or password.
- Prefer apps that open **several connections**: that is where bonding pays off.

**JDownloader 2** does not use the Windows proxy by default. In *Settings → Connection Manager* add an HTTP or
SOCKS5 proxy `127.0.0.1:1080` and disable the "direct" entry (menu names from memory, they may differ by version).
Use several simultaneous downloads and/or several chunks per file; a single connection stays on one adapter.

Checking that an app really uses NetBond: during a transfer open `http://127.0.0.1:1080/`; the adapters' byte
counters should grow.

Command-line tools: `curl -x socks5h://127.0.0.1:1080 https://example.com` or `curl -x http://127.0.0.1:1080 ...`.

---

## 5. Command line

`NetBond.exe` (no console) starts the tray app and accepts the `run` options below. `NetBondCli.exe`:

| Command | Purpose |
|---|---|
| `run [options]` | Run in this console (Ctrl+C to stop; restores the proxy). |
| `adapters` | List every adapter and why it is used or skipped, with the weight it would get. |
| `calibrate` | Measure each adapter's speed and save the weights. |
| `probe HOST PORT [--no-guard]` | Test a TCP connect through each adapter and print the time and source address. `--no-guard` allows LAN/VPN-routed targets. |
| `unproxy` | Restore the Windows proxy settings (after a crash or kill). |
| `selftest` | Run the built-in tests (~100 checks). |
| `version`, `help` | Show version / usage. |

`run` options (also accepted by `NetBond.exe`):

| Option | Meaning |
|---|---|
| `--port N` | Listen port (default 1080). |
| `--system-proxy` | Also set the Windows system proxy while running. |
| `--allow-vpn-bypass` | Disable the VPN guard for this run. |
| `--no-auto-suspend` | Keep running with only one connection. |
| `--replace` | If NetBond is already running, stop it and start this one without asking. |
| `--verbose` | Log which adapter every connection uses (and, in the console, per-adapter rates every 10 s). |

Exit codes of `run` / tray: `0` normal exit, `1` error (bad option, port in use), `2` not started because another
copy is running (declined or could not be stopped).

---

## 6. Configuration

File: `%APPDATA%\NetBond\config.ini`. A commented template is created on first start. One `key=value` per line,
`#` or `;` starts a comment, keys are case-insensitive. Restart NetBond after editing.

> A `config.ini` created by an older version lacks the newer keys in its template; just add them (for example `autoSuspend`).

| Key | Default | Meaning |
|---|---|---|
| `port` | `1080` | Proxy port (127.0.0.1 only). |
| `bypassPrivate` | `true` | Leave LAN / loopback / link-local / CGNAT / multicast traffic to Windows. |
| `vpnGuard` | `true` | Leave traffic alone when Windows routes it through a non-bonded adapter (VPN). |
| `systemProxy` | `false` | Turn the Windows system proxy on at start-up (the tray choice overrides this once used). |
| `autoSuspend` | `true` | Suspend with fewer than 2 connections (the tray choice overrides this once used). |
| `connectTimeoutMs` | `8000` | Per-attempt connect and DNS timeout (500..120000). |
| `calibrateUrl` | Cloudflare 100 MB | URL used by `calibrate` (`http://` or `https://`). |
| `exclude` | (built-in word list) | Extra words that mark an adapter as non-bondable. Comma separated, repeatable. |
| `include` | (empty) | Only use these adapters (exact names). Repeatable. |
| `weight` | (none) | `Name:Mbps`, repeatable. Overrides calibration and link speed. |
| `pin` | (none) | `host.suffix:AdapterName`, repeatable. |

Example:

```ini
port=1080
autoSuspend=true
weight=Ethernet:900
weight=Wi-Fi:300
pin=mybank.com:Ethernet
exclude=my-vm-nic
```

Order of precedence for toggles: command-line option > tray choice (stored in the registry) > `config.ini` > default.

---

## 7. Files, registry and network behaviour

**Files** (all in `%APPDATA%\NetBond`)

| File | Content |
|---|---|
| `config.ini` | Your settings. |
| `calibration.ini` | Speeds measured by `calibrate` (`AdapterName=Mbps`). |
| `netbond.log` | Log; started fresh when it exceeds 1 MB. |

**Registry** (current user only, nothing machine-wide)

| Key | Purpose |
|---|---|
| `HKCU\Software\NetBond` | Remembered tray choices: `SystemProxy`, `AutoSuspend`. |
| `HKCU\Software\NetBond\ProxyBackup` | Your original proxy settings while NetBond owns the proxy; deleted after restore. |
| `HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings` | The Windows proxy that NetBond sets and restores. |
| `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` (`NetBond`) | Only if you tick **Start with Windows**. |

**Network behaviour**

- Listens on `127.0.0.1` only, with an exclusive port (no sharing, no LAN access).
- SOCKS5: `CONNECT` with no authentication. `BIND` and `UDP ASSOCIATE` are refused (reply "command not supported").
- HTTP: `CONNECT` tunnels, and plain `http://` requests. Plain requests are rewritten to origin form, proxy-only
  headers are dropped, and `Connection: close` is forced (one request per tunnel, so every request can pick an adapter).
  WebSocket upgrades keep their headers. `https://` absolute-form requests are rejected.
- Opening the proxy port in a browser shows the status page.
- Host names are resolved by NetBond with the normal system resolver; IPv4 addresses are preferred.
- TCP keep-alive is enabled on both sides; an upstream that finished is given 60 s for the client to finish.
- IPv6 destinations are not bonded and use normal routing.

---

## 8. Limits

- **One connection = one adapter.** A single TCP download is never split across lines. You get the combined speed
  with *several* connections: browsers, download managers (multiple chunks/files), torrents, game launchers,
  multiple apps. Merging a single stream across lines needs a **bonding server on the internet side** (the Speedify /
  OpenMPTCProuter model); no program that only runs on this PC can do that.
- **Adapters must be separate internet lines.** Ethernet and Wi-Fi to the *same router* share one line: nothing to add.
- **Different public IPs.** Connections leave through different lines, so a site can see different IPs during one
  session. Use [pinning](#39-site-pinning).
- **TCP and IPv4 only.** UDP (QUIC/HTTP3, VoIP, most games) is not proxied; IPv6 uses normal routing.
- **Only apps that use the proxy are bonded.** Anything that ignores the Windows proxy and has no proxy setting is not affected.
- **It is a proxy, not a network adapter.** A true virtual adapter needs a signed kernel driver (for example Wintun),
  would conflict with VPN clients and still would not remove the limits above.
- **Full-tunnel VPN = inactive** while the VPN is connected (by design, see the [VPN guard](#37-vpn-guard)).
- **Plain HTTP:** one request per connection; very old servers that ignore `Connection: close` may misbehave.
- Designed for and tested on Windows 11. It uses only Windows 10/11 built-ins (.NET Framework 4.x) and should run on Windows 10.

---

## 9. Troubleshooting

| Symptom | Likely cause and fix |
|---|---|
| Only one adapter is used | (1) The app is not using the proxy: check `http://127.0.0.1:1080/`, the byte counters must grow. (2) Fewer than 2 adapters are usable: run `NetBondCli.exe adapters`. (3) A full-tunnel VPN is connected (log says "VPN guard is ON"). (4) The app opens only one connection. (5) Both adapters share one gateway/line. |
| Status page says `SUSPENDED` | Fewer than 2 usable connections. It resumes automatically (about 10 s after a second one is up), or turn auto-suspend off. |
| An adapter is missing from the list | `NetBondCli.exe adapters` shows the reason (no gateway, down, "looks virtual", ...). Use `include=` with the adapter's exact name to force it in. |
| Windows still points at the proxy after a crash | Start NetBond again, or `NetBondCli.exe unproxy`. |
| "Is another program using port 1080?" | Change `port` in `config.ini` or use `--port`. |
| New copy shows the "already running" popup | By design, see [3.5](#35-replace-an-older-running-copy). Choose Yes to replace. |
| Speed test skipped | The VPN guard refuses to bypass a VPN. Set weights manually. |
| Banking site logs you out | It saw two public IPs. Add a `pin=`. |
| Sites feel slow to start | Check `connectTimeoutMs` and the log for adapters in cooldown. |

Where to look: `%APPDATA%\NetBond\netbond.log`, the status window, and `http://127.0.0.1:1080/`.
Run `NetBondCli.exe run --verbose` to see which adapter every connection uses.

---

## 10. Testing and what has been verified

`NetBondCli.exe selftest` runs **101 checks** with no internet and no admin rights. It uses loopback addresses
(`127.0.0.2`, `127.0.0.3`) as stand-ins for two adapters, so a test server sees which "adapter" each connection really
left from. Registry tests use scratch keys, never your real settings. It covers:

- helpers: private ranges, host:port parsing, header parsing, HTTP request rewriting, WebSocket upgrade handling;
- weighted distribution (3:1 and equal), simultaneous bursts, few long-lived connections with very different speeds;
- fail-over: broken adapter, cooldown, all adapters broken (direct fallback), refused connections not penalised;
- host names, pinning, unresolvable names, plain HTTP forwarding (including request bodies), a real `HttpWebRequest`
  client, the status page, malformed requests;
- 24 MB byte-exact transfer in both directions, per-adapter byte counters, client half-close, no leaked connections;
- speed calibration against a local server;
- Windows proxy backup / restore / crash recovery;
- auto-suspend and resume: debounce, flapping, proxy restore, manual toggles, exit while suspended or active;
- VPN and LAN guard decisions, and real adapter discovery on the current PC.

Also verified by hand on a real PC: forced-interface binding on the real Wi-Fi adapter (correct byte order succeeds,
a wrong one fails), the console and tray builds, the status page, the VPN-guard behaviour under a full-tunnel VPN,
a real start in the suspended state with the real Windows proxy untouched, and the replace-older-copy flow with real
processes (decline, accept, hung instance forced) and with the real popup.

**Not verified:** two real adapters carrying traffic at the same time (only one was available; the logic is covered by
the simulated adapters), the internet speed measurement over HTTPS, a clean replace of an instance running as
administrator, and long-term behaviour over days.

---

## 11. Building and source layout

Requirements: Windows with .NET Framework 4.x (built into Windows 10/11). No SDK, no packages.

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
NetBondCli.exe selftest
```

`build.ps1` compiles `src\*.cs` twice with `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe` (C# 5): once as a
GUI executable (`NetBond.exe`) and once as a console executable with `CONSOLE_BUILD` defined (`NetBondCli.exe`).
Close NetBond before rebuilding, because a running exe cannot be overwritten.

| File | Responsibility |
|---|---|
| `Program.cs` | Entry point, command line, tray/console start-up, crash handler. |
| `Instance.cs` | Single-instance lock, popup/prompt, polite then forced replacement of an older copy. |
| `Core.cs` | Owns adapters, router and proxy; timers; auto-suspend logic; system-proxy state. |
| `Adapters.cs` | Adapter discovery and filtering, weights, live statistics. |
| `Router.cs` | Adapter ranking, forced-interface sockets, fail-over, fault classification, cooldown. |
| `ProxyServer.cs` | SOCKS5 and HTTP/HTTPS proxy, request rewriting, data pumps, status page. |
| `SystemProxy.cs` | Windows proxy set/backup/restore/recovery, remembered preferences, autostart. |
| `Calibrate.cs` | Parallel speed measurement. |
| `Config.cs` | `config.ini` parsing and the template. |
| `Tray.cs` | Tray icon, menu and status window. |
| `Util.cs` | Logging, interop, timeouts, parsing helpers. |
| `SelfTest.cs` | The built-in test suite. |

---

## 12. Security and privacy

- Needs **no administrator rights** and installs no driver or service.
- The proxy listens on **127.0.0.1 only** with an exclusive port. Other computers cannot use it; any program running
  as you on this PC can.
- There is **no telemetry** and no update check. The only traffic NetBond creates itself is the optional speed
  measurement you start, and the connections you route through it.
- The VPN guard exists so NetBond cannot silently route around a corporate VPN.
- Registry changes are limited to your user hive and are reversible (backup is kept until restore).
- It is a transport relay: it does not inspect, modify (apart from the plain-HTTP header rewrite described above) or
  store your traffic. HTTPS stays end-to-end encrypted.

---

## 13. Change history

| Version | Changes |
|---|---|
| 1.0.0 | First release: local SOCKS5 + HTTP/HTTPS proxy, per-connection balancing across adapters (forced interface), automatic adapter detection, fail-over with cooldown, VPN guard, system-proxy toggle with safe restore, speed measurement, site pinning, tray app and console tool, self-test. |
| 1.0.0 (update) | **Scheduler fix:** an idle adapter always gets the next connection, so a few long downloads use all adapters even when speeds differ a lot. |
| 1.0.0 (update) | **Auto-suspend / auto-resume** below 2 connections: restores the Windows proxy, uses normal routing, resumes by itself; tray toggle, `autoSuspend`, `--no-auto-suspend`, status shown in tray, window and status page. |
| 1.0.0 (update) | **Replace an older running copy:** popup (console prompt) asks to stop the older instance and start the new one; polite exit first, forced stop as fallback; `--replace`; options validated before anything is stopped. |
