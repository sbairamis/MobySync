# MobySync

![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)

MobySync keeps your Docker containers up to date automatically. It checks for new images on a schedule, replaces containers safely in the right order, and rolls back on its own if an update fails.

It runs as a single lightweight container and needs no agents, databases or external services.

---

## Features

### Safe, automatic updates
- **Automatic rollback.** If an updated container fails its health check or keeps crashing, MobySync restores the previous version of it and of every container it depends on.
- **Health verification.** Each new container is checked with its own Docker health check. Containers without one are watched for crashes and restarts before the update counts as successful.
- **Minimal downtime.** New images are downloaded before any running container is stopped. If a download fails, nothing is touched.
- **Data preserved.** Volumes, networks and your own settings carry over to the new container.

### Dependency awareness
- **Ordered updates.** Declare which containers depend on which (for example, a web app on its database) and MobySync updates them in the correct order.
- **Shared networking.** Containers that route through another container, such as a VPN, are reconnected whenever it is replaced.

### Flexible control
- **Scheduling.** Choose the hour, minute and time zone when updates run.
- **Tag tracking.** Follow `latest`, `stable` or any tag per container. Containers pinned to a specific version or digest are left alone.
- **Exclusions.** Exclude any container from automatic updates.
- **Self-updating.** MobySync can keep itself up to date as well.
- **Image cleanup.** Optionally remove old images after a successful update.

### Registry support
- Docker Hub, GitHub Container Registry, GitLab, Harbor and other standard registries.
- Private registries using your existing Docker login.
- Self-hosted registries, including ones with basic authentication or plain HTTP.
- Automatic retries and timeouts, so brief network or registry outages do not cause failed updates.

### Notifications
- **Discord.** Summaries of what was updated, skipped or rolled back.
- **Webhooks.** JSON notifications for Home Assistant, Gotify, n8n, Zapier or your own tools.

### REST API
- View current status and update history.
- Check which containers have updates available without changing anything.
- Start an update for everything, or for a single container, on demand.
- Protected with an API key.

---

## Quick Start

Add MobySync to a `compose.yml` file:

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
      # Optional: only needed for private registries
      - ~/.docker/config.json:/app/creds/config.json:ro
    environment:
      - API_KEY=your_secure_random_key
      - UPDATE_HOUR=03
      - UPDATE_MINUTE=00
      - TZ=Europe/Athens
```

Then start it:

```bash
docker compose up -d
```

MobySync monitors all running containers by default.

---

## Configuration

### Environment variables

| Variable | Description | Default |
| :--- | :--- | :--- |
| `API_KEY` | Required. Key used to access the REST API. | |
| `UPDATE_HOUR` | Hour of the day to run updates (0-23). | `23` |
| `UPDATE_MINUTE` | Minute of the hour to run updates (0-59). | `30` |
| `TZ` | Time zone for the schedule, for example `Europe/London`. | `UTC` |
| `EXCLUDED_CONTAINERS` | Comma-separated container names to skip. | |
| `IMAGE_TAG_OVERRIDES` | Tags to follow, as `image:tag` or `project:service:tag`, comma-separated. | |
| `PRUNE_IMAGES` | Set to `true` to remove old images after updates. | `false` |
| `SELF_UPDATE` | Set to `false` to stop MobySync from updating itself. | `true` |
| `DISCORD_WEBHOOK_URL` | Discord webhook for notifications. | |
| `WEBHOOK_URL` | URL for JSON webhook notifications. | |
| `STABILITY_WINDOW_SECONDS` | How long to watch containers without a health check. | `30` |
| `HEALTHCHECK_TIMEOUT_SECONDS` | Fixed wait for health checks. By default it is based on each container's own health check settings. | automatic |

### Container labels

| Label | Description | Example |
| :--- | :--- | :--- |
| `com.mobysync.target-tag` | Tag to follow for this container. | `stable` |
| `com.mobysync.depends-on` | Containers this one depends on. | `db, redis` |

### Private registries

Mount your Docker `config.json` at `/app/creds/config.json` and MobySync will use the same credentials as `docker login`.

If your credentials are stored by a credential helper (the default with Docker Desktop), create a separate login that saves them to a file and mount that instead:

```bash
docker --config ~/.docker-mobysync login <registry>
```

---

## API

All `/api` endpoints require the header `X-API-KEY: <your API_KEY>`.

| Method | Endpoint | Description |
| :--- | :--- | :--- |
| `GET` | `/health` | Service health. No API key required. |
| `GET` | `/api/status` | Current state, next scheduled run and recent history. |
| `POST` | `/api/update/check` | Lists available updates without applying them. |
| `POST` | `/api/update/trigger` | Starts an update of all containers. |
| `POST` | `/api/update/trigger/{name}` | Updates one container and its dependencies. Add `?includeDependencies=false` to update it alone. |

Example:

```bash
curl -X POST http://localhost:8080/api/update/check -H "X-API-KEY: your_secure_random_key"
```

---

## License

Distributed under the MIT License. See [LICENSE](LICENSE) for details.
