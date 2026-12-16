"""Steam Machine Remote - Decky backend.

Wake a SteamOS machine (Wake-on-LAN), put it to sleep and show whether it's
awake, from the Steam Deck's Quick Access menu.

Requires passwordless SSH from the Deck to the machine (an SSH key or
Tailscale SSH), plus a sudo rule there that allows `systemctl suspend` without
a password (see the README). Sleeping and detection are single commands sent
over SSH; nothing is installed on the machine. Waking only works on the home
network, because Wake-on-LAN packets don't cross the internet or VPNs.
"""
import asyncio
import ipaddress
import json
import os
import socket
import time

import decky

SETTINGS_FILE = os.path.join(decky.DECKY_PLUGIN_SETTINGS_DIR, "settings.json")
DEFAULTS = {
    "name": "Steam Machine",
    "user": "deck",
    "home_address": "",       # IP or name on the home network, e.g. steammachine.local or 192.168.x.x
    "vpn_address": "",        # optional: its address on your VPN (Tailscale, ZeroTier, WireGuard...)
    "mac": "",                # filled in by Detect
    "ssh_key": "",            # optional private key file; empty = SSH's defaults/config
}
SSH_PORT = 22                 # also used to check whether it's awake
WAKE_RESEND = 5               # seconds between Wake-on-LAN packets while waiting

# Run on the machine over SSH. Kept in sync with windows/Remote.cs.
# The sleep rule only works if no later sudo rule overrides it (sudo uses the
# last match, and SteamOS's "%wheel ALL=(ALL) ALL" lives in sudoers.d/wheel), so
# check the rules in order: the NOPASSWD suspend entry must come after any
# "... ALL" entry.
SLEEP_RULE_CHECK = ("sudo -n -l 2>/dev/null | awk '/NOPASSWD: *\\/usr\\/bin\\/systemctl suspend *$/ {ok=1; next} "
                    "/\\) ALL *$/ {ok=0} END {exit !ok}'")
# Sleep runs in the foreground (SteamOS kills an SSH session's background jobs
# when it disconnects). `systemctl suspend` returns as soon as the suspend is
# queued; the caller then waits for the machine to stop answering.
SLEEP_CMD = (SLEEP_RULE_CHECK + " || { echo 'sleep rule missing or overridden: see the README' >&2; exit 3; }; "
             "sudo -n systemctl suspend")
# Detect: name, MAC and IPv4 of the default-route interface, the first VPN
# address (Tailscale, then ZeroTier/WireGuard/tun/tap/Nebula interfaces),
# whether that interface is Wi-Fi, and whether the sleep rule is in place.
DETECT_CMD = ("i=$(ip -4 route show default | sed -n 's/.* dev \\([^ ]*\\).*/\\1/p' | head -n1); "
              "echo name=$(cat /proc/sys/kernel/hostname); "
              "echo iface=$i; "
              "echo mac=$(cat /sys/class/net/$i/address); "
              "echo home_ip=$(ip -4 -o addr show dev $i | sed -n 's/.* inet \\([0-9.]*\\).*/\\1/p' | head -n1); "
              "for d in tailscale0 $(ls /sys/class/net | grep -E '^(zt|wg|tun|tap|nebula)'); do a=$(ip -4 -o addr show dev $d 2>/dev/null | sed -n 's/.* inet \\([0-9.]*\\).*/\\1/p' | head -n1); if [ ${#a} -gt 0 ]; then echo vpn_iface=$d; echo vpn_ip=$a; break; fi; done; "
              "if [ -d /sys/class/net/$i/wireless ]; then echo wired=no; else echo wired=yes; fi; "
              "if " + SLEEP_RULE_CHECK + "; then echo sleep_ready=yes; else echo sleep_ready=no; fi")


def load_settings():
    s = dict(DEFAULTS)
    try:
        with open(SETTINGS_FILE) as f:
            saved = json.load(f)
        if saved.get("tailscale_address") and not saved.get("vpn_address"):   # 1.0.0 name
            saved["vpn_address"] = saved["tailscale_address"]
        s.update({k: v for k, v in saved.items() if k in DEFAULTS})
    except (OSError, ValueError):
        pass
    return s


def save_settings(s):
    os.makedirs(os.path.dirname(SETTINGS_FILE), exist_ok=True)
    tmp = SETTINGS_FILE + ".tmp"
    with open(tmp, "w") as f:
        json.dump(s, f, indent=2)
    os.replace(tmp, SETTINGS_FILE)


# ---------- network ----------

async def resolve4(host):
    """IPv4 address of host, or None (quickly, so .local names don't stall us)."""
    if not host:
        return None
    try:
        return str(ipaddress.IPv4Address(host))
    except ValueError:
        pass
    try:
        infos = await asyncio.wait_for(
            asyncio.get_running_loop().getaddrinfo(host, None, family=socket.AF_INET), 2)
        return infos[0][4][0] if infos else None
    except (OSError, asyncio.TimeoutError):
        return None


async def local_networks():
    """IPv4 networks this Deck is directly on (not loopback, not single-address VPN links like Tailscale's /32)."""
    proc = await asyncio.create_subprocess_exec(
        "ip", "-4", "-o", "addr", "show", stdout=asyncio.subprocess.PIPE)
    out, _ = await proc.communicate()
    nets = []
    for line in out.decode().splitlines():
        parts = line.split()
        if len(parts) > 3 and parts[2] == "inet" and parts[1] != "lo":
            net = ipaddress.IPv4Interface(parts[3]).network
            if net.prefixlen < 32:
                nets.append(net)
    return nets


async def at_home(s):
    """(home IP, True) if this Deck is on the same network as the machine's home address."""
    ip = await resolve4(s["home_address"])
    if not ip:
        return None, False
    addr = ipaddress.IPv4Address(ip)
    return ip, any(addr in n for n in await local_networks())


async def reachable(host, timeout=0.8):
    if not host:
        return False
    try:
        _, w = await asyncio.wait_for(asyncio.open_connection(host, SSH_PORT), timeout)
        w.close()
        return True
    except ConnectionRefusedError:
        return True                      # up, just not accepting on that port
    except (OSError, asyncio.TimeoutError):
        return False


async def find_route(s):
    """Where it answers now: ('home', ip) / ('vpn', addr) / (None, None)."""
    home_ip, home = await at_home(s)
    checks = []
    if home:
        checks.append(("home", home_ip))
    if s["vpn_address"]:
        checks.append(("vpn", s["vpn_address"]))
    results = await asyncio.gather(*(reachable(h) for _, h in checks))
    for (via, host), ok in zip(checks, results):
        if ok:
            return via, host
    return None, None


def magic_packet(mac):
    raw = bytes.fromhex(mac.replace(":", "").replace("-", ""))
    if len(raw) != 6:
        raise ValueError("bad MAC address")
    return b"\xff" * 6 + raw * 16


def send_magic(mac, home_ip, nets):
    pkt = magic_packet(mac)
    targets = {"255.255.255.255", home_ip}
    addr = ipaddress.IPv4Address(home_ip)
    targets.update(str(n.broadcast_address) for n in nets if addr in n)
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
    try:
        for dst in targets:
            for port in (9, 7):
                try:
                    s.sendto(pkt, (dst, port))
                except OSError:
                    pass
    finally:
        s.close()


# ---------- ssh ----------

async def start_ssh(s, host, remote_cmd):
    cmd = ["ssh", "-o", "BatchMode=yes", "-o", "ConnectTimeout=5",
           "-o", "StrictHostKeyChecking=accept-new",
           "-o", "ServerAliveInterval=2", "-o", "ServerAliveCountMax=2"]
    if s["ssh_key"]:
        cmd += ["-i", os.path.expanduser(s["ssh_key"]), "-o", "IdentitiesOnly=yes"]
    cmd += [f"{s['user']}@{host}", remote_cmd]
    return await asyncio.create_subprocess_exec(
        *cmd, stdin=asyncio.subprocess.DEVNULL, stdout=asyncio.subprocess.PIPE,
        stderr=asyncio.subprocess.PIPE)


async def ssh(s, host, remote_cmd, timeout=20):
    """Run remote_cmd on host; returns (exit code, stdout, stderr)."""
    proc = await start_ssh(s, host, remote_cmd)
    try:
        out, err = await asyncio.wait_for(proc.communicate(), timeout)
    except asyncio.TimeoutError:
        proc.kill()
        return 124, "", "timed out"
    return proc.returncode, out.decode(errors="replace").strip(), err.decode(errors="replace").strip()


def last_line(text, fallback):
    lines = [l for l in text.splitlines() if l.strip()]
    return lines[-1] if lines else fallback


class Plugin:
    async def get_settings(self):
        return load_settings()

    async def set_settings(self, values):
        s = load_settings()
        s.update({k: str(v).strip() for k, v in values.items() if k in DEFAULTS})
        save_settings(s)
        return s

    async def status(self):
        """state: awake / asleep / unconfigured; via: home / vpn;
        wake: direct / none (why in wake_reason: away / no_mac)."""
        s = load_settings()
        if not s["home_address"] and not s["vpn_address"]:
            return {"state": "unconfigured", "name": s["name"]}
        _, home = await at_home(s)
        via, _ = await find_route(s)
        wake, reason = "none", None
        if not home:
            reason = "away"
        elif not s["mac"]:
            reason = "no_mac"
        else:
            wake = "direct"
        return {"state": "awake" if via else "asleep", "via": via, "at_home": home,
                "wake": wake, "wake_reason": reason, "name": s["name"]}

    async def wake(self, timeout=60):
        s = load_settings()
        home_ip, home = await at_home(s)
        if (await find_route(s))[0]:
            return {"ok": True, "already": True}
        # Wake routes, tried in order. A relay (e.g. a Raspberry Pi at home
        # reached over a VPN) would be added here as a second route.
        if not home:
            return {"ok": False, "reason": "away"}
        if not s["mac"]:
            return {"ok": False, "reason": "no_mac"}
        nets = await local_networks()
        t0, last = time.monotonic(), -WAKE_RESEND
        while time.monotonic() - t0 < timeout:
            if time.monotonic() - last >= WAKE_RESEND:
                send_magic(s["mac"], home_ip, nets)
                last = time.monotonic()
            if (await find_route(s))[0]:
                secs = round(time.monotonic() - t0)
                decky.logger.info(f"awake after {secs} s")
                return {"ok": True, "seconds": secs}
            await asyncio.sleep(0.5)
        return {"ok": False, "reason": "timeout"}

    async def sleep(self, timeout=30):
        s = load_settings()
        via, host = await find_route(s)
        if not via:
            return {"ok": True, "already": True}
        proc = await start_ssh(s, host, SLEEP_CMD)
        t0 = time.monotonic()
        try:
            while time.monotonic() - t0 < timeout:
                try:
                    code = await asyncio.wait_for(proc.wait(), 1)
                except asyncio.TimeoutError:
                    code = None
                if not (await find_route(s))[0]:
                    return {"ok": True, "seconds": round(time.monotonic() - t0)}
                if code not in (None, 0):   # an error while it's still awake: it failed
                    err = (await proc.stderr.read()).decode(errors="replace").strip()
                    decky.logger.error(f"sleep failed ({code}): {err}")
                    return {"ok": False, "reason": last_line(err, f"ssh exit {code}")}
            return {"ok": False, "reason": "still awake"}
        finally:
            if proc.returncode is None:
                proc.kill()
                await proc.wait()

    async def detect(self):
        """Ask the machine (over SSH) for its MAC and addresses, and save them."""
        s = load_settings()
        via, host = await find_route(s)
        if not via:
            return {"ok": False, "reason": "It isn't answering. Wake it and try again."}
        code, out, err = await ssh(s, host, DETECT_CMD)
        if code != 0:
            return {"ok": False, "reason": last_line(err or out, f"ssh exit {code}")}
        info = dict(l.split("=", 1) for l in out.splitlines() if "=" in l)
        if info.get("mac"):
            s["mac"] = info["mac"]
        if info.get("home_ip") and not s["home_address"]:
            s["home_address"] = info["home_ip"]
        if info.get("vpn_ip") and not s["vpn_address"]:
            s["vpn_address"] = info["vpn_ip"]
        save_settings(s)
        return {"ok": True, "info": info, "settings": s}

    async def _main(self):
        decky.logger.info("Steam Machine Remote loaded")

    async def _unload(self):
        pass
