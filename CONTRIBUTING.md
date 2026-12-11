# Contributing to MobySync

Thank you for your interest in improving MobySync. This guide explains how to report problems, propose changes and submit pull requests.

## Reporting Bugs and Requesting Features

- Search the [existing issues](https://github.com/sbairamis/MobySync/issues) first to avoid duplicates.
- [Open an issue](https://github.com/sbairamis/MobySync/issues/new/choose) using the bug report or feature request form.
- Ask questions and discuss early ideas in [Discussions](https://github.com/sbairamis/MobySync/discussions).
- Report security vulnerabilities privately, as described in the [security policy](SECURITY.md), never in a public issue.

## Development Setup

Requirements:

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- Docker, to run MobySync against real containers

Build the solution and run the tests:

```bash
dotnet build MobySync.sln
dotnet test MobySync.sln
```

The tests use a simulated Docker engine (`MobySync.Tests/FakeDockerEngine.cs`), so they do not need Docker.

To run MobySync locally, your user needs access to `/var/run/docker.sock`:

```bash
dotnet run --project MobySync.csproj
```

This starts the API on `http://localhost:8080` with the development API key from `Properties/launchSettings.json`. `MobySync.http` contains ready-made requests for every endpoint.

MobySync updates real containers. Run it against a Docker host where that is safe, and protect any container you care about with `EXCLUDED_CONTAINERS` or the `com.mobysync.enable=false` label.

To build the image:

```bash
docker build -t mobysync:dev .
```

## Making Changes

- Create a branch from `develop` and name it after the change, for example `feat/compose-profiles` or `fix/registry-timeout`.
- Open pull requests against `develop`. The `master` branch only receives releases.
- Keep each pull request focused on a single change.
- Add or update tests for any change in behavior. Pull requests run the test suite automatically.
- Update `README.md` when you add or change a feature, setting or label.
- Write commit messages in the imperative mood, with a short summary line, for example `Read Docker Compose depends_on for update ordering`.

## Code Guidelines

- Follow the conventions of the surrounding code. Nullable reference types are enabled.
- Access Docker through `IDockerClient`, as the existing helpers do, so changes can be tested with the simulated engine.
- Never log secrets such as API keys or webhook URLs. Pass values that come from API requests through `LogSanitizer.Clean` before logging them.

## Code of Conduct

This project follows the [Code of Conduct](CODE_OF_CONDUCT.md). By participating, you agree to uphold it.

## License

By contributing, you agree that your contributions are licensed under the [MIT License](LICENSE).
