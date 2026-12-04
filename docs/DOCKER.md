# Running PrintPilotProxy in Docker

PrintPilotProxy ships a Linux container image containing the headless proxy service (`PrintPilotProxy.Service`) and the management CLI (`printpilotproxy`).

## 1. Install from Docker Hub

On a native Linux host, `--network host` gives the proxy direct access to the LAN for discovery. Before starting it, restrict inbound TCP 3128 and UDP 37421 to your client network in the host firewall.

```sh
docker pull adminalacamit/printpilotproxy:1.3.0
docker run -d --name printpilotproxy --restart unless-stopped \
  --network host \
  -v printpilotproxy-data:/data \
  adminalacamit/printpilotproxy:1.3.0
```

For Docker Desktop, replace `--network host` with `-p 192.168.10.10:3128:3128/tcp -p 192.168.10.10:37421:37421/udp`, using the host address on the client network in place of `192.168.10.10`. Enter that host address in PrintPilot's Internet Settings when UDP discovery does not reach the container.

### Run with Docker Compose

```sh
docker compose -f deploy/docker/docker-compose.yml pull
docker compose -f deploy/docker/docker-compose.yml up -d
```

### Build from source

```sh
docker build -t printpilotproxy:local .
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
docker exec printpilotproxy printpilotproxy logs tail --lines 50
```

## 3. Networking Notes (Host vs Bridge Mode)

- **Linux LAN servers (recommended):** Use `network_mode: host` (uncomment in `deploy/docker/docker-compose.yml` and remove `ports:`). This lets UDP `37421` broadcast discovery work directly on your LAN and ensures IP ACL rules see the real client IP addresses rather than Docker's bridge gateway IP.
- **Windows / macOS Docker Desktop (bridge mode):** Clients connect to the published host address. LAN broadcasts may fail to reach the container, and the proxy can see the Docker bridge gateway instead of the original client IP. Restrict access in the host firewall when the original source IP is unavailable inside the container.

## 4. Verify the installation

Run `docker exec printpilotproxy printpilotproxy status` and check that the engine is running. On a PrintPilot PC, open **Internet Settings**, select **Auto**, then use **Test Connection**. For another subnet or a bridge deployment without discovery, enter the reachable host IP in the PrintPilotProxy address field. The standard TCP port is 3128.

## 5. Persistent `/data` layout

| Path inside container | Purpose |
|---|---|
| `/data/config.json` | Proxy configuration (`0600`) |
| `/data/data/` | Instance ID, `secret.key` (`0600`), engine state |
| `/data/backups/` | Automatic configuration backups (`0700`) |
| `/data/logs/` | Daily rolling service logs |
| `/data/run/management.sock` | Local Unix domain management socket (`0660`) |
