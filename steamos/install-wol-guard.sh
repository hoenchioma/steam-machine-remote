#!/bin/bash
# wol-guard installer for SteamOS (Steam Machine, or a PC running SteamOS).
#
# Problem it fixes: you wake the machine over the network, it comes up for a few
# seconds, then goes straight back to sleep. On resume SteamOS's HDMI-CEC service
# tries to wake the TV; if the TV doesn't answer (it's off, you're streaming from
# another room) and "TV can put the device to sleep" is on, SteamOS takes that as
# "TV went to standby" and suspends again.
#
# wol-guard keeps that setting, but switches it off for a short while (60 s by
# default) after each network wake, then switches it back on. It's a small user
# service in your home folder: no sudo, nothing outside your home folder.
#
#   Install / update (Konsole in Desktop Mode, or over SSH):
#     curl -fsSL https://github.com/hoenchioma/steam-machine-remote/releases/latest/download/install-wol-guard.sh | bash
#   Uninstall:
#     curl -fsSL https://github.com/hoenchioma/steam-machine-remote/releases/latest/download/install-wol-guard.sh | bash -s -- --uninstall
#   Options (install):  --nic <name>   network card to watch (default: auto-detect)
#                       --hold <secs>  how long to hold the setting off (default: 60)
set -euo pipefail

DIR="$HOME/.local/share/wol-guard"
SCRIPT="$DIR/wol-guard.sh"
UNIT_DIR="$HOME/.config/systemd/user"
UNIT="$UNIT_DIR/wol-guard.service"
SYS_NET=${WOL_GUARD_SYS_NET:-/sys/class/net}   # overridable for testing

say() { printf '\033[1m==> %s\033[0m\n' "$*"; }
die() { printf 'wol-guard: %s\n' "$*" >&2; exit 1; }

NIC="" HOLD=60 ACTION=install
while [ $# -gt 0 ]; do
    case "$1" in
        --uninstall) ACTION=uninstall ;;
        --nic) NIC=${2:?--nic needs a name}; shift ;;
        --hold) HOLD=${2:?--hold needs seconds}; shift ;;
        -h|--help) sed -n '2,20p' "$0" 2>/dev/null || true; exit 0 ;;
        *) die "unknown option: $1" ;;
    esac
    shift
done

if [ "$ACTION" = uninstall ]; then
    say "Removing wol-guard"
    # Stopping it restores the CEC setting if it was holding it off.
    systemctl --user disable --now wol-guard.service 2>/dev/null || true
    rm -f "$UNIT" "$SCRIPT"
    rmdir "$DIR" 2>/dev/null || true
    systemctl --user daemon-reload
    say "Done."
    exit 0
fi

command -v systemctl >/dev/null || die "systemd is required"
command -v steamosctl >/dev/null || die "steamosctl not found: this is for SteamOS"
steamosctl get-hdmi-cec-suspend-device >/dev/null 2>&1 \
    || die "this machine has no HDMI-CEC 'TV can put the device to sleep' setting, so there's nothing to guard"
case "$HOLD" in ''|*[!0-9]*) die "--hold must be a number of seconds" ;; esac

# The network card to watch: the one Wake-on-LAN arrives on. Prefer the
# default-route interface if it's wired, else the first wired interface that's up.
wired() { [ -e "$SYS_NET/$1/device" ] && [ ! -d "$SYS_NET/$1/wireless" ]; }
if [ -z "$NIC" ]; then
    def=$(ip -4 route show default 2>/dev/null | sed -n 's/.* dev \([^ ]*\).*/\1/p' | head -n1)
    if [ -n "$def" ] && wired "$def"; then
        NIC=$def
    else
        for d in "$SYS_NET"/*; do
            d=${d##*/}
            if wired "$d" && [ "$(cat "$SYS_NET/$d/operstate" 2>/dev/null)" = up ]; then NIC=$d; break; fi
        done
    fi
    [ -n "$NIC" ] || die "no wired network card found (Wake-on-LAN needs Ethernet); pass --nic <name>"
fi
[ -e "$SYS_NET/$NIC/device/power/wakeup_active_count" ] \
    || die "$NIC has no wakeup counter ($SYS_NET/$NIC/device/power/wakeup_active_count)"

say "Installing wol-guard (watching $NIC, hold ${HOLD}s)"
mkdir -p "$DIR" "$UNIT_DIR"

cat > "$SCRIPT.new" <<'EOF'
#!/bin/bash
# wol-guard: after the network card wakes this SteamOS machine (Wake-on-LAN),
# stop HDMI-CEC from putting it straight back to sleep.
# Installed by install-wol-guard.sh from
# https://github.com/hoenchioma/steam-machine-remote
#
# Why: on resume cecd tries to wake the TV; if the TV doesn't answer (it's off,
# you're away) cecd treats that as "TV in standby" and suspends again, because
# "TV can put the device to sleep" (allow_standby) is on. We keep that setting,
# but switch it off for HOLD seconds after a network wake, then switch it back.
HOLD=${HOLD:-60}
NIC=${NIC:?set NIC to the network card to watch (the installer does this)}
COUNT=${COUNT:-/sys/class/net/$NIC/device/power/wakeup_active_count}
STATE=${STATE:-$HOME/.local/state/wol-guard.held}   # exists only while we've turned it off

mkdir -p "${STATE%/*}"

restore() {
    if [ -e "$STATE" ]; then
        if steamosctl set-hdmi-cec-suspend-device true; then
            rm -f "$STATE"
            echo "restored: the TV can put this machine to sleep again"
        fi
    fi
}
trap 'restore; exit 0' TERM INT

restore            # in case we were stopped or rebooted while holding
read -r last < "$COUNT"
until=0
exec 3<> <(:)      # an fd that never has data, so `read -t` works as a fork-free sleep
echo "watching $NIC network wakes (hold ${HOLD}s)"

while :; do
    n=; read -r n < "$COUNT" 2>/dev/null
    printf -v now '%(%s)T' -1
    if [ -n "$n" ] && [ "$n" != "$last" ]; then
        last=$n
        case "$(steamosctl get-hdmi-cec-suspend-device 2>/dev/null)" in
            *true*)
                touch "$STATE"
                steamosctl set-hdmi-cec-suspend-device false
                echo "network wake: TV can't put it to sleep for ${HOLD}s" ;;
            *)
                [ -e "$STATE" ] && echo "network wake: extending hold" ;;
        esac
        [ -e "$STATE" ] && until=$(( now + HOLD ))
    fi
    if [ -e "$STATE" ] && [ "$now" -ge "$until" ]; then
        restore
    fi
    read -r -t 1 -u 3 || true
done
EOF
chmod +x "$SCRIPT.new"
mv -f "$SCRIPT.new" "$SCRIPT"

cat > "$UNIT" <<EOF
[Unit]
Description=Keep this SteamOS machine awake for a while after Wake-on-LAN (wol-guard)
After=steamos-manager.service

[Service]
Environment=NIC=$NIC
Environment=HOLD=$HOLD
ExecStart=%h/.local/share/wol-guard/wol-guard.sh
Restart=on-failure
RestartSec=5

[Install]
WantedBy=default.target
EOF

systemctl --user daemon-reload
systemctl --user enable wol-guard.service >/dev/null 2>&1
systemctl --user restart wol-guard.service   # (re)start with the new script and settings
sleep 1
if systemctl --user is-active --quiet wol-guard.service; then
    say "wol-guard is running."
    echo "    Check it:   journalctl --user -u wol-guard -f"
    echo "    After a network wake you should see: network wake: TV can't put it to sleep for ${HOLD}s"
    echo "    Uninstall:  this script with --uninstall"
else
    die "the service didn't start; see: journalctl --user -u wol-guard"
fi
