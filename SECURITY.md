# Security Policy

## Supported Versions

Security fixes are released for the latest version of MobySync only. Before reporting an issue, check whether it still occurs in the [latest release](https://github.com/sbairamis/MobySync/releases/latest).

## Reporting a Vulnerability

Do not report security vulnerabilities through public issues, discussions or pull requests.

Report them privately through GitHub: open the [Security tab](https://github.com/sbairamis/MobySync/security) and select **Report a vulnerability**, or use [this form](https://github.com/sbairamis/MobySync/security/advisories/new) directly.

Please include:

- The MobySync version: the image tag you run, or the response of `GET /api/version`.
- A description of the issue and its impact.
- Steps to reproduce it, or a proof of concept.
- Any relevant configuration, with API keys, webhook URLs and credentials removed.

The report stays private between you and the maintainers until a fix is released. The advisory is then published, with credit to you if you wish.

## Scope

In scope:

- The MobySync application and its REST API.
- The published image, `ghcr.io/sbairamis/mobysync`, and its Dockerfile.

Out of scope:

- Vulnerabilities in Docker, in container registries, or in the images MobySync updates.
- Actions available to anyone with a valid API key, which grants full control of MobySync by design.

## Deploying MobySync Securely

MobySync manages containers through the Docker socket. Deploy it with that in mind:

- **Docker socket access is equivalent to root access on the host.** Anyone who controls MobySync or can call its API can change your containers.
- **Use a strong API key.** Every `/api` endpoint requires the `X-API-KEY` header. Generate a long random value, for example with `openssl rand -hex 32`, and keep it out of version control.
- **Do not expose the API to the internet.** The API serves plain HTTP. Keep port `8080` on a trusted network, or place it behind a reverse proxy with TLS. The `/health` endpoint needs no key and only reports that the service is running.
- **Mount registry credentials read-only** (`:ro`), as in the example `compose.yml`.
- **Keep the hardening options** from the example `compose.yml`: `no-new-privileges`, dropped capabilities and a read-only root filesystem.
