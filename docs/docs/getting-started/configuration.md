---
sidebar_position: 2
---

# 🔧 Configuration

:::tip Admin UI
Settings can also be managed from the built-in [admin UI](./admin-ui.md) at `/admin`.
Note that once ImmichFrame has started for the first time, the settings database becomes
the source of truth and later changes to config files are ignored.
:::

ImmichFrame looks for a configuration directory in the following places:

1. It reads the `IMMICHFRAME_CONFIG_PATH` environment variable (if present).
2. A `Config` directory relative to the ImmichFrame executable.
3. A `Config` directory relative to the current working directory.

Inside the configuration directory, ImmichFrame loads the first of these files:

1. `Settings.json`
2. `Settings.yml`
3. `Settings.yaml`

If none of these files are found, ImmichFrame starts with defaults and you configure
it in the [admin UI](./admin-ui.md).

:::info Configuring via environment variables was removed
Settings are no longer read from environment variables. A configuration file is
imported into the settings database once on first start; after that, manage your
settings in the admin UI. `IMMICHFRAME_CONFIG_PATH`, `LOG_LEVEL`, `TZ` and the admin UI's
sign-in settings (the `IMMICHFRAME_OIDC_*` variables, see
[Turning it on](./admin-editor.md#turning-it-on)) are still read from the environment.
:::

### Full configuration reference:

:::warning
It is not recommended to copy this full configuration file.
Only override settings you intend to change.
Defaults might change between versions, so keeping your config minimal helps future upgrades.
:::

Defaults are below, only one account with `ImmichServerUrl` and `ApiKey`|`ApiKeyFile` are required.

```yaml
# settings applicable to the web client - when viewing with a browser or webview
General:
  # When set, every client needs to authenticate via Bearer Token and this value.
  AuthenticationSecret: null  # string, no default
  # whether to download images to the server, into an ImageCache folder beside ImmichFrame
  # (/app/ImageCache in Docker). If that folder cannot be written to, images are served
  # straight from Immich instead, and a warning is logged.
  DownloadImages: false  # boolean
  # if images are downloaded, re-download if age (in days) is more than this
  RenewImagesDuration: 30  # int
  # A list of webcalendar URIs in the .ics format. Supports basic auth via standard URL format.
  # e.g. https://calendar.google.com/calendar/ical/XXXXXX/public/basic.ics
  # e.g. https://user:pass@calendar.immichframe.dev/dav/calendars/basic.ics
  Webcalendars:  # string[]
    - UUID
  # Interval in hours. Determines how often images are pulled from a album/person in immich.
  # Allowed values are 0 to 87600 (ten years). 0 pulls them again on every request.
  RefreshAlbumPeopleInterval: 12  # int
  # Date format. See https://date-fns.org/v4.1.0/docs/format for more information.
  PhotoDateFormat: 'MM/dd/yyyy'  # string
  ImageLocationFormat: 'City,State,Country'
  # Get an API key from OpenWeatherMap: https://openweathermap.org/appid
  WeatherApiKey: ''  # string
  # Imperial or metric system (Fahrenheit or Celsius)
  UnitSystem: 'imperial'  # 'imperial' | 'metric'
  # Set the weather location with lat/lon.
  WeatherLatLong: '40.730610,-73.935242'  # string
  # 2 digit ISO code, sets the language of the weather description and of the dates on the frame.
  # The dates also take a code with a region, such as 'pt-BR' or 'zh_TW', and fall back to the
  # language alone for a region they have no locale for.
  Language: 'en'  # string
  # Webhook URL to be notified e.g. http://example.com/notify
  Webhook: null  # string
  # Image interval in seconds. How long an image is displayed in the frame.
  Interval: 45
  # Duration in seconds.
  TransitionDuration: 2  # float
  # Displays the current time.
  ShowClock: true  # boolean
  # Time format. See https://date-fns.org/v4.1.0/docs/format for more information.
  ClockFormat: 'hh:mm'  # string
  # Date format for the clock. See https://date-fns.org/v4.1.0/docs/format for more information.
  ClockDateFormat: 'eee, MMM d' # string
  # Displays the progress bar.
  ShowProgressBar: true  # boolean
  # Displays the date of the current image.
  ShowPhotoDate: true  # boolean
  # Displays the description of the current image.
  ShowImageDesc: true  # boolean
  # Displays a comma separated list of names of all the people that are assigned in immich.
  ShowPeopleDesc: true  # boolean
  # Displays a comma separated list of names of all the tags that are assigned in immich.
  ShowTagsDesc: true  # boolean
  # Displays a comma separated list of names of all the albums for an image.
  ShowAlbumName: true  # boolean
  # Displays the location of the current image.
  ShowImageLocation: true  # boolean
  # Lets you choose a primary color for your UI. Use hex with alpha value to edit opacity.
  PrimaryColor: '#f5deb3'  # string
  # Lets you choose a secondary color for your UI. (Only used with `style=solid or transition`) Use hex with alpha value to edit opacity.
  SecondaryColor: '#000000'  # string
  # Background-style of the clock and metadata.
  Style: 'none'  # none | solid | transition | blur
  # Sets the base font size, uses standard CSS formats (https://developer.mozilla.org/en-US/docs/Web/CSS/font-size)
  BaseFontSize: '17px'  # string
  # Displays the description of the current weather.
  ShowWeatherDescription: true  # boolean
  # URL for the icon to load for the current weather condition
  WeatherIconUrl: 'https://openweathermap.org/img/wn/{IconId}.png'
  # Zooms into or out of an image and gives it a touch of life.
  ImageZoom: true  # boolean
  # Pans an image in a random direction and gives it a touch of life.
  ImagePan: false  # boolean
  # Whether image should fill available space. Aspect ratio maintained but may be cropped.
  ImageFill: false  # boolean
  # Whether to play audio for videos that have audio tracks.
  PlayAudio: false  # boolean
  # Allow two portrait images to be displayed next to each other
  Layout: 'splitview'  # single | splitview

# multiple accounts permitted
Accounts:
  - # An optional name for this account. Nothing in the slideshow uses it; it is there so that you -
    # and the configuration editor at `/admin` - can tell one account from another, which the server
    # URL cannot do when two family members have separate logins on the same Immich server.
    # Give each account in the same list its own label: two sharing one would look like a single
    # account at `/admin`, which refuses to save such a list - though ImmichFrame itself still starts
    # if you hand-write one. Leading and trailing spaces and letter case are ignored when comparing
    # labels. The same label in `Accounts` and in a profile's `Accounts` is fine, and is how you say
    # both mean the same account.
    Label: null  # string, no default
    # The URL of your Immich server e.g. `http://photos.yourdomain.com` / `http://192.168.0.100:2283`.
    ImmichServerUrl: 'REQUIRED'  # string, required, no default
    # Read more about how to obtain an Immich API key: https://immich.app/docs/features/command-line-interface#obtain-the-api-key
    # Exactly one of ApiKey or ApiKeyFile must be set.
    ApiKey: "super-secret-api-key"
    # ApiKeyFile: "/path/to/api.key"
    # Show images after date. Overwrites the `ImagesFromDays`-Setting
    ImagesFromDate: null  # Date
    # If this is set, memories are displayed.
    ShowMemories: false  # boolean
    # Which memories `ShowMemories` displays. Turning both of these off is the same as turning it off.
    # Immich's "on this day" memories: photos taken on today's date in earlier years.
    ShowOnThisDayMemories: true  # boolean
    # Immich's birthday memories. Immich makes them for people who have a birth date set.
    ShowBirthdayMemories: true  # boolean
    # If this is set, favorites are displayed.
    ShowFavorites: false  # boolean
    # If this is set, assets marked archived are displayed.
    ShowArchived: false  # boolean
    # If this is set, video assets are included in the slideshow.
    ShowVideos: false  # boolean
    # Show images from the last X days, e.g., 365 -> show images from the last year
    ImagesFromDays: null  # int
    # Show images before date. Must not be earlier than `ImagesFromDate`.
    ImagesUntilDate: '2020-01-02'  # Date
    # Minimum rating in stars, allowed values from 1 to 5. Any other value is invalid. Shows images with this rating or higher.
    Rating: null  # int
    # UUID of album(s) - e.g. ['00000000-0000-0000-0000-000000000001']
    Albums:  # string[]
      - UUID
    # UUID of excluded album(s)
    ExcludedAlbums:  # string[]
      - UUID
    # UUID of People
    People:  # string[]
      - UUID
    # Tag values (full hierarchical paths, case-sensitive)
    Tags:  # string[]
      - "Vacation"
      - "Travel/Europe"

  ```
### Security
Basic authentication can be added via `AuthenticationSecret`. It is **NOT** recommended to expose immichFrame to the public web, if you still choose to do so, you can set this to a secure secret. Every client needs to authenticate itself with this secret. This can be done in the Webclient via input field or via URL-Parameter. The URL-Parameter will look like this: `?authsecret=[MYSECRET]`

If this is enabled, the web api required the `Authorization`-Header with `Bearer [MYSECRET]`.

An empty or whitespace-only `AuthenticationSecret` means no authentication at all, exactly as if you
had left the setting out. This changed: an empty value used to be enforced, which refused every
frame sending its real secret while letting through any request that sent an empty bearer token. If
you meant to secure your installation, set a real secret rather than an empty one.

The configuration editor at `/admin` is not covered by this secret — it has its own sign-in through
an OpenID Connect provider, and is off unless you configure one. See
[Admin configuration editor](/docs/getting-started/admin-editor).

### Filtering on Albums or People
You can get the UUIDs from the URL of the album/person. For this URL: `https://demo.immich.app/albums/85c85b29-c95d-4a8b-90f7-c87da1d518ba` this is the UUID: `85c85b29-c95d-4a8b-90f7-c87da1d518ba`

### Filtering on Tags
For tags, use the full hierarchical path (the `value` field) as it appears in Immich. Tags in Immich support hierarchical structures using forward slashes (e.g., `Parent/Child`). Matching is case-sensitive, and the full path will be automatically resolved to the tag ID.

**Examples:**
- `"Vacation"` - matches a top-level tag named "Vacation"
- `"Travel/Europe"` - matches a tag "Europe" under parent "Travel"

### Weather
Weather is enabled by entering an API key. Get yours free from [OpenWeatherMap][openweathermap-url]

### Calendar
If you are using Google Calendar, more information can be found [here](https://support.google.com/calendar/answer/37648?hl=en#zippy=%2Cget-your-calendar-view-only).

Calendar supports basic authentication using the standard URL userinfo format:
Example:
No Auth: `https://calendar.google.com/calendar/ical/XXXXXX/public/basic.ics`
With Auth: `https://username:password@calendar.immichframe.dev/dav/calendars/basic.ics`

### Misc
#### Webhook
A webhook to notify an external service is available. This is only enabled when the `Webhook`-Setting is set in your configuration. Your configured Webhook will be notified via `HTTP POST`-request.

A client can be identified by the `ClientIdentifier`. You can set/overwrite the `ClientIdentifier` by adding `?client=MyClient` to your ImmichFrame-URL. This only needs to be called once and is persisted. Delete the cache to reset the `ClientIdentifier`.

#### Events
Events will always contain a `Name`, `ClientIdentifier` and a `DateTime` to differentiate, but can contain more information.

| **Event**                  | **Description**                      | **Payload**                                                                                                                                             |
| -------------------------- | ------------------------------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------- |
| AssetRequestedNotification | Notifies when an asset is requested. | `{"Name":"AssetRequestedNotification", "ClientIdentifier": "Frame_Kitchen", "DateTime":"2024-11-16T21:37:19.4933981+01:00", "RequestedAssetId":"UUID"}` |

### Multiple Immich Accounts
ImmichFrame can be configured to access multiple Immich accounts, on the same or different servers.

Images will be drawn from each account proportionally based on the total number of images present in each account (not included filtering, this is not yet implemented).

### Configuration Profiles
One ImmichFrame instance can serve several named configurations at once — a kitchen frame and a bedroom frame from the same container, each with its own accounts, timings and colours.

A browser picks a profile from the URL path: `https://frame.example.com/kitchen`. The API picks one with a query parameter: `?profile=kitchen`. A URL that names no profile gets your default configuration, exactly as before — if you declare no profiles, nothing changes.

Profiles can be edited in a browser instead of by hand — including creating and deleting them — with the [admin configuration editor](/docs/getting-started/admin-editor).

#### Declaring a profile
`Profiles` is a top-level key, alongside `General` and `Accounts`. Each profile only names the settings it overrides:

```yaml
General:
  Interval: 45
  ShowClock: true

Accounts:
  - ImmichServerUrl: 'http://immich:2283'
    ApiKey: 'super-secret-api-key'

Profiles:
  kitchen:
    General:
      Interval: 20
      PrimaryColor: '#ff8800'
  bedroom:
    General:
      ShowClock: false
      ImageZoom: false
```

That gives you three configurations: your default one at `/`, plus `/kitchen` and `/bedroom`. Both profiles inherit the account above and every setting they do not mention.

#### How a profile is merged
A profile is merged over your default configuration key by key:

- Nested sections such as `General` are merged, so a profile only has to name the settings it changes.
- Everything else replaces the default value outright — **including lists, `Accounts` among them**. A profile that names `Accounts` replaces the whole account list rather than adding to it, because there is no unambiguous way to merge two lists. If a profile needs your usual accounts plus one more, list all of them in that profile.

#### Profile names
- 1 to 64 characters, using `A-Z`, `a-z`, `0-9`, `-` and `_`.
- `api`, `static`, `swagger`, `admin`, `signin-oidc`, `signout-oidc`, `signout-callback-oidc` and `default` are reserved. All but `default` are paths ImmichFrame serves or keeps for itself, so a profile named after one of them could never be opened at `/{profile}` in a browser — the three `-oidc` paths belong to the admin editor's sign-in, and are reserved even if you have not set the editor up. `default` always refers to the configuration outside the `Profiles` block. ImmichFrame will not start if a profile uses one of these names.
- Names are matched case-insensitively, so `/kitchen` and `/Kitchen` reach the same profile. Stick to one spelling anyway: your browser remembers a profile's authentication secret under the name exactly as it appears in the URL, so the other spelling will ask you for the secret again. Two profiles whose names differ only in case are rejected on startup.

#### Authentication per profile
A profile can override `AuthenticationSecret` under its own `General`, so each frame can have its own secret. The browser stores each profile's secret separately, so you authenticate once per profile rather than once for the whole instance.

A profile may also set `AuthenticationSecret: null`, which makes that profile unauthenticated even when your default configuration has a secret. This is allowed on purpose — it lets a frame on your own network skip the prompt — but be deliberate about it: anyone who can reach `/{profile}` then sees everything that profile is configured to show, without a secret.

#### Unknown profiles
A URL naming a profile that is not configured returns a 404. It never falls back to your default configuration, so a mistyped frame URL fails visibly instead of quietly showing the wrong photos.

#### Profiles need a settings file
Profiles can only be declared in `Settings.json`, `Settings.yml` or `Settings.yaml`. Environment variables are flat and can only ever describe one configuration, so an installation configured entirely through environment variables gets the default configuration and nothing else.

### API Key Permissions
For full ImmichFrame functionality, the API key being used needs the following permissions:

- `album.read`
- `album.statistics`
- `asset.view`
- `asset.read`
- `asset.statistics`
- `face.read`
- `memory.read`
- `person.read`
- `person.statistics`
- `tag.read`


### Custom CSS
ImmichFrame can be customized even further using CSS. This will apply to browsers, and apps using WebView (i.e. everything but Frameo and AppleTV):
- Create a custom.css file somewhere on your host server with your desired content, for example:  
```css
#progressbar {  
  visibility: hidden;  
}
```
- Add an entry in your immichframe compose pointing to it:  
```
volumes:  
      - /PATH/TO/YOUR/custom.css:/app/wwwroot/static/custom.css
```


[openweathermap-url]: https://openweathermap.org/appid
