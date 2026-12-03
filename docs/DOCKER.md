# Running PrintPilotProxy in Docker

PrintPilotProxy ships a Linux container image containing the headless proxy service (`PrintPilotProxy.Service`) and the management CLI (`printpilotproxy`).

## 1. Quick Start

### From a Release Docker Archive (offline-friendly)
```sh
docker load -i PrintPilotProxy-1.2.1-docker-linux-x64.tar.gz
docker run -d --name printpilotproxy --restart unless-stopped \
  -p 3128:3128/tcp -p 37421:37421/udp \
  -v printpilotproxy-data:/data \
  printpilotproxy:1.2.1
```

### Build and Run with Docker Compose
```sh
docker compose -f deploy/docker/docker-compose.yml up -d --build
```

## 2. Managing the Running Container

The container sets `PRINTPILOTPROXY_ROOT=/data`, so both the service and `printpilotproxy` CLI automatically share `/data/run/management.sock` and store configuration, logs, backups, and the AES-256-GCM secret key inside the `/data` volume:

```sh
docker exec printpilotproxy printpilotproxy status
docker exec printpilotproxy printpilotproxy audit
docker exec printpilotproxy printpilotproxy clients list
docker exec printpilotproxy printpilotproxy clients add 192.168.1.0/24 --name "Office LAN"
docker exec printpilotproxy printpilotproxy access mode allow-list --yes
docker exec printpilotproxy printpilotproxy ports restrict on
docker exec printpilotproxy printpilotproxy logs tail -n 50
```

## 3. Networking Notes (Host vs Bridge Mode)

- **Linux LAN servers (recommended):** Use `network_mode: host` (uncomment in `deploy/docker/docker-compose.yml` and remove `ports:`). This lets UDP `37421` broadcast discovery work directly on your LAN and ensures IP ACL rules see the real client IP addresses rather than Docker's bridge gateway IP.
- **Windows / macOS Docker Desktop (bridge mode):** Publish `-p 3128:3128/tcp -p 37421:37421/udp`. Clients connect to `<host-ip>:3128`. In bridge mode, client traffic is NATted through Docker's bridge gateway IP, so `AllowAll` (the default) works out of the box.

## 4. Persistent `/data` Layout

| Path inside container | Purpose |
|---|---|
| `/data/config.json` | Proxy configuration (`0600`) |
| `/data/data/` | Instance ID, `secret.key` (`0600`), engine state |
| `/data/backups/` | Automatic configuration backups (`0700`) |
| `/data/logs/` | Daily rolling service logs |
| `/data/run/management.sock` | Local Unix domain management socket (`0660`) |
