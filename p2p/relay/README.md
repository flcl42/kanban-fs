# AI Kanban relay

Run the relay on a host the Python runner and the mobile app can reach. The relay uses .NET 10 and listens on TCP and QUIC v1 by default.

From the repository root, replace `203.0.113.7` with the relay's reachable IP address and run the following command.

```powershell
dotnet run --project p2p/relay/Kanban.P2P.Relay -- --announce /ip4/203.0.113.7/tcp/4001 --announce /ip4/203.0.113.7/udp/4001/quic-v1
```

Allow inbound **TCP 4001** for the runner and for mobile devices using TCP. Allow inbound **UDP 4001** for QUIC. If the relay is behind NAT, forward the corresponding TCP and UDP ports to the relay host. On Windows, run these commands from an elevated PowerShell session to allow the default ports through Windows Firewall.

```powershell
New-NetFirewallRule -DisplayName 'AI Kanban relay TCP' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 4001
New-NetFirewallRule -DisplayName 'AI Kanban relay QUIC' -Direction Inbound -Action Allow -Protocol UDP -LocalPort 4001
```

If the host has no .NET QUIC support, start a TCP-only listener.

```powershell
dotnet run --project p2p/relay/Kanban.P2P.Relay -- --listen /ip4/0.0.0.0/tcp/4001 --announce /ip4/203.0.113.7/tcp/4001
```

Each line printed at startup is a full relay multiaddr ending in `/p2p/<peer id>`. Open VS Code Settings, search for `kanban.p2p.relays`, and paste each complete line as a separate entry. Restart the runner if it is already running. Once the runner is reserved, use **AI Kanban: Show Mobile Pairing QR Code** to connect the mobile app.

## Options

| Option | Default | Purpose |
| --- | --- | --- |
| `--listen <multiaddr>` | `/ip4/0.0.0.0/tcp/4001` and `/ip4/0.0.0.0/udp/4001/quic-v1` | Bind address. Repeat to listen on multiple addresses. |
| `--announce <multiaddr>` | Bound addresses | Public address to print and include in reservations. Repeat for multiple addresses. Use it when clients reach the relay through a public IP, DNS name, or port forwarding. |
| `--key-file <path>` | `%APPDATA%/ai-kanban-relay/relay.key` on Windows, `~/.config/ai-kanban-relay/relay.key` elsewhere | Persisted libp2p Ed25519 key. Keep it across restarts to preserve the peer id in VS Code. |
| `--max-reservations <count>` | `128` | Maximum number of active runner reservations. |
| `--reservation-ttl-seconds <seconds>` | `3600` | How long a reservation lasts before the runner must refresh it. |
| `--limit-duration-seconds <seconds>` | `0` | Maximum lifetime of an established circuit. Zero means unlimited. |
| `--limit-data-bytes <bytes>` | `0` | Maximum bytes per direction on an established circuit. Zero means unlimited. |
