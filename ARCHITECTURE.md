# ImmichFrame Architecture

A digital-photo-frame front end for an [Immich](https://immich.app/) server: an ASP.NET Core 10
Web API that talks to one or more Immich accounts, plus a SvelteKit single-page client that the
API serves as static files from `wwwroot`. Everything ships as one container image.

> Scope: this file describes stack, layout, conventions, and commands. It is a scout report, not a
> spec — see `docs/` (Docusaurus, published to https://immichframe.dev) for user documentation.

## Detected stack

| Area | Choice | Evidence |
| --- | --- | --- |
| Backend | C# / .NET 10 (`net10.0`), nullable enabled, implicit usings | `Directory.Build.props`, every `*.csproj` |
| Backend web | ASP.NET Core (`Microsoft.NET.Sdk.Web`), controllers + Swashbuckle | `ImmichFrame.WebApi/ImmichFrame.WebApi.csproj`, `ImmichFrame.WebApi/Program.cs` |
| NuGet | Central Package Management (versions pinned in one file, `PackageReference` carries no version) | `Directory.Packages.props` |
| Settings store | EF Core 10 + SQLite: one settings document in `immichframe.db` in the configuration directory | `ImmichFrame.WebApi/Database/`, `Services/SettingsService.cs` |
| Frontend | SvelteKit 2 / Svelte 5, TypeScript, Vite 7, Tailwind 4 (`@tailwindcss/postcss`), `adapter-static` (SPA, `ssr = false`, `prerender = true`) | `immichFrame.Web/package.json`, `svelte.config.js`, `src/routes/+layout.ts` |
| Docs site | Docusaurus 3 + React 19 | `docs/package.json` |
| Containers | Multi-stage `Dockerfile` (dotnet sdk → publish → node build → `aspnet:10.0-noble` final, non-root UID 1000) | `/Dockerfile` |
| Compose | Prod and dev compose files | `docker/docker-compose.yml`, `docker/docker-compose.dev.yml` |
| CI | GitHub Actions: tests on every push/PR, CodeQL, multi-arch image publish on `v*` tags, GH Pages docs deploy | `.github/workflows/*` |
| Test stack | NUnit 4 + NUnit.Analyzers + Moq; `AwesomeAssertions` and `Microsoft.AspNetCore.Mvc.Testing` in the WebApi tests only. Frontend: Vitest 5, colocated `src/**/*.test.ts` over plain TS modules in a node environment (no DOM) | test `*.csproj` files, `immichFrame.Web/vitest.config.ts` |

### Solution layout

```
ImmichFrame.sln
├─ ImmichFrame.Core          class library — Immich API client, asset pools, settings interfaces, services
├─ ImmichFrame.WebApi        ASP.NET Core host — controllers, settings DB, profiles, auth, admin surface
├─ ImmichFrame.Core.Tests    NUnit + Moq unit tests (pools, account selection)
└─ ImmichFrame.WebApi.Tests  NUnit + WebApplicationFactory integration tests (controllers, config)

immichFrame.Web             SvelteKit SPA (built into wwwroot by the Dockerfile)
docs                        Docusaurus site
docker                      compose files, example Settings.json / Settings.yml, example.env
openApi/swagger.json        ImmichFrame's own OpenAPI spec, checked in; source for the TS client
audit                       codebase-audit kit for the `audit-*` Make targets (`adapters/fullstack.sh`)
templates/release-template.md  release-notes template referenced by CLAUDE.md
```

Dependency direction is one-way: `WebApi → Core`. `Core` knows nothing about ASP.NET; it depends
on interfaces (`IServerSettings`, `IAccountSettings`, `IGeneralSettings`) that `WebApi` implements
with its config models.

## How the pieces fit

### Two generated API clients, in opposite directions

1. **Immich → Core.** Kiota (`dotnet-tools.json`) generates `ImmichApiClient`, in namespace
   `ImmichFrame.Core.Immich.Client`, from `ImmichFrame.Core/OpenAPIs/immich-openapi-specs.json` as
   part of the build: the `GenerateImmichClient` target in `ImmichFrame.Core.csproj` writes it to
   `obj/ImmichClient/` whenever the spec, the csproj or the Kiota version changes. It is not checked
   in. The spec is Immich's own, pinned to **v4.0.0**; `make immich-spec IMMICH_VERSION=…` fetches
   another. Kiota is given a copy of it in which Immich's unbounded integers are `int64`: it makes an
   integer without a format 32 bits wide, and could not read the size of a file of 2 GB or more.

   `ImmichFrame.Core/Immich/` is all that calls that client. `IImmichApi` lists the endpoints
   ImmichFrame uses, `ImmichApi` implements it, and `ImmichMapping` turns each response into
   ImmichFrame's own DTOs (`ImmichFrame.Core/Models/ImmichDtos.cs`), which are also what the web
   client is served. Requests alone use the generated types - the search bodies (`SearchFilters`) and
   the kind of memory, which `ImmichMemory` hands back - with `NullDateFilter` for the explicit JSON
   `null` that Kiota leaves out (used for "not trashed").
   `ImmichApi` has Kiota build requests and read JSON, but sends them itself on the `HttpClient` it
   is given, so that the handlers registered on that client in `Program.cs` are the only ones that act
   on redirects and response sizes. An answer other than a 200 or 206, or one that cannot be read, is
   an `ImmichApiException`.

   Because the client is generated from 4.0.0, `ImmichServerVersionChecker`
   (`ImmichFrame.WebApi/Helpers/`) treats anything below **Immich 4.0.0**, including a 4.0.0
   prerelease, as unsupported. It runs un-awaited at startup (`Program.cs:434`) and logs critically
   rather than blocking boot.
2. **ImmichFrame → web client.** `make api` curls the running app's Swagger doc into
   `openApi/swagger.json`, then `npm run api` (oazapfts) regenerates
   `immichFrame.Web/src/lib/immichFrameApi.ts`. That file is marked `DO NOT MODIFY`.

### Configuration profiles

Settings live in an EF Core SQLite database, `immichframe.db`, in the configuration directory
(`IMMICHFRAME_CONFIG_PATH`, else a `Config` directory next to the binary). `SettingsService` makes
the database the source of truth: the first run that finds no stored document imports an existing
`Settings.json` / `Settings.yml` once and ignores the file from then on, and with no file the app
starts unconfigured. `ConfigLoader` survives only as the reader for that import — current schema
first, then the v1 schema via `ServerSettingsV1Adapter`, which the import converts to
current-schema JSON. The stored text binds into an `IConfigCatalog`: a default configuration plus
named profiles. The registered catalog is `SwappableConfigCatalog`, and the admin editor (see Auth)
saves through `AdminConfigService`, which calls `Swap` to apply the new configuration at runtime,
without a restart.

A request selects a profile with the `?profile=` query parameter (query, not header — asset URLs
are consumed bare by `<img src>`/`<video src>`). The chain is:

- `ProfileNotFoundMiddleware` (`Program.cs:393`) — outside everything that resolves a profile;
  404s a request whose profile a save removed while it was in flight, since the
  `ProfileNotFoundException` surfaces from DI or the auth handler, outside MVC's exception filters.
- `UnknownProfileMiddleware` — 404s an unknown profile before anything downstream resolves it.
- `ICurrentProfile` / `CurrentProfile` (scoped) — reads the query parameter.
- `ProfileRegistry` (singleton) — `ConcurrentDictionary<string, Lazy<ProfileServices>>`, builds each
  profile's object graph on first use and caches it until the configuration is swapped
  (`SwappableConfigCatalog.Swap` replaces the catalog and drops the cache in one step).
- `ProfileServices` — the expensive per-profile pieces: HTTP clients, asset pools, API caches, and a
  per-profile `BloomFilterAssetAccountTracker`.

`Program.cs` registers `ProfileScope` as **scoped** (`Program.cs:227`): it leases the profile's
`ProfileServices` from the registry once per request and hands the lease back when the request's
scope disposes it. `IServerSettings`, `IGeneralSettings`, `IClientSettings`,
`IServerBehaviorSettings`, `IWeatherService`, and `ICalendarService` are **scoped** delegates
reading from that one lease rather than each asking the registry again; `IImmichFrameLogic` goes
out through `NonOwningImmichFrameLogic` (`Program.cs:248`), because the container disposes whatever
a scoped factory returns and the logic is shared by every request on the profile. So a
configuration swap landing mid-request neither splits a request across two configurations nor tears
its graph down under it, and controllers keep injecting the same interfaces they always have,
unaware of profiles entirely.

Profile names are validated in `ConfigCatalog`: `^[A-Za-z0-9_-]{1,64}$`, case-insensitive, with
`api`, `static`, `swagger`, `admin`, `default`, and the three OIDC handshake paths (`signin-oidc`,
`signout-oidc`, `signout-callback-oidc`, taken from `AdminAuthentication`) reserved.

### Asset selection: the pool hierarchy

`PooledImmichFrameLogic` builds an `IAssetPool` per account from that account's settings
(`BuildPool`) out of at most two pools, wrapped in a `MultiAssetPool` only when both apply:

- `AccountSearchPool` — the account's whole library selection in **one Immich search**: draws from
  `search/random` and counts from `search/statistics`, both given the same filter from
  `SearchFilters.ForAccount` (`ImmichFrame.Core/Helpers/SearchFilters.cs`) so the count cannot drift
  from the draw. Account-wide settings (not trashed, visibility/archived, image/video type, excluded
  albums, date range inclusive at both ends, Rating as a *minimum*) go on the top-level filter;
  favourites, albums, people and tags each become an **OR branch**, and an account that narrows to
  none has no `or` and shows its whole library. Tags are resolved from their full path to ids
  (cached). Omitted when the account is memories-only.
- `MemoryAssetsPool` — "on this day" and birthday memories, one request for each kind the account
  shows; an account showing neither has memories off. They do not come from search, so it applies the
  account's filters itself (videos, archived, date range, rating) and drops assets in excluded
  albums, fetched by paging a metadata search by cursor (stopping if Immich repeats a cursor).
  Cached until local midnight (`DailyApiCache`).

There are no per-source pools and no client-side account filtering any more (`AllAssetsPool`,
`FavoriteAssetsPool`, `AlbumAssetsPool`, `PeopleAssetsPool`, `TagAssetsPool`, `AssetHelper`,
`AssetExtensionMethods` and `IAssetSearchFilters` are gone). `AggregatingAssetPool` /
`QueuingAssetPool` / `CachingApiAssetsPool` are the shared machinery; `MultiAssetPool` picks a
delegate weighted by asset count. Across accounts,
`MultiImmichFrameLogicDelegate` plus `TotalAccountImagesSelectionStrategy` and
`BloomFilterAssetAccountTracker` decide which account serves a given asset id.

This is the busiest area of the codebase — see hotspots below.

### Auth

Two separate mechanisms, registered in `Program.cs:285-355`.

**The frame: a shared secret.** `ImmichFrameAuthenticationHandler` (scheme `ImmichFrameScheme`, the
default) succeeds anonymously when no `AuthenticationSecret` is configured or the endpoint carries
no `[Authorize]`; otherwise it compares a `Bearer` token. `CustomAuthenticationMiddleware` runs the
scheme for every request outside the admin paths and short-circuits with a 401 and the failure
message.

**The admin surface: OpenID Connect into a cookie.** The `/admin` SPA route (`src/routes/admin/`,
components in `src/lib/components/admin/`) talks to `AdminConfigController` (the settings
document), `AdminImmichController` (the account picker's Immich proxy) and `AdminSessionController`
(session, sign-in, sign-out), all under `/api/admin`. Sign-in is an OIDC code flow with PKCE
(`AdminAuthentication.OidcScheme`) landing in the `immichframe.admin` cookie (`CookieScheme`),
configured from `IMMICHFRAME_OIDC_*` environment variables only, never from the settings it guards.
The `AdminOnly` policy requires that cookie and a caller on the `IMMICHFRAME_OIDC_ADMINS` allowlist
(`AdminAllowlistHandler`). `AdminSurfaceMiddleware` 404s the `/api/admin` prefix (bar the session
probe) unless authority, client id, secret and allowlist are all set, and `AdminEndpointGuard`
refuses to boot if any endpoint on an admin path lacks the `AdminOnly` policy or an explicit
`[AdminEndpoint]` waiver — a bare `[Authorize]` falls back to the frame's scheme and does not count.

## Conventions

### C#

- **DI**: constructor injection throughout; controllers take `ILogger<T>` plus interfaces. Newer
  files use C# 12 primary constructors with `_name` parameters (`ConfigLoader`, `ProfileRegistry`,
  `UnknownProfileMiddleware`); older files use classic constructors. Both are current in the tree.
- **File-scoped namespaces** in newer code (`namespace ImmichFrame.Core.Logic.Pool;`), block-scoped
  in older files. No enforcement either way — there is no `.editorconfig` and no `dotnet format` in
  CI.
- **Async**: `Task`-returning methods with `CancellationToken ct = default` on pool APIs.
- **Logging**: `ILogger<T>` with structured message templates and named placeholders —
  `_logger.LogDebug("Assets requested by '{sanitizedClientIdentifier}'", …)`. Logging is configured
  in `Program.cs` from the `LOG_LEVEL` env var, single-line console with a `yy-MM-dd HH:mm:ss`
  timestamp, with ASP.NET Core and SpaProxy noise filtered to Warning.
- **Untrusted input into logs is sanitized** with the `SanitizeString()` extension before it is
  logged. Every controller does this for `clientIdentifier`.
- **Errors**: a domain exception hierarchy in `ImmichFrame.Core/Exceptions/ImmichFrameExceptions.cs`,
  all deriving from `ImmichFrameException` (`AssetNotFoundException`, `ProfileNotFoundException`,
  `SettingsNotValidException`, …). Controllers throw these rather than returning error results;
  `ImmichApiException`, for a call to Immich that failed, is caught narrowly where a status code maps
  to a response (e.g. `416` in `AssetController.GetAsset`).
- **Comments explain *why***, not what — the profile classes are the model to follow
  (`ProfileRegistry`, `ProfileServices`, `CurrentProfile` all document the reasoning behind the
  design choice in XML doc comments).
- `InternalsVisibleTo` exposes `ImmichFrame.WebApi` internals to `ImmichFrame.WebApi.Tests`.

### Tests

- NUnit: `[TestFixture]` class, `[SetUp]` method, `[Test]` methods.
- Naming: `Method_Scenario_ExpectedResult` (`GetAssets_ShowVideos_AddsVideoType`).
- Arrange / Act / Assert marked with comments.
- Moq for collaborators, including Immich: `new Mock<IImmichApi>()`, or a mocked `HttpMessageHandler`
  under the real `ImmichApi` where the request itself is under test (`ImmichApiMock` in the WebApi
  tests).
- Assertions: `Assert.That(x, Is.EqualTo(y))` in `ImmichFrame.Core.Tests`; the WebApi tests also
  have `AwesomeAssertions` available.
- WebApi tests are integration tests over `WebApplicationFactory<Program>` (`Program.cs` ends with
  `public partial class Program { }` to enable this), with services swapped in `ConfigureTestServices`
  and JSON/YAML fixtures under `ImmichFrame.WebApi.Tests/Resources/` copied to output via the csproj.

### Frontend

- Prettier with **tabs**, single quotes, no trailing commas, print width 100
  (`immichFrame.Web/.prettierrc`). ESLint flat config layering `js.configs.recommended`,
  `typescript-eslint`, `eslint-plugin-svelte`, and `eslint-config-prettier`.
- Type checking via `svelte-check` (`npm run check`), not `tsc` directly.
- API calls go through the generated `$lib/immichFrameApi`, never a raw `fetch()` in `src/` (the
  service worker in `static/` re-issues requests by design). URLs the browser loads itself are built
  by hand instead: media for `<img>`/`<video>` (`lib/index.ts:96`, `immich-picker.ts:177`) and the
  admin sign-in, a full-page navigation that must follow a 302 to the identity provider
  (`routes/admin/+page.svelte:69`). State lives in small hand-rolled Svelte stores
  (`src/lib/stores/*.store.ts`) that wrap `writable`.
- Dev server proxies `/api` and `/static` to `http://localhost:5217` (`vite.config.ts`).

## Lint and test commands

There is no single do-everything command. The minimal set:

```bash
# Backend
dotnet build ImmichFrame.sln
make test-core        # dotnet test ImmichFrame.Core.Tests/ImmichFrame.Core.Tests.csproj
make test-webapi      # dotnet test ImmichFrame.WebApi.Tests/ImmichFrame.WebApi.Tests.csproj
make dev              # dotnet run --project ./ImmichFrame.WebApi   (port 5217)

# Frontend (cwd: immichFrame.Web)
npm run lint          # prettier --check . && eslint .
npm run format        # prettier --write .
npm run check         # svelte-kit sync && svelte-check
npm test              # vitest run   (from the repo root: npm --prefix immichFrame.Web test)
npm run dev           # vite dev

# Docs
make docs             # npm --prefix docs run start

# Regenerate the TypeScript API client (app must be running)
make api

# Containers
make docker-build-prod
make docker-prod
```

CI (`.github/workflows/test.yml`) runs exactly the two `dotnet test` invocations on .NET 10.0.x for
every push and PR on every branch. **Frontend lint/check/test is not run in CI** — run them locally.

## Project structure hotspots

Entry points:

- `ImmichFrame.WebApi/Program.cs` — the whole composition root: logging, config, profile DI, auth,
  middleware order, static files, SPA fallback, startup version check.
- `immichFrame.Web/src/routes/+page.ts` / `+page.svelte` — SPA entry; loads config before render.
- `Dockerfile` — the only place the two halves are combined (`build-node` output → `wwwroot`).

Highest churn over the last 200 commits (change count → why it moves):

| File | Commits | Why |
| --- | --- | --- |
| `immichFrame.Web/src/lib/components/home-page/home-page.svelte` | 35 | The slideshow itself — every UI feature lands here |
| `ImmichFrame.Core/Logic/PooledImmichFrameLogic.cs` | 23 | Per-account orchestration; pool composition and asset fetching |
| `ImmichFrame.WebApi/Controllers/AssetController.cs` | 15 | The main API surface: assets, ranges, webhooks |
| `immichFrame.Web/src/lib/components/elements/asset.svelte` | 13 | Asset rendering (image/video, transitions) |
| `ImmichFrame.Core/Logic/Pool/MemoryAssetsPool.cs` | 12 | Memories path; applies account filters itself, so filter changes land here as well as in `SearchFilters.cs` |
| `ImmichFrame.Core/Logic/MultiImmichFrameLogicDelegate.cs` | 9 | Multi-account fan-out |
| `docs/docs/getting-started/configuration.md` | 9 | Every new setting needs documenting |

Rule of thumb: a new user-visible setting touches `IClientSettings`/`IGeneralSettings` in Core, the
`ServerSettings`/`ClientSettingsDto` models in WebApi, the regenerated `immichFrameApi.ts`, the
Svelte component that consumes it, and `docs/docs/getting-started/configuration.md`.

## Do and don't

**Do**

- Pin NuGet versions in `Directory.Packages.props` only; leave `<PackageReference>` version-less
  (`ImmichFrame.Core.csproj`).
- Resolve per-request settings through the scoped interfaces registered in `Program.cs`; let
  `ProfileRegistry` own profile lookup (`ImmichFrame.WebApi/Helpers/Profiles/ProfileRegistry.cs`).
- Sanitize client-supplied strings with `SanitizeString()` before logging
  (`ImmichFrame.WebApi/Controllers/AssetController.cs`, `UnknownProfileMiddleware.cs`).
- Throw domain exceptions from `ImmichFrame.Core/Exceptions/ImmichFrameExceptions.cs`.
- Reach a new Immich endpoint by adding it to `IImmichApi` and `ImmichApi`, and map its response to a
  DTO of ImmichFrame's own in `ImmichMapping` (`ImmichFrame.Core/Immich/`).
- Write structured log templates with named placeholders, never string interpolation.
- Compose behaviour by wrapping `IAssetPool` implementations rather than branching inside one pool
  (`ImmichFrame.Core/Logic/Pool/`).
- Document *why* a design choice was made in XML doc comments when it is non-obvious
  (`ProfileServices.cs` on the per-profile bloom filter is the canonical example).

**Don't**

- Don't hand-edit `immichFrame.Web/src/lib/immichFrameApi.ts` or anything in
  `ImmichFrame.Core/obj/ImmichClient/` — both are regenerated (`make api`; the `GenerateImmichClient`
  build step).
- Don't return a type of `ImmichFrame.Core.Immich.Client` from a controller: an Immich release would
  then change what the web client is served.
- Don't add a version attribute to a `<PackageReference>` — central package management will reject it.
- Don't inject `IConfigCatalog` or `ProfileRegistry` into controllers; no controller in the tree
  knows profiles exist.
- Don't add an `appsettings` binding for user configuration — it lives in the settings database
  behind `SettingsService` and changes through the admin editor. `Settings.json`/`Settings.yml` is
  only imported once, through `ConfigLoader`, which must keep reading both the current and v1
  schemas.
- Don't leak server-only settings into `ClientSettingsDto`; `ConfigControllerTests` explicitly
  asserts that keys, webhooks, calendars, and the auth secret never reach the client.
- Don't reach for a new assertion library — NUnit constraint syntax (plus AwesomeAssertions in the
  WebApi tests) is what is here.
- Don't rely on CI to catch frontend problems; `test.yml` only runs `dotnet test`.

## Open questions

- No `.editorconfig` and no `dotnet format` step, so C# style (file-scoped namespaces, primary
  constructors, brace placement) is inconsistent between older and newer files. Worth settling if
  formatting churn becomes a nuisance.
- Frontend `npm run lint` / `npm run check` / `npm test` are not wired into any workflow.
