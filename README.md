# MobySync

![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)

MobySync keeps Docker containers up to date. It checks for new images on a schedule, replaces containers in dependency order, and rolls back automatically if an update fails. It runs as a single container and requires no database or external services.

## Features

- **Automatic rollback.** If an updated container fails its health check or keeps restarting, MobySync restores the previous version of that container and of any containers updated with it.
- **Health verification.** New containers are verified using their Docker health check. Containers without one are monitored for crashes and restarts before the update is considered successful.
- **Minimal downtime.** Images are pulled before any container is stopped. If a pull fails, the running container is left unchanged.
- **Configuration preserved.** Volumes, networks and container settings carry over to the new container.
- **Dependency ordering.** Containers are updated in dependency order, read from Docker Compose `depends_on` or the `com.mobysync.depends-on` label. Containers that use another container's network, such as a VPN, are reconnected when it is replaced.
- **Update control.** Schedule updates, follow a specific tag per container, exclude containers and remove old images. Containers pinned to a version or digest are not updated.
- **Self-update.** MobySync can update its own container.
- **Registry support.** Docker Hub, GitHub Container Registry and other standard registries, including private and self-hosted registries with Basic authentication or plain HTTP. Transient registry errors are retried.
- **Notifications.** Discord messages and JSON webhooks for tools such as Home Assistant or n8n. Updates show the old and new version when the image declares one in the standard `org.opencontainers.image.version` label.
- **REST API.** View status, check for updates and trigger updates on demand, protected by an API key.

## Quick Start

Add MobySync to your `compose.yml`:

```yaml
services:
  mobysync:
    image: ghcr.io/sbairamis/mobysync:latest
    container_name: mobysync
    restart: unless-stopped
    security_opt:
      - no-new-privileges:true
    cap_drop:
      - ALL
    cap_add:
      - DAC_READ_SEARCH
    read_only: true
    tmpfs:
      - /tmp
    ports:
      - "8080:8080"
    volumes:
      - /var/run/docker.sock:/var/run/docker.sock
      # Optional: required only for private registries
      - ~/.docker/config.json:/app/creds/config.json:ro
    environment:
      - API_KEY=your_secure_random_key
      - UPDATE_HOUR=03
      - UPDATE_MINUTE=00
      - TZ=Europe/Athens
```

Start the service:

```bash
docker compose up -d
```

MobySync monitors all running containers by default.

## Configuration

### Environment Variables

| Variable | Description | Default |
| :--- | :--- | :--- |
| `API_KEY` | Key for the REST API. Required. | |
| `UPDATE_HOUR` | Hour to run updates (0-23). | `23` |
| `UPDATE_MINUTE` | Minute to run updates (0-59). | `30` |
| `TZ` | Time zone for the schedule, for example `Europe/London`. | `UTC` |
| `EXCLUDED_CONTAINERS` | Comma-separated container names to skip. | |
| `IMAGE_TAG_OVERRIDES` | Comma-separated tags to follow, as `image:tag` or `project:service:tag`. | |
| `PRUNE_IMAGES` | Remove old images after a successful update. | `false` |
| `SELF_UPDATE` | Allow MobySync to update itself. | `true` |
| `DISCORD_WEBHOOK_URL` | Discord webhook for notifications. | |
| `WEBHOOK_URL` | URL that receives JSON notifications. | |
| `STABILITY_WINDOW_SECONDS` | How long to monitor containers that have no health check. | `30` |
| `HEALTHCHECK_TIMEOUT_SECONDS` | Fixed health check timeout. When unset, it is derived from each container's health check settings. | |

### Container Labels

| Label | Description | Example |
| :--- | :--- | :--- |
| `com.mobysync.target-tag` | Tag to follow for this container. | `stable` |
| `com.mobysync.depends-on` | Containers this container depends on. Not needed for Compose `depends_on`, which is read automatically. | `db, redis` |
| `com.mobysync.enable` | Set to `false` to exclude this container from updates. | `false` |

### Private Registries

Mount your Docker `config.json` at `/app/creds/config.json`. MobySync uses the same credentials as `docker login`.

If your credentials are stored in a credential helper, as they are by default with Docker Desktop, create a separate login that writes them to a file and mount that file instead:

```bash
docker --config ~/.docker-mobysync login <registry>
```

## API

All `/api` endpoints require the `X-API-KEY` header.

| Method | Endpoint | Description |
| :--- | :--- | :--- |
| `GET` | `/health` | Service health. Does not require an API key. |
| `GET` | `/api/status` | Current state, next scheduled run and recent history. |
| `GET` | `/api/version` | Running MobySync version. |
| `POST` | `/api/update/check` | List available updates without applying them. |
| `POST` | `/api/update/trigger` | Update all containers. |
| `POST` | `/api/update/trigger/{name}` | Update one container and its dependencies. Add `?includeDependencies=false` to update only that container. |

Example:

```bash
curl -X POST http://localhost:8080/api/update/check -H "X-API-KEY: your_secure_random_key"
```

## License

Distributed under the MIT License. See [LICENSE](LICENSE) for details.
