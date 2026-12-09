"""Development circuit relay v2 (hop) peer built on py-libp2p.

Usage:
    python scripts/p2p-dev-relay.py [--host 127.0.0.1] [--port 4001] [--key-file relay.key]

Requires `pip install libp2p==0.8.3` (use a virtual environment). The relay grants
reservations and circuits with effectively unlimited duration and data, prints its
multiaddr on the first stdout line as `RELAY_ADDR <multiaddr>`, and runs until Ctrl+C.
It is meant for local interop testing of runner.py, the C# client and the mobile app.
"""

from __future__ import annotations

import argparse
import logging
import os
import sys

import multiaddr
import trio

from libp2p import create_yamux_muxer_option, new_host
from libp2p.crypto.ed25519 import Ed25519PrivateKey
from libp2p.crypto.keys import KeyPair
from libp2p.crypto.x25519 import create_new_key_pair as create_x25519_key_pair
from libp2p.relay.circuit_v2.protocol import CircuitV2Protocol
from libp2p.relay.circuit_v2.resources import RelayLimits
from libp2p.security.noise.transport import PROTOCOL_ID as NOISE_PROTOCOL_ID
from libp2p.security.noise.transport import Transport as NoiseTransport
from libp2p.tools.anyio_service import background_trio_service

UNLIMITED_SECONDS = 10 * 365 * 24 * 3600
UNLIMITED_BYTES = 1 << 62


def load_or_create_key(path: str | None) -> KeyPair:
    seed = None
    if path and os.path.exists(path):
        data = open(path, "rb").read()
        # libp2p protobuf PrivateKey: 08 01 12 <len> <seed || public key>.
        if len(data) < 36 or data[:2] != b"\x08\x01" or data[2] != 0x12:
            raise SystemExit(f"{path} is not an Ed25519 libp2p PrivateKey")
        seed = data[4:36]
    private_key = Ed25519PrivateKey.from_bytes(seed) if seed else Ed25519PrivateKey.new()
    public_key = private_key.get_public_key()
    if path and seed is None:
        payload = private_key.to_bytes() + public_key.to_bytes()
        with open(path, "wb") as handle:
            handle.write(b"\x08\x01\x12" + bytes([len(payload)]) + payload)
    return KeyPair(private_key, public_key)


async def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=4001)
    parser.add_argument("--key-file", default=None)
    parser.add_argument("--verbose", action="store_true")
    args = parser.parse_args()
    logging.basicConfig(level=logging.DEBUG if args.verbose else logging.WARNING)

    key_pair = load_or_create_key(args.key_file)
    noise = NoiseTransport(key_pair, noise_privkey=create_x25519_key_pair().private_key)
    listen = multiaddr.Multiaddr(f"/ip4/{args.host}/tcp/{args.port}")
    host = new_host(
        key_pair=key_pair,
        sec_opt={NOISE_PROTOCOL_ID: noise},
        muxer_opt=create_yamux_muxer_option(),
        listen_addrs=[listen],
    )
    limits = RelayLimits(
        duration=UNLIMITED_SECONDS,
        data=UNLIMITED_BYTES,
        max_circuit_conns=64,
        max_reservations=64,
    )
    relay = CircuitV2Protocol(host, limits=limits, allow_hop=True)
    async with host.run(listen_addrs=[listen]):
        async with background_trio_service(relay):
            await relay.event_started.wait()
            for address in host.get_addrs():
                print(f"RELAY_ADDR {address}", flush=True)
            await trio.sleep_forever()


if __name__ == "__main__":
    try:
        trio.run(main)
    except KeyboardInterrupt:
        sys.exit(0)
