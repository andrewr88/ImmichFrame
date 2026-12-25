# Devcontainer

An isolated, repeatable dev environment for ImmichFrame. Open the repo in VS Code and pick
**Reopen in Container**, or run `devcontainer up --workspace-folder .` with the devcontainer CLI.

The container is defined by Docker Compose across two files, the same split every other
devcontainer on this machine uses:

| File | Holds |
| ---- | ----- |
| `docker-compose.yml` | what the repo needs — the image build, the workspace bind at `/workspace`, the Docker socket |
| `docker-compose.override.yml` | what the developer's machine provides — git identity, SSH keys, `gh` auth, rtk state |

The repo is mounted at **`/workspace`**, not `/workspaces/ImmichFrame`.

## What's inside

| Tool       | Version | Why                                                          |
| ---------- | ------- | ------------------------------------------------------------ |
| .NET SDK   | 10.0    | `<TargetFramework>` in `Directory.Build.props`                 |
| Node.js    | 22      | matches the frontend build stage in the production `Dockerfile` |
| make       | 4.3     | every documented entry point is a `make` target (in base image) |
| gh         | latest  | fork workflow (syncing `main`, opening PRs into `custom`)      |
| docker CLI | host    | `make docker-prod` / `make docker-build-prod`                  |

Docker is wired to the **host** daemon rather than a nested one, so images you build inside the
container land in your normal `docker images` list.

## What's mounted from the host

`docker-compose.override.yml` binds your own credentials and config in, so git, `gh` and rtk
behave inside the container exactly as they do outside it:

| Host | Container | Mode |
| ---- | --------- | ---- |
| `~/.gitconfig` | `/home/vscode/.gitconfig` | read-only |
| `~/.ssh` | `/home/vscode/.ssh` | read-only |
| `~/.config/gh` | `/home/vscode/.config/gh` | read-write |
| `~/.config/rtk`, `~/.local/share/rtk` | same paths under `/home/vscode` | read-write |

`~/.ssh` is read-only on purpose — nothing in here can rewrite your keys. The cost is that ssh
cannot append a host key on first use, so `post-create.sh` seeds a writable
`~/.local/ssh/known_hosts` with GitHub's keys and `GIT_SSH_COMMAND` (in `devcontainer.json`)
tells ssh to read both files, the writable one first.

`setup-host.sh` runs on the **host** before the container starts. It pre-creates those paths,
because Docker otherwise invents a missing bind source as a root-owned directory — which for
`~/.gitconfig` would leave a directory where your host's git expects a file. It also installs
the Shift+Enter keybinding for Claude Code into VS Code/Cursor, matching the other repos here.

Claude Code's own state is **not** mounted from the host: `post-create.sh` symlinks it into the
gitignored `.claude-data/` inside the workspace, so it survives rebuilds without sharing a
session with the host.

## First run

`post-create.sh` restores NuGet packages and Kiota (the .NET tool that generates the Immich API client
during the build), runs `npm ci` for both `immichFrame.Web` and `docs`, and seeds `docker/.env` from
`docker/example.env` if it does not exist yet.

That seeded file carries placeholders — `ImmichServerUrl=URL` and `ApiKey=KEY`. **The API refuses to
start until you point them at a real Immich server**, because ImmichFrame checks every configured
server's version on startup and exits if one is unreachable. `docker/.env` is already gitignored
(see `docker/.gitignore`), so your API key will not be committed.

Alternatively, set `IMMICHFRAME_CONFIG_PATH` to a directory holding a `Settings.json` or
`Settings.yml` — that takes precedence over environment variables.

## The dev loop

Run the two halves in separate terminals, the web half first:

```bash
npm --prefix immichFrame.Web run dev  # web on http://localhost:5173
make dev                              # API on http://localhost:5217, Swagger at /swagger
```

Open **5173** — Vite proxies `/api` and `/static` through to 5217, so you get the whole app with
hot reload on the frontend.

The order matters because of ASP.NET's SpaProxy. It expects Vite on `http://localhost:5173`, and if
nothing answers there when `make dev` starts, it starts Vite itself - so one you start afterwards
finds the port taken and moves to the next. That also means `make dev` alone runs both halves, with
their logs in one terminal, and redirects a browser that opens 5217 to Vite.

## Other targets

```bash
make test-core      # ImmichFrame.Core.Tests
make test-webapi    # ImmichFrame.WebApi.Tests
make docs           # docs site on http://localhost:3000
make api            # regenerate the TS API client — needs `make dev` running first
```

`make api` curls `http://localhost:5217/swagger/v1/swagger.json` into `openApi/`, then regenerates
`immichFrame.Web/src/lib/immichFrameApi.ts` from it. Both steps need the API up.

## Notes

- Ports 5217, 5173 and 3000 are forwarded automatically.
- The `Dockerfile` adds what neither the base image nor a feature brings: `tmux`, `sqlite3` and
  Claude Code. Everything else the container needs is either already in the base image (.NET 10,
  make, git, gcc) or arrives as a feature.
- The Docker socket bind is written out in `docker-compose.yml` even though the
  `docker-outside-of-docker` feature declares the same bind itself. Compose merges volume lists
  by target path, so the duplicate collapses rather than conflicting, and a bare
  `docker compose up` — no devcontainer CLI in the loop — then behaves the same way. The target
  is `/var/run/docker-host.sock`: the feature puts a socat proxy on `/var/run/docker.sock` so the
  non-root `vscode` user can reach the host daemon.
- Changing the mounts in `docker-compose.override.yml` needs a container **rebuild**, not a
  restart — bind mounts are fixed at create time.
