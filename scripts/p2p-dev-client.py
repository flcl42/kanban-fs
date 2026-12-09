"""Development client for the runner's /ai-kanban/rpc/1.0.0 protocol over a circuit relay.

Usage:
    python scripts/p2p-dev-client.py --board D:\\board hello
    python scripts/p2p-dev-client.py --pairing-uri "aikanban://pair?..." board
    python scripts/p2p-dev-client.py --board D:\\board call card.move '{"id": "backlog/a.md", "toColumn": "doing"}'
    python scripts/p2p-dev-client.py --board D:\\board watch
    python scripts/p2p-dev-client.py --board D:\\board scenario

Requires `pip install libp2p==0.8.3` (use a virtual environment). `--board` reads the pairing URI
from <board>/.kanban-p2p/pairing.json. The client dials the relay over TCP, opens
/libp2p/circuit/relay/0.2.0/hop, sends CONNECT for the runner peer id, upgrades the relayed stream
with Noise + Yamux, and opens /ai-kanban/rpc/1.0.0 with the identity from the pairing URI `k`.
`scenario` exercises hello, board.get, card.create, card.move, card.comment, and board.changed on a
throwaway card and removes nothing; use it only on a test board.
"""

from __future__ import annotations

import argparse
import base64
import itertools
import json
import logging
import os
import sys
from urllib.parse import parse_qs, urlsplit

import multiaddr
import trio

from libp2p import new_host
from libp2p.connection_types import ConnectionType
from libp2p.crypto.ed25519 import Ed25519PrivateKey
from libp2p.crypto.keys import KeyPair
from libp2p.crypto.x25519 import create_new_key_pair as create_x25519_key_pair
from libp2p.network.connection.raw_connection import RawConnection
from libp2p.peer.id import ID
from libp2p.peer.peerinfo import PeerInfo
from libp2p.relay.circuit_v2.pb.circuit_pb2 import HopMessage, PeerId
from libp2p.relay.circuit_v2.utils import read_delimited_msg, write_delimited_msg
from libp2p.security.noise.transport import PROTOCOL_ID as NOISE_PROTOCOL_ID
from libp2p.security.noise.transport import Transport as NoiseTransport
from libp2p.stream_muxer.yamux.yamux import PROTOCOL_ID as YAMUX_PROTOCOL_ID
from libp2p.stream_muxer.yamux.yamux import Yamux

RPC_PROTOCOL = "/ai-kanban/rpc/1.0.0"
HOP_PROTOCOL = "/libp2p/circuit/relay/0.2.0/hop"
MAX_MESSAGE_BYTES = 8 * 1024 * 1024


def parse_pairing_uri(uri: str) -> dict[str, object]:
    parts = urlsplit(uri)
    if parts.scheme != "aikanban" or parts.netloc != "pair":
        raise SystemExit(f"Not an aikanban://pair URI: {uri}")
    query = parse_qs(parts.query, keep_blank_values=True)
    key = query["k"][0]
    return {
        "version": query.get("v", ["1"])[0],
        "name": query.get("n", [""])[0],
        "peer": query["p"][0],
        "addrs": query.get("a", []),
        "key": base64.urlsafe_b64decode(key + "=" * (-len(key) % 4)),
    }


def key_pair_from_protobuf(data: bytes) -> KeyPair:
    # py-libp2p's Ed25519PrivateKey.from_bytes wants the 32-byte seed, while the key files
    # (like go-libp2p and dotnet-libp2p) carry Data = seed || public key.
    if data[:3] != b"\x08\x01\x12" or len(data) < 4 + 32:
        raise SystemExit("client key is not a libp2p Ed25519 PrivateKey")
    private_key = Ed25519PrivateKey.from_bytes(data[4:36])
    return KeyPair(private_key, private_key.get_public_key())


def encode_uvarint(value: int) -> bytes:
    output = bytearray()
    while True:
        byte = value & 0x7F
        value >>= 7
        output.append(byte | (0x80 if value else 0))
        if not value:
            return bytes(output)


class RpcClient:
    def __init__(self, stream) -> None:
        self.stream = stream
        self.ids = itertools.count(1)
        self.pending: dict[int, trio.MemorySendChannel] = {}
        self.events_send, self.events = trio.open_memory_channel(100)
        self.write_lock = trio.Lock()

    async def run_reader(self) -> None:
        buffer = bytearray()
        while True:
            try:
                data = await self.stream.read(65536)
            except Exception:
                break
            if not data:
                break
            buffer.extend(data)
            while True:
                value, shift, used = 0, 0, 0
                for used, byte in enumerate(buffer, 1):
                    value |= (byte & 0x7F) << shift
                    shift += 7
                    if not byte & 0x80:
                        break
                else:
                    used = 0
                if not used or len(buffer) < used + value:
                    break
                if value > MAX_MESSAGE_BYTES:
                    raise RuntimeError("oversized RPC message")
                message = json.loads(bytes(buffer[used:used + value]).decode("utf-8"))
                del buffer[:used + value]
                if "event" in message:
                    await self.events_send.send(message)
                elif message.get("id") in self.pending:
                    await self.pending.pop(message["id"]).send(message)
        await self.events_send.aclose()

    async def call(self, method: str, params: dict | None = None, timeout: float = 20.0) -> dict:
        request_id = next(self.ids)
        send, receive = trio.open_memory_channel(1)
        self.pending[request_id] = send
        payload = json.dumps({"id": request_id, "method": method, "params": params or {}}).encode("utf-8")
        async with self.write_lock:
            await self.stream.write(encode_uvarint(len(payload)) + payload)
        with trio.fail_after(timeout):
            return await receive.receive()


async def open_circuit(host, circuit_addr: str, runner: ID):
    relay_part = circuit_addr.split("/p2p-circuit")[0]
    relay_ma = multiaddr.Multiaddr(relay_part)
    relay_id = ID.from_base58(relay_ma.get_peer_id())
    transport_ma = relay_ma.decapsulate(multiaddr.Multiaddr(f"/p2p/{relay_id.to_base58()}"))
    await host.connect(PeerInfo(relay_id, [transport_ma]))
    hop = await host.new_stream(relay_id, [HOP_PROTOCOL])
    await write_delimited_msg(hop, HopMessage(type=HopMessage.CONNECT, peer=PeerId(id=runner.to_bytes())))
    response = await read_delimited_msg(hop, HopMessage)
    if response.type != HopMessage.STATUS or response.status != 100:
        await hop.close()
        raise RuntimeError(f"relay CONNECT failed with status {response.status}")
    if response.HasField("limit"):
        print(f"# relay circuit limit: duration={response.limit.duration} data={response.limit.data}", file=sys.stderr)
    raw = RawConnection(
        stream=hop, initiator=True, connection_type=ConnectionType.RELAYED,
        addresses=[multiaddr.Multiaddr(circuit_addr)],
    )
    await host.upgrade_outbound_connection(raw, runner)


def expect_result(response: dict, label: str) -> object:
    if "error" in response:
        raise AssertionError(f"{label} failed: {response['error']}")
    return response["result"]


async def wait_for_change(client: RpcClient, timeout: float = 10.0) -> dict:
    with trio.fail_after(timeout):
        while True:
            event = await client.events.receive()
            if event.get("event") == "board.changed":
                return event


async def scenario(client: RpcClient) -> None:
    hello = expect_result(await client.call("hello", {"client": "p2p-dev-client/1.0"}), "hello")
    print("hello", json.dumps(hello))
    board = expect_result(await client.call("board.get"), "board.get")
    print("board", board["name"], [(column["id"], len(column["cards"])) for column in board["columns"]])
    column_ids = [column["id"] for column in board["columns"]]
    created = expect_result(
        await client.call("card.create", {
            "column": "new" if "new" in column_ids else column_ids[0],
            "title": "P2P scenario card", "description": "Created by p2p-dev-client.", "tags": ["manual"],
        }),
        "card.create",
    )
    print("created", created["id"])
    event = await wait_for_change(client)
    print("event", json.dumps(event))
    moved = expect_result(await client.call("card.move", {"id": created["id"], "toColumn": "blocked", "index": 0}), "card.move")
    print("moved", moved["id"])
    event = await wait_for_change(client)
    print("event", json.dumps(event))
    board = expect_result(await client.call("board.get"), "board.get")
    blocked = next(column for column in board["columns"] if column["id"] == "blocked")
    assert blocked["cards"][0]["id"] == moved["id"], "moved card should be first in blocked"
    commented = expect_result(
        await client.call("card.comment", {"id": moved["id"], "text": "Reply from the dev client."}), "card.comment"
    )
    assert commented["column"] == "backlog", commented["column"]
    assert "### Reply (mobile, " in commented["comments"], commented["comments"]
    print("commented", commented["id"])
    event = await wait_for_change(client)
    print("event", json.dumps(event))
    card = expect_result(await client.call("card.get", {"id": commented["id"]}), "card.get")
    assert "Reply from the dev client." in card["markdown"]
    log = expect_result(await client.call("card.log", {"id": commented["id"]}), "card.log")
    print("log", json.dumps(log)[:200])
    unknown = await client.call("nope")
    assert unknown["error"]["code"] == "unsupported", unknown
    print("SCENARIO OK")


async def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--board", help="board root; reads .kanban-p2p/pairing.json")
    parser.add_argument("--pairing-uri")
    parser.add_argument("--key-file", help="override the client key (raw libp2p PrivateKey bytes)")
    parser.add_argument("--verbose", action="store_true")
    parser.add_argument("command", choices=["hello", "board", "call", "watch", "scenario"])
    parser.add_argument("method", nargs="?")
    parser.add_argument("params", nargs="?", default="{}")
    args = parser.parse_args()
    logging.basicConfig(level=logging.DEBUG if args.verbose else logging.CRITICAL)

    uri = args.pairing_uri
    if not uri and args.board:
        with open(os.path.join(args.board, ".kanban-p2p", "pairing.json"), encoding="utf-8") as handle:
            uri = json.load(handle).get("pairingUri")
    if not uri:
        raise SystemExit("Pass --pairing-uri or --board with a pairing.json that has a pairingUri.")
    pairing = parse_pairing_uri(uri)
    key_bytes = open(args.key_file, "rb").read() if args.key_file else pairing["key"]
    key_pair = key_pair_from_protobuf(key_bytes)
    runner = ID.from_base58(pairing["peer"])

    noise = NoiseTransport(key_pair, noise_privkey=create_x25519_key_pair().private_key)
    host = new_host(key_pair=key_pair, sec_opt={NOISE_PROTOCOL_ID: noise}, muxer_opt={YAMUX_PROTOCOL_ID: Yamux})
    async with host.run(listen_addrs=[]):
        last_error = None
        for address in pairing["addrs"]:
            if "/tcp/" not in address:
                continue
            try:
                with trio.fail_after(20):
                    await open_circuit(host, address, runner)
                break
            except Exception as exc:  # try the next relay address
                last_error = exc
                print(f"# {address}: {exc!r}", file=sys.stderr)
        else:
            raise SystemExit(f"Could not reach the runner through any relay: {last_error!r}")
        stream = await host.new_stream(runner, [RPC_PROTOCOL])
        client = RpcClient(stream)
        async with trio.open_nursery() as nursery:
            nursery.start_soon(client.run_reader)
            if args.command == "hello":
                print(json.dumps(await client.call("hello", {"client": "p2p-dev-client/1.0"}), indent=2))
            elif args.command == "board":
                print(json.dumps(await client.call("board.get"), indent=2))
            elif args.command == "call":
                print(json.dumps(await client.call(args.method, json.loads(args.params)), indent=2))
            elif args.command == "watch":
                async for event in client.events:
                    print(json.dumps(event), flush=True)
            else:
                await scenario(client)
            nursery.cancel_scope.cancel()


if __name__ == "__main__":
    try:
        trio.run(main)
    except KeyboardInterrupt:
        sys.exit(0)
