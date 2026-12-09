const assert = require("assert/strict");
const {
  buildPairingView,
  getP2pRunnerArgs,
  normalizeP2pStatus,
  normalizeRelayList,
} = require("../out/p2p-pairing.js");

const RELAY_A = "/ip4/203.0.113.7/tcp/4001/p2p/12D3KooWRelayA";
const RELAY_B = "/ip4/203.0.113.8/tcp/4001/p2p/12D3KooWRelayB";

// Runner command line
assert.deepEqual(getP2pRunnerArgs(["runner.py"], true, []), []);
assert.deepEqual(getP2pRunnerArgs(["runner.py"], true, [RELAY_A, RELAY_B]), [
  "--p2p-relay", RELAY_A, "--p2p-relay", RELAY_B,
]);
assert.deepEqual(getP2pRunnerArgs(["runner.py"], false, [RELAY_A]), ["--no-p2p"]);
assert.deepEqual(getP2pRunnerArgs(["runner.py", "--no-p2p"], true, [RELAY_A]), []);
assert.deepEqual(getP2pRunnerArgs(["runner.py", "--p2p-relay", RELAY_B], false, [RELAY_A]), []);
assert.deepEqual(getP2pRunnerArgs(["runner.py", `--p2p-relay=${RELAY_B}`], true, [RELAY_A]), []);
assert.deepEqual(normalizeRelayList([` ${RELAY_A} `, "", 5, null, RELAY_B]), [RELAY_A, RELAY_B]);
assert.deepEqual(normalizeRelayList("nope"), []);

// Status parsing
const raw = {
  enabled: true,
  state: "reserved",
  error: null,
  peerId: "12D3KooWRunner",
  relays: [RELAY_A],
  circuitAddrs: [`${RELAY_A}/p2p-circuit/p2p/12D3KooWRunner`],
  pairingUri: "aikanban://pair?v=1&n=board&p=12D3KooWRunner&a=x&k=y",
  connectedClients: 2,
  updatedAtUtc: "2026-12-04T10:00:00Z",
};
const status = normalizeP2pStatus(raw);
assert.equal(status.state, "reserved");
assert.equal(status.connectedClients, 2);
assert.equal(status.pairingUri, raw.pairingUri);
assert.equal(normalizeP2pStatus(null), null);
assert.equal(normalizeP2pStatus({ state: "bogus" }), null);
assert.equal(normalizeP2pStatus({ ...raw, pairingUri: "https://evil.example/" }).pairingUri, "");
assert.equal(normalizeP2pStatus({ ...raw, connectedClients: -3 }).connectedClients, 0);
assert.equal(normalizeP2pStatus({ ...raw, state: "error", error: " boom " }).error, "boom");

// Panel states
const base = {
  settingsRelays: [RELAY_A],
  settingsEnabled: true,
  runnerRunning: true,
  runnerLaunching: false,
  runnerStatus: status,
  fileStatus: null,
};
const view = (overrides) => buildPairingView({ ...base, ...overrides });

assert.equal(view({}).kind, "reserved");
// The live status line never supplies the URI; it comes only from pairing.json of the same runner.
const liveStatus = { ...status, pairingUri: "" };
assert.equal(view({ runnerStatus: liveStatus }).pairingUri, "");
assert.equal(view({ runnerStatus: liveStatus, fileStatus: status }).pairingUri, raw.pairingUri);
assert.equal(view({ runnerStatus: status, fileStatus: null }).pairingUri, "");
assert.equal(
  view({ runnerStatus: liveStatus, fileStatus: { ...status, peerId: "12D3KooWOther" } }).pairingUri,
  ""
);
assert.equal(view({ runnerStatus: { ...status, state: "connecting" } }).kind, "connecting");
assert.equal(view({ runnerStatus: { ...status, state: "error", error: "dial failed" } }).detail, "dial failed");
const unavailable = view({
  runnerStatus: { ...status, state: "unavailable", error: "libp2p is not installed: pip install libp2p" },
});
assert.equal(unavailable.kind, "unavailable");
assert.match(unavailable.detail, /pip install libp2p/);
assert.equal(view({ runnerStatus: null }).kind, "unsupported");

const disabledRunner = { ...status, state: "disabled", pairingUri: "" };
assert.equal(view({ runnerStatus: disabledRunner, settingsRelays: [] }).kind, "no-relays");
assert.equal(view({ runnerStatus: disabledRunner, settingsRelays: [] }).openSetting, "kanban.p2p.relays");
assert.equal(view({ runnerStatus: disabledRunner, settingsEnabled: false }).kind, "disabled");
assert.equal(view({ runnerStatus: disabledRunner }).kind, "restart-needed");

const stopped = { runnerRunning: false, runnerStatus: null };
assert.equal(view({ ...stopped, settingsRelays: [] }).kind, "no-relays");
assert.equal(view({ ...stopped, settingsEnabled: false }).kind, "disabled");
const notRunning = view(stopped);
assert.equal(notRunning.kind, "not-running");
assert.equal(notRunning.canStartRunner, true);
assert.equal(notRunning.pairingUri, "");
const staleView = view({ ...stopped, fileStatus: status });
assert.equal(staleView.kind, "not-running");
assert.equal(staleView.stale, true);
assert.equal(staleView.pairingUri, raw.pairingUri);
assert.equal(view({ ...stopped, runnerLaunching: true }).kind, "starting");
assert.equal(view({ ...stopped, runnerLaunching: true }).canStartRunner, false);

console.log("p2p pairing tests passed");
