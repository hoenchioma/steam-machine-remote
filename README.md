# Steam Machine Remote

A small hobby project to wake my Steam Machine up, and put it back to sleep, from my
Steam Deck or my Windows laptop, and to see at a glance whether it's on.

## Why I made this

I stream games from my Steam Machine to my Steam Deck and laptop with Steam Link. The
Steam Machine sleeps when it's idle, which is great, except that every session started
with walking over to press its power button, and ended with it staying on until the idle
timer kicked in. Wake-on-LAN tools exist, but none of them showed me whether the thing was
actually awake, or told me that waking it from outside the house was never going to work.

So I wrote this: a Decky plugin for the Steam Deck and a tray app for Windows, both doing
the same three things, plus a warning when you're away from home.

```
 Steam Deck (Decky plugin) ─┐   Wake-on-LAN (home network only)   ┌─────────────────┐
                            ├───────────────────────────────────► │  Steam Machine  │
 Windows PC (tray app) ─────┘   SSH: sleep + detect (LAN or VPN)  │  (any SteamOS)  │
                                                                  └─────────────────┘
```

It's built for my own setup, so expect some rough edges. Issues and PRs are welcome.

## What it does

- **Wake** the Steam Machine with a Wake-on-LAN packet, and wait until it answers.
- **Sleep** it remotely: `sudo systemctl suspend` over SSH, which turns the display and
  TV off the same way Steam's power menu does.
- **Live status:** awake on the home network, awake over your VPN, or asleep/off.
- **Knows when waking can't work.** Wake-on-LAN only works on the same network as the
  Steam Machine. When you're away and connected over a VPN (e.g.
  [Tailscale](https://tailscale.com), [ZeroTier](https://www.zerotier.com) or WireGuard),
  it says so: you can still put it to sleep, but you can't wake it.
- **Detect** fills in the MAC address and addresses for you, over SSH, while it's awake.
- Nothing is installed on the Steam Machine: sleeping and detecting are single commands
  sent over SSH. The only setup there is SSH itself and one sudo rule.

## Before you start: secure your SSH

This uses SSH to tell the Steam Machine to sleep, so the Steam Machine has to accept SSH
logins. That's a real door into your machine, so please lock it properly:

- **Use a strong password** for the `deck` user. It's also the `sudo` password, so anyone
  who guesses it owns the machine.
- **Never forward port 22 on your router.** Keep SSH reachable only from your home network
  and, if you use one, your VPN (Tailscale etc.).
- **Use SSH keys** (or Tailscale SSH) for the apps, and protect the devices holding them:
  anyone with the key can log in as `deck`.
- The sudo rule below allows exactly one command, `systemctl suspend`, without a password.
  It doesn't loosen anything else.
- The apps trust the Steam Machine's SSH host key the first time they connect
  (`StrictHostKeyChecking=accept-new`), like answering "yes" to SSH's first-time prompt.

If any of that sounds uncomfortable, skip the sleep part: waking and status don't need SSH.

## Setup

You need a SteamOS machine (Steam Machine, or a PC running SteamOS) on **Ethernet**, plus
a Steam Deck with [Decky Loader](https://decky.xyz) and/or a Windows 10/11 PC.

### 1. Steam Machine: Wake-on-LAN

In Desktop Mode, open Konsole and make sure the wired connection wakes on magic packets
(replace the name with yours from `nmcli connection show`):

```bash
nmcli -g 802-3-ethernet.wake-on-lan connection show "Wired connection 1"   # should say: magic
sudo nmcli connection modify "Wired connection 1" 802-3-ethernet.wake-on-lan magic
```

Some machines also need Wake-on-LAN enabled in the firmware (BIOS/UEFI) settings.

### 2. Steam Machine: SSH

The apps need **passwordless SSH** to the Steam Machine: an SSH key, Tailscale SSH, or
anything else that lets `ssh deck@<steam-machine>` log in without asking.

In Konsole on the Steam Machine, set a password (if you haven't) and turn SSH on:

```bash
passwd                              # skip if deck already has a password
sudo systemctl enable --now sshd
```

Then give each device that will use the apps a key. On the **Steam Deck** (Konsole, Desktop Mode):

```bash
ssh-keygen -t ed25519 -f ~/.ssh/steam-machine -N ""
ssh-copy-id -i ~/.ssh/steam-machine deck@<steam-machine-ip>
```

On **Windows** (PowerShell; Windows has no `ssh-copy-id`, so this appends the key by hand):

```powershell
ssh-keygen -t ed25519 -f $HOME\.ssh\steam-machine -N '""'
type $HOME\.ssh\steam-machine.pub | ssh deck@<steam-machine-ip> "mkdir -p ~/.ssh && cat >> ~/.ssh/authorized_keys"
```

Check it works without a password: `ssh -i <key> deck@<steam-machine-ip> true`.

### 3. Steam Machine: allow remote sleep

Putting the machine to sleep over SSH needs root, so this adds one sudo rule that lets
`deck` run exactly `systemctl suspend` without a password. Do it **either** way:

**From your PC** (uses the key from step 2; type the `deck` password when sudo asks):

```powershell
ssh -t -i $HOME\.ssh\steam-machine deck@<steam-machine-ip> "echo 'deck ALL=(root) NOPASSWD: /usr/bin/systemctl suspend' | sudo EDITOR=tee visudo -f /etc/sudoers.d/zz-steam-machine-remote"
```

**Or on the Steam Machine itself** (Desktop Mode, Konsole):

```bash
echo 'deck ALL=(root) NOPASSWD: /usr/bin/systemctl suspend' | sudo EDITOR=tee visudo -f /etc/sudoers.d/zz-steam-machine-remote
```

`visudo` checks the rule before saving it, so a typo can't break `sudo`. The rule lives in
its own file and survives SteamOS updates. The `zz-` in the name matters: sudo reads
`/etc/sudoers.d/` alphabetically and the **last** matching rule wins, and SteamOS's own
`wheel` file ("deck may run anything, with a password") would otherwise override it. Check it with `sudo -l` (look for
`NOPASSWD: /usr/bin/systemctl suspend`); remove it with
`sudo rm /etc/sudoers.d/zz-steam-machine-remote`.

### 3b. Steam Machine (optional): wol-guard

If your Steam Machine is connected to a TV with HDMI-CEC, it may wake up and go straight
back to sleep: on resume SteamOS tries to turn the TV on, and if the TV doesn't answer (it's
off, you're streaming from another room) and *"TV can put the device to sleep"* is on, SteamOS
takes that as "the TV went to standby" and suspends again.

wol-guard fixes that without turning the setting off for good: after each network wake it
switches the setting off for 60 seconds, then back on. It's a tiny user service in your home
folder (no sudo). Install it on the Steam Machine (Konsole in Desktop Mode, or over SSH):

```bash
curl -fsSL https://github.com/hoenchioma/steam-machine-remote/releases/latest/download/install-wol-guard.sh | bash
```

It finds the wired network card itself (`--nic <name>` to choose; `--hold <secs>` to change
the 60 s). Running it again updates it. Check it with `journalctl --user -u wol-guard -f`:
after a network wake you'll see `network wake: TV can't put it to sleep for 60s`. Remove it
with the same command plus `-s -- --uninstall`. If you'd rather read it first, grab
[`steamos/install-wol-guard.sh`](steamos/install-wol-guard.sh) and run `bash install-wol-guard.sh`.

### 4a. Steam Deck: the Decky plugin

It isn't on the Decky store, so install it from its release:

1. Quick Access (**···**) → Decky → ⚙ Settings → turn on **Developer mode**.
2. Developer → **Install Plugin from URL**, and paste:
   `https://github.com/hoenchioma/steam-machine-remote/releases/latest/download/steam-machine-remote.zip`
3. Open **Steam Machine Remote** in the Quick Access menu, scroll to **Settings** and fill in
   the **home address** (and its VPN address if you use one, and the SSH key file if you
   made one, e.g. `/home/deck/.ssh/steam-machine`).
4. With the Steam Machine awake, press **Detect**. It fills in the MAC address and tells
   you if anything is missing (e.g. the sleep rule).

### 4b. Windows: the tray app

Download and run `SteamMachineRemote-Setup.exe` from the
[releases page](https://github.com/hoenchioma/steam-machine-remote/releases/latest). It
installs for your user only (no admin rights), adds a Start menu entry and starts with
Windows. It isn't code-signed, so SmartScreen will complain: *More info → Run anyway*.
There's also a portable `SteamMachineRemote.exe` if you don't want to install anything.

On first start it opens Settings: fill in the same things as above (the key is e.g.
`C:\Users\<you>\.ssh\steam-machine`), press **Detect**, then **Save**. Running a newer
`SteamMachineRemote-Setup.exe` later updates it and keeps your settings.

## Using it

**Deck:** Quick Access → Steam Machine Remote shows its state and a **Wake** or **Sleep** button.

**Windows:** the tray icon shows the state; click it for **Wake**, **Sleep** and Settings.

| Icon / status | Meaning |
|---|---|
| green, *Awake (home network)* | On, and you're on its network |
| green, *Awake (over VPN)* | On, reached over your VPN: you can sleep it |
| grey, *Asleep or off* | You're on its network, so **Wake** works |
| grey outline, *Unreachable* | You're away from home (or it's off): you can't wake it from here |
| orange | Not set up yet |
| blue | Waking / going to sleep |

## Things I've run into

- **"Away from home" while at home?** The home address has to be on the same network as
  you. Use its IP (*Settings → Internet* on the Steam Machine) rather than a `.local` name if
  name lookups are flaky.
- **Wakes up and goes straight back to sleep:** HDMI-CEC. If "TV can put the device to sleep"
  is on and the TV is off, SteamOS may treat that as "TV in standby" and suspend again.
  Install wol-guard (setup step 3b).
- **Detect says the sleep rule is missing:** redo step 3, then check with `sudo -l`.
- **Wi-Fi:** Wake-on-LAN usually only works over Ethernet; Detect warns if it's on Wi-Fi.
- **Another network with the same address range** (e.g. a friend's `192.168.1.x`) looks
  like home, so Wake is offered; it just times out with "No answer after 60 s".
- **ZeroTier bridged into your home LAN** gives you an address in the home range even when
  away, so the apps treat you as home, and Wake actually works (bridging carries broadcasts).
  VPNs that only *route* to your LAN (e.g. a Tailscale subnet router) don't, so you're "away".

## Planned

- **Wake relay:** an always-on device at home (e.g. a Raspberry Pi) that you reach over
  your VPN and that sends the Wake-on-LAN packet on your behalf, so waking works from
  anywhere. The apps already try wake routes in order, so it will slot in as a second route.

## Uninstalling

- **Deck:** Decky → Settings → Plugins → Steam Machine Remote → Uninstall.
- **Windows:** *Settings → Apps → Installed apps → Steam Machine Remote → Uninstall*
  (it asks whether to delete your settings too). For the portable exe, untick
  *Start with Windows* in its menu and delete it and `%APPDATA%\SteamMachineRemote`.
- **Steam Machine:** `sudo rm /etc/sudoers.d/zz-steam-machine-remote`, and remove the apps'
  keys from `~/.ssh/authorized_keys`. If you installed wol-guard, run its installer with
  `--uninstall` (see step 3b).

## How it works

- **Status:** a TCP connection to the Steam Machine's SSH port (22) on its home address
  (only when you're on that network) and its VPN address. Any answer, even a refusal,
  means it's awake. The apps don't care which VPN it is: the VPN address is just a second
  address to try.
- **At home?** The home address falls inside one of this device's own network ranges
  (single-address VPN links, like Tailscale's, don't count). A `.local` home address is
  looked up with mDNS, which only works on the local network, so away from home it simply
  doesn't resolve.
- **Wake:** a Wake-on-LAN magic packet (6 × `FF`, then the MAC 16 times) to the network's
  broadcast address, `255.255.255.255` and the machine's IP, on UDP ports 9 and 7, resent
  every 5 s until it answers (60 s max).
- **Sleep:** `ssh deck@<machine> 'sudo -n systemctl suspend'`, then wait until it stops
  answering. It runs in the foreground on purpose: SteamOS kills an SSH session's
  background jobs when it disconnects. Gamescope and SteamOS's HDMI-CEC service hook into
  system suspend, so the display and TV go off just like from Steam's power menu.
- **Detect:** one command over SSH that prints the hostname, MAC and IP of the
  default-route interface, the first VPN address it finds (Tailscale, then ZeroTier
  `zt*`, WireGuard `wg*`, `tun*`/`tap*` and Nebula interfaces), whether it's Wi-Fi, and whether the sleep rule
  is in effect (`sudo -n -l`, checking that no later "ALL" rule overrides it).

The plugin (`main.py`, `src/`) and the tray app (`windows/`) share no code but use the same
commands; keep them in sync when changing one.

## Building it yourself

- **Decky plugin:** needs Node.js 18+ and pnpm 9. `bash scripts/package-plugin.sh` builds
  `out/steam-machine-remote.zip`, ready for *Install Plugin from URL/ZIP*.
- **Windows app:** `powershell -ExecutionPolicy Bypass -File windows\build.ps1` builds
  `SteamMachineRemote.exe` and the installer `SteamMachineRemote-Setup.exe` in `windows\dist`.
  It uses the C# compiler that ships with Windows, so no Visual Studio needed.
- Releases are built by GitHub Actions (`.github/workflows/release.yml`) when a `v*` tag is pushed.

## Credits & license

The plugin uses [Decky Loader](https://github.com/SteamDeckHomebrew/decky-loader)'s
`@decky/ui`, `@decky/api` and `@decky/rollup`, and its layout follows the
[decky-plugin-template](https://github.com/SteamDeckHomebrew/decky-plugin-template).
Steam Machine Remote is GPL-3.0, see [LICENSE](LICENSE). Not affiliated with Valve or Steam.
