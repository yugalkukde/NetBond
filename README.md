# NetBond

Spreads your internet connections across **all** your adapters (Ethernet, Wi-Fi, USB tethering, ...) so that
the total throughput of several connections approaches the **sum** of the adapters' speeds.

## Use it

1. Build once (no SDK needed, uses the compiler that ships with Windows):
   `powershell -ExecutionPolicy Bypass -File build.ps1`
2. Double-click **NetBond.exe**. It lives in the system tray (green "N"). No admin rights needed.
3. Right-click the tray icon, tick **Use as Windows system proxy**. Browsers and most apps now use it.
   (Or point an app at `127.0.0.1:1080` yourself - SOCKS5 and HTTP/HTTPS share that one port.)
4. Optional: **Measure adapter speeds...** so faster adapters get proportionally more connections, and
   **Start with Windows** to run it in the background at every sign-in.

`NetBondCli.exe` is the same program with a console: `run`, `adapters`, `calibrate`, `probe`, `unproxy`, `selftest`.
Settings: `%APPDATA%\NetBond\config.ini` (template is created on first start). Log: `%APPDATA%\NetBond\netbond.log`.

## How it works

A local proxy accepts every connection and opens the outgoing socket **pinned to one physical adapter**
(source address + `IP_UNICAST_IF`, so Windows cannot reroute it). The adapter is chosen per connection:
least loaded relative to its weight (measured/configured Mbps, current throughput and open connections).
Adapters are auto-detected every 5 s (plug in / unplug is handled), virtual/VPN/Bluetooth adapters are ignored,
failing adapters are skipped for 30 s, and if every adapter fails Windows' normal routing is used.

## Starting a second copy

Only one NetBond runs per Windows sign-in. If you start another (new version, or by accident) it detects the
running one and shows a popup (the console build asks `[y/N]`) naming the process, PID, start time and path:
**Yes** stops the older one and starts this one, **No** leaves the older one running and exits.
The older one is asked to exit cleanly first (it restores your Windows proxy settings); only if it does not
react within 8 s (a hung instance, or a build from before this feature) is it stopped forcefully.
`--replace` skips the question (for scripts and shortcuts). If the older copy runs as administrator or in another
Windows session it cannot be stopped; you get a message telling you to close it from its tray icon.

## Auto-suspend (on by default)

With fewer than 2 internet connections up (for example Ethernet unplugged) there is nothing to combine, so NetBond
**suspends itself**: the Windows proxy is restored to its previous settings and new connections use normal Windows
routing (connections already open keep running). When a second connection comes up it **resumes by itself** and
re-applies the system proxy if you had it switched on. A change needs two consecutive checks (about 10 s, the
adapter list is re-scanned every 5 s) so a flapping Wi-Fi does not toggle it; at start-up it decides immediately.
The tray tooltip says "paused", the status window and `http://127.0.0.1:1080/` show the mode.
Turn it off with the tray item **Auto-suspend when only one connection**, `autoSuspend=false` in `config.ini`, or
`--no-auto-suspend`. Your own "Use as Windows system proxy" choice is remembered across suspend/resume.

## What it cannot do (please read)

* **One connection still uses one adapter.** A single TCP download stays on one line. You get the combined
  speed when there are several connections: browsers, download managers, speed tests, torrents, game
  launchers, multiple apps. Merging *one* stream across lines needs a bonding server on the internet side
  (the Speedify / OpenMPTCProuter model); no program on this PC alone can do that.
* **Adapters must be separate internet lines.** Ethernet + Wi-Fi to the *same router* share one line, so
  there is nothing to add. NetBond warns when two adapters use the same gateway; `calibrate` also reports it.
* **Different public IPs.** Connections leave through different lines, so a website can see different IPs for
  one session. Pin such sites to one adapter with `pin=site.com:AdapterName` in `config.ini`.
* **TCP only, IPv4 only.** UDP (QUIC/HTTP3, VoIP, games) is not proxied; IPv6 destinations use normal routing.
  Apps that ignore the Windows proxy setting (some games, VPN clients) are not affected.
* It is a proxy, not a kernel network adapter. A true virtual adapter needs a signed driver (e.g. Wintun) and
  would conflict with VPNs; it also would not remove the limits above.

## VPN safety

If Windows routes a destination through a VPN (a *full-tunnel* VPN routes the whole internet through it),
NetBond **leaves that traffic alone** (`vpnGuard=true`, default). Forcing it out of Wi-Fi/Ethernet would bypass
the VPN, which may break company policy. On a full-tunnel VPN bonding therefore stays inactive until you
disconnect the VPN. `vpnGuard=false` / `--allow-vpn-bypass` overrides this at your own responsibility.
LAN, loopback and link-local destinations are always left to Windows (`bypassPrivate=true`).

## Safety net for the Windows proxy setting

The previous proxy settings (including a PAC script) are saved and restored when you untick the option or exit.
After a crash or kill, simply start NetBond again, or run `NetBondCli.exe unproxy`.
The proxy listens on `127.0.0.1` only; other computers cannot use it.

## Tests

`NetBondCli.exe selftest` runs ~100 checks with no internet or admin rights: weighted distribution, simultaneous
bursts, fail-over, refused connections, pinning, HTTP rewriting, 24 MB byte-exact transfer, half-close, speed
calibration, registry backup/restore, auto-suspend/resume and the VPN/LAN guard.
