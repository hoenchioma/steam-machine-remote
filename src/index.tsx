import {
  ButtonItem,
  Field,
  PanelSection,
  PanelSectionRow,
  TextField,
  staticClasses,
} from "@decky/ui";
import { callable, definePlugin, toaster } from "@decky/api";
import { useEffect, useRef, useState } from "react";
import { FaPowerOff } from "react-icons/fa";

type Settings = {
  name: string;
  user: string;
  home_address: string;
  tailscale_address: string;
  mac: string;
  ssh_key: string;
};
type Status = {
  state: "awake" | "asleep" | "unconfigured";
  via?: "home" | "tailscale" | null;
  at_home?: boolean;
  wake?: "direct" | "none";
  wake_reason?: "away" | "no_mac" | null;
  name: string;
};
type Result = {
  ok: boolean;
  seconds?: number;
  already?: boolean;
  reason?: string;
  info?: Record<string, string>;
  settings?: Settings;
};
type Action = "wake" | "sleep";

const getSettings = callable<[], Settings>("get_settings");
const setSettings = callable<[values: Partial<Settings>], Settings>("set_settings");
const getStatus = callable<[], Status>("status");
const wake = callable<[timeout: number], Result>("wake");
const sleep = callable<[timeout: number], Result>("sleep");
const detect = callable<[], Result>("detect");

const WAKE_TIMEOUT = 60;
const SLEEP_TIMEOUT = 30;

// Wake/sleep run in the backend; their state lives at module level so closing
// and reopening the Quick Access menu still shows progress and the toast fires.
let busy: Action | null = null;
const listeners = new Set<() => void>();
const notify = () => listeners.forEach((l) => l());

function reasonText(reason?: string): string {
  if (reason === "away") return "You're away from its home network, so it can't be woken from here.";
  if (reason === "no_mac") return "Its MAC address isn't known yet: press Detect while it's awake.";
  if (reason === "timeout") return `No answer after ${WAKE_TIMEOUT} s. Is it plugged in and on Ethernet?`;
  return reason ?? "Something went wrong.";
}

function run(action: Action, name: string) {
  if (busy) return;
  busy = action;
  const call = action === "wake" ? wake(WAKE_TIMEOUT) : sleep(SLEEP_TIMEOUT);
  call
    .catch((e): Result => ({ ok: false, reason: String(e) }))
    .then((r) => {
      let body: string;
      if (action === "wake") body = r.ok ? (r.already ? "It's already awake." : `Awake after ${r.seconds} s.`) : reasonText(r.reason);
      else body = r.ok ? (r.already ? "It's already asleep." : "It's asleep.") : `Couldn't put it to sleep: ${r.reason}`;
      toaster.toast({ title: name, body });
    })
    .finally(() => {
      busy = null;
      notify();
    });
  notify();
}

function stateText(s: Status | null, action: Action | null): string {
  if (action === "wake") return "Waking...";
  if (action === "sleep") return "Going to sleep...";
  if (!s) return "Checking...";
  if (s.state === "unconfigured") return "Not set up yet (see Settings below)";
  if (s.state === "awake") return s.via === "tailscale" ? "Awake (over Tailscale)" : "Awake (home network)";
  return s.at_home ? "Asleep or off" : "Unreachable (asleep, off, or no Tailscale)";
}

function wakeText(s: Status | null): string | null {
  if (!s || s.state === "unconfigured") return null;
  if (s.wake === "direct") return "Can wake it from here (home network)";
  if (s.wake_reason === "no_mac") return "Can't wake yet: press Detect while it's awake";
  return "Away from home: can put it to sleep over Tailscale, but can't wake it";
}

function StatusPanel() {
  const [status, setStatus] = useState<Status | null>(null);
  const [action, setAction] = useState<Action | null>(busy);

  useEffect(() => {
    let alive = true;
    const refresh = () => {
      setAction(busy);
      if (busy) return;
      getStatus()
        .then((s) => alive && !busy && setStatus(s))
        .catch(() => alive && setStatus(null));
    };
    listeners.add(refresh);
    refresh();
    const timer = setInterval(refresh, 4000);
    return () => {
      alive = false;
      listeners.delete(refresh);
      clearInterval(timer);
    };
  }, []);

  const name = status?.name ?? "Steam Machine";
  const awake = status?.state === "awake";
  const hint = wakeText(status);
  return (
    <PanelSection>
      <PanelSectionRow>
        <Field label={name} focusable={false}>
          {stateText(status, action)}
        </Field>
      </PanelSectionRow>
      {hint && (
        <PanelSectionRow>
          <Field description={hint} focusable={false} />
        </PanelSectionRow>
      )}
      {status && status.state !== "unconfigured" && (
        <PanelSectionRow>
          {(awake && action !== "wake") || action === "sleep" ? (
            <ButtonItem layout="below" disabled={action !== null} onClick={() => run("sleep", name)}>
              {action === "sleep" ? "Going to sleep..." : `Sleep ${name}`}
            </ButtonItem>
          ) : (
            <ButtonItem
              layout="below"
              disabled={action !== null || status.wake !== "direct"}
              onClick={() => run("wake", name)}
            >
              {action === "wake" ? "Waking..." : `Wake ${name}`}
            </ButtonItem>
          )}
        </PanelSectionRow>
      )}
    </PanelSection>
  );
}

const FIELDS: { key: keyof Settings; label: string; description: string }[] = [
  { key: "name", label: "Name", description: "Shown in this panel" },
  { key: "home_address", label: "Home address", description: "IP or name on your home network, e.g. steammachine.local or 192.168.x.x" },
  { key: "tailscale_address", label: "Tailscale address", description: "Optional: lets it sleep and show status when you're away" },
  { key: "user", label: "SSH user", description: "Needs passwordless SSH (a key or Tailscale SSH)" },
  { key: "ssh_key", label: "SSH key file", description: "Optional, e.g. /home/deck/.ssh/id_ed25519" },
  { key: "mac", label: "MAC address", description: "Filled in by Detect; needed to wake it" },
];

function SettingsPanel() {
  const [settings, setLocal] = useState<Settings | null>(null);
  const [detecting, setDetecting] = useState(false);
  const [sleepReady, setSleepReady] = useState<boolean | null>(null);
  const saveTimer = useRef<number | undefined>(undefined);
  const latest = useRef<Settings | null>(null);
  latest.current = settings;

  useEffect(() => {
    getSettings().then(setLocal);
    return () => window.clearTimeout(saveTimer.current);
  }, []);

  if (!settings) return null;

  const change = (key: keyof Settings, value: string) => {
    const next = { ...(latest.current ?? settings), [key]: value };
    latest.current = next;
    setLocal(next);
    window.clearTimeout(saveTimer.current);
    saveTimer.current = window.setTimeout(() => {
      if (latest.current) setSettings(latest.current).then(notify);
    }, 600);
  };

  const runDetect = async () => {
    setDetecting(true);
    try {
      const r = await detect();
      if (r.ok && r.settings && r.info) {
        setLocal(r.settings);
        setSleepReady(r.info.sleep_ready === "yes");
        const wired = r.info.wired === "no" ? " It's on Wi-Fi: Wake-on-LAN usually needs Ethernet." : "";
        toaster.toast({ title: "Detect", body: `Found ${r.info.name} (${r.info.mac}).${wired}` });
        notify();
      } else {
        toaster.toast({ title: "Detect", body: r.reason ?? "Failed" });
      }
    } finally {
      setDetecting(false);
    }
  };

  return (
    <PanelSection title="Settings">
      {FIELDS.map((f) => (
        <PanelSectionRow key={f.key}>
          <TextField
            label={f.label}
            description={f.description}
            value={settings[f.key]}
            onChange={(e) => change(f.key, e.target.value)}
          />
        </PanelSectionRow>
      ))}
      <PanelSectionRow>
        <ButtonItem layout="below" disabled={detecting} onClick={runDetect}
          description="Asks it over SSH for its MAC and addresses (it must be awake)">
          {detecting ? "Detecting..." : "Detect"}
        </ButtonItem>
      </PanelSectionRow>
      {sleepReady === false && (
        <PanelSectionRow>
          <Field
            description="Sleep needs a one-time sudo rule on it that allows `systemctl suspend` without a password. See the README for the command."
            focusable={false}
          />
        </PanelSectionRow>
      )}
    </PanelSection>
  );
}

export default definePlugin(() => ({
  name: "Steam Machine Remote",
  titleView: <div className={staticClasses.Title}>Steam Machine Remote</div>,
  content: (
    <>
      <StatusPanel />
      <SettingsPanel />
    </>
  ),
  icon: <FaPowerOff />,
}));
