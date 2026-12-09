// Mobile pairing helpers: runner `p2p` status parsing, runner command-line flags and the
// state shown by the "Show Mobile Pairing QR Code" panel. Pure functions, no vscode import.
// The contract is documented in docs/p2p.md.

export const P2P_STATE_DIR_NAME = ".kanban-p2p";
export const P2P_PAIRING_FILE_NAME = "pairing.json";
export const P2P_CLIENT_KEY_FILE_NAME = "client.key";

export type P2pState = "disabled" | "unavailable" | "connecting" | "reserved" | "error";

export type P2pStatus = {
  enabled: boolean;
  state: P2pState;
  error: string | null;
  peerId: string;
  relays: string[];
  circuitAddrs: string[];
  pairingUri: string;
  connectedClients: number;
  updatedAtUtc: string;
};

const P2P_STATES: readonly P2pState[] = [
  "disabled",
  "unavailable",
  "connecting",
  "reserved",
  "error",
];

function stringList(value: unknown): string[] {
  return Array.isArray(value)
    ? value.filter((item): item is string => typeof item === "string" && item.trim().length > 0)
    : [];
}

/** Validates the `p2p` object from the runner status line or pairing.json. */
export function normalizeP2pStatus(raw: unknown): P2pStatus | null {
  if (!raw || typeof raw !== "object" || Array.isArray(raw)) {
    return null;
  }
  const value = raw as Record<string, unknown>;
  const state = typeof value.state === "string" ? value.state : "";
  if (!(P2P_STATES as readonly string[]).includes(state)) {
    return null;
  }
  const clients = Number(value.connectedClients);
  const pairingUri = typeof value.pairingUri === "string" ? value.pairingUri.trim() : "";
  return {
    enabled: value.enabled !== false,
    state: state as P2pState,
    error: typeof value.error === "string" && value.error.trim() ? value.error.trim() : null,
    peerId: typeof value.peerId === "string" ? value.peerId : "",
    relays: stringList(value.relays),
    circuitAddrs: stringList(value.circuitAddrs),
    pairingUri: pairingUri.startsWith("aikanban://") ? pairingUri : "",
    connectedClients: Number.isFinite(clients) && clients > 0 ? Math.floor(clients) : 0,
    updatedAtUtc: typeof value.updatedAtUtc === "string" ? value.updatedAtUtc : "",
  };
}

export function normalizeRelayList(value: unknown): string[] {
  return stringList(value).map((item) => item.trim());
}

/**
 * Flags appended to the runner command line for the P2P settings. The user's own
 * runner arguments win: when they already mention a P2P flag nothing is added.
 */
export function getP2pRunnerArgs(
  existingArgs: readonly string[],
  enabled: boolean,
  relays: readonly string[]
): string[] {
  const hasP2pFlag = existingArgs.some((arg) => {
    const name = arg.split("=")[0];
    return name === "--p2p-relay" || name === "--no-p2p";
  });
  if (hasP2pFlag) {
    return [];
  }
  if (!enabled) {
    return ["--no-p2p"];
  }
  return relays.flatMap((relay) => ["--p2p-relay", relay]);
}

export type PairingViewKind =
  | "no-relays"
  | "disabled"
  | "not-running"
  | "starting"
  | "unsupported"
  | "restart-needed"
  | "unavailable"
  | "connecting"
  | "reserved"
  | "error";

export type PairingView = {
  kind: PairingViewKind;
  headline: string;
  detail: string;
  status: P2pStatus | null;
  /** The QR payload to show, empty when there is nothing usable. */
  pairingUri: string;
  /** The code comes from pairing.json of a runner that is not running. */
  stale: boolean;
  canStartRunner: boolean;
  /** Setting key to offer an "Open setting" button for. */
  openSetting: string | null;
};

export type PairingViewInput = {
  settingsRelays: readonly string[];
  settingsEnabled: boolean;
  runnerRunning: boolean;
  runnerLaunching: boolean;
  /** `p2p` object from the live runner status endpoint. */
  runnerStatus: P2pStatus | null;
  /** `p2p` object read from .kanban-p2p/pairing.json, the only source of the pairing URI. */
  fileStatus: P2pStatus | null;
};

export function buildPairingView(input: PairingViewInput): PairingView {
  const base = {
    status: null,
    pairingUri: "",
    stale: false,
    canStartRunner: false,
    openSetting: null as string | null,
  };

  if (!input.runnerRunning) {
    const file = input.fileStatus;
    const configured = input.settingsRelays.length > 0 || (file?.relays.length ?? 0) > 0;
    if (!input.settingsEnabled) {
      return {
        ...base,
        kind: "disabled",
        headline: "Mobile access is disabled",
        detail: "kanban.p2p.enabled is false. Enable it to pair a phone.",
        openSetting: "kanban.p2p.enabled",
      };
    }
    if (!configured) {
      return {
        ...base,
        kind: "no-relays",
        headline: "No relay configured",
        detail:
          "Add the relay's multiaddr (including /p2p/<peer id>) to kanban.p2p.relays, then start the runner.",
        openSetting: "kanban.p2p.relays",
      };
    }
    if (input.runnerLaunching) {
      return {
        ...base,
        kind: "starting",
        headline: "Runner is starting",
        detail: "Waiting for the runner's status endpoint.",
        status: file,
        pairingUri: file?.pairingUri ?? "",
        stale: Boolean(file?.pairingUri),
      };
    }
    return {
      ...base,
      kind: "not-running",
      headline: "Runner is not running",
      detail: file?.pairingUri
        ? "The code below is from the last run and stays valid. Start the runner so the phone can connect."
        : "Start the runner for this board to create the pairing code.",
      status: file,
      pairingUri: file?.pairingUri ?? "",
      stale: Boolean(file?.pairingUri),
      canStartRunner: true,
    };
  }

  const status = input.runnerStatus;
  if (!status) {
    return {
      ...base,
      kind: "unsupported",
      headline: "This runner does not report mobile pairing",
      detail:
        'Use "AI Kanban: Replace Runner with Bundled Version", then restart the runner.',
    };
  }

  if (status.state === "disabled") {
    if (!input.settingsEnabled) {
      return {
        ...base,
        kind: "disabled",
        headline: "Mobile access is disabled",
        detail: "kanban.p2p.enabled is false. Enable it and restart the runner.",
        status,
        openSetting: "kanban.p2p.enabled",
      };
    }
    if (input.settingsRelays.length === 0) {
      return {
        ...base,
        kind: "no-relays",
        headline: "No relay configured",
        detail:
          "Add the relay's multiaddr (including /p2p/<peer id>) to kanban.p2p.relays, then restart the runner.",
        status,
        openSetting: "kanban.p2p.relays",
      };
    }
    return {
      ...base,
      kind: "restart-needed",
      headline: "Restart the runner to use the configured relays",
      detail: "The running runner was started without P2P. Stop it and start it again.",
      status,
    };
  }

  // The status endpoint is unauthenticated and never carries the pairing URI (it embeds the client key);
  // it comes only from the user-private pairing.json, and only when that file belongs to this runner.
  const file = input.fileStatus;
  const pairingUri = file && file.peerId && file.peerId === status.peerId ? file.pairingUri : "";
  const withCode = { ...base, status, pairingUri };
  switch (status.state) {
    case "unavailable":
      return {
        ...withCode,
        kind: "unavailable",
        headline: "libp2p is not installed for the runner",
        detail: status.error ?? "Run: pip install libp2p",
      };
    case "reserved":
      return {
        ...withCode,
        kind: "reserved",
        headline: "Ready to pair",
        detail: "Scan the code with the AI Kanban mobile app.",
      };
    case "error":
      return {
        ...withCode,
        kind: "error",
        headline: "Relay connection failed",
        detail: status.error ?? "The runner keeps retrying.",
      };
    default:
      return {
        ...withCode,
        kind: "connecting",
        headline: "Connecting to the relay",
        detail: pairingUri
          ? "The code can be scanned now; the phone connects once the relay reservation succeeds."
          : "Waiting for the runner to reserve a slot on the relay.",
      };
  }
}
