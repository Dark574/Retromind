# Metadata scrapers

[Documentation index](../documentation.md)

Use metadata providers to fill in descriptions, artwork and other details for individual items or whole categories. The options below describe what Retromind can import and how to set up provider access.

## API keys and secrets
Retromind does **not** bundle personal user API keys. Providers that require personal credentials read them
from the scraper configuration in the settings dialog. Official builds do embed Retromind's application-level
ScreenScraper access, while an optional personal ScreenScraper account is configured separately by the user.
OpenLibrary does not require credentials, and the Google Books API key is optional.

Scraper API keys, passwords, and client secrets are stored in the current computer's system keyring. After a
successful migration they are no longer written to `app_settings.json`. Newly created metadata backups exclude
scraper credentials even when an encrypted legacy copy remains in the current settings. Scraper profiles,
usernames, client IDs, and preferences remain portable. After moving a portable Retromind library to another
computer, enter its scraper secrets again. Existing encrypted settings values are migrated automatically only
after Retromind has written and verified them in the keyring; if the keyring is unavailable, the legacy copy is
retained to prevent data loss. Older settings copies and backup archives can therefore still contain the former
reversibly encrypted values; delete those copies or rotate the affected credentials if they may have been exposed.

## Scraper metadata coverage

The table below shows which metadata fields are currently populated by each provider.
`Source` is populated for all providers.

| Provider | Description | ReleaseDate | Rating | Developer | Genre | Platform | Publisher | Series | ReleaseType | SortTitle | PlayMode | MaxPlayers | CustomFields |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| IGDB | yes | yes | yes | yes | yes | yes | yes | yes | yes | yes | yes | - | `IGDB.Slug` |
| TheGamesDB | yes | yes | yes | yes | yes | yes | yes | - | - | - | - | yes | - |
| TMDB | yes | yes | yes | - | - | - | - | - | yes | yes | - | - | - |
| OpenLibrary | - | yes | - | - | - | - | yes | yes | yes | yes | - | - | - |
| Google Books | yes | yes | - | - | - | - | yes | - | yes | yes | - | - | - |
| ComicVine | yes | - | - | - | - | - | yes | yes | yes | yes | - | - | `IssueNumber`, `StartYear` |
| SteamGridDB | - | - | - | - | - | - | - | - | - | - | - | - | - |
| ScreenScraper | yes | yes | yes | yes | yes | yes | yes | - | - | - | - | yes | - |

Notes:
- `CustomFields` are provider-specific key/value pairs and may vary by API response quality.
- Missing values are normal when the upstream provider does not return that field for a specific item.
- SteamGridDB is an artwork-focused provider and currently supplies cover, wallpaper and logo assets.
- ScreenScraper can additionally supply preview-video assets when they are available. Preview-video imports can be enabled separately in the scraper import settings and are supported by both manual and bulk scraping.
- ScreenScraper automatically attempts exact ROM identification during manual and bulk metadata searches when a
  supported technical game system and an existing primary game file are available. It sends the file size plus
  CRC32, MD5 and SHA-1 in one API request. A successful match avoids a separate title request; unknown ROMs fall
  back to a system-constrained title search, while unsupported or incomplete items use ordinary title search.
  ScreenScraper bulk jobs run sequentially to respect conservative account limits.
- **Known ScreenScraper limitation.** A title search for *Metroid: Zero Mission* may return only ROM hacks.
  In the manual metadata dialog, search for `Metroid` with the Game Boy Advance filter and choose the original release.
- Providers can expose optional preview and result-enrichment capabilities. The manual dialog loads
  lightweight result previews first and requests fuller data only for the selected result; bulk scraping
  enriches only an accepted match.
- TheGamesDB bulk searches use only the first probability-ranked result page, resolve supplemental names and artwork
  only for accepted matches, and reuse resolved names during the current session. The operation runs sequentially
  and stops when TheGamesDB reports that the configured key's request allowance has been exhausted.
- Manual scraping lets you choose individual changed metadata fields and media assets. Existing media is retained,
  and selected new media is added as another variant instead of replacing it.
- EmuMovies is currently not listed here because its API is being reworked.

## Where to get API keys

You need to create your own API keys on the respective provider pages:

- **TMDB (The Movie Database)**
  Create a free account at:
  https://www.themoviedb.org/
  Then go to *Settings → API* in your profile and request an API key (v3 auth).
  Enter this key in the TMDB scraper configuration in Retromind.

- **IGDB (via Twitch Developer)**
  1. Create a Twitch Developer account:
     https://dev.twitch.tv/
  2. In the Developer Console, create an application to obtain:
    - `Client ID`
    - `Client Secret`
  3. Enter both values in the IGDB scraper configuration in Retromind.

- **TheGamesDB**
  1. Create an account at <https://thegamesdb.net/>.
  2. Log in and obtain your key from <https://api.thegamesdb.net/key.php>.
  3. Enter the key in the TheGamesDB scraper configuration in Retromind.

- **SteamGridDB**
  1. Create an account at:
     https://www.steamgriddb.com/
  2. Generate a personal API key under *Preferences → API*:
     https://www.steamgriddb.com/profile/preferences/api
  3. Enter the key in the SteamGridDB scraper configuration in Retromind.

- **ComicVine**
  1. Create a ComicVine account.
  2. Log in and obtain your key from <https://comicvine.gamespot.com/api/>.
  3. Enter the key in the ComicVine scraper configuration in Retromind.

- **Google Books (optional)**
  The Google Books API can be used without a key in many cases, but you may
  configure an API key to raise limits:
  https://console.cloud.google.com/apis/library/books.googleapis.com
  Create a project, enable the Books API, and create an API key. Enter it in
  the Google Books scraper configuration in Retromind.

- **ScreenScraper (recommended)**
  1. Create a personal account at <https://www.screenscraper.fr/>.
  2. Enter your ScreenScraper username and password in Retromind.

  Official Retromind builds already contain the separate application credentials approved for Retromind.
  A personal account is therefore not an application key, but it provides the user's own quota and makes access
  more reliable when anonymous API access is restricted. Both account fields must be entered together or both
  left empty.

Each user is responsible for their own API keys and must comply with the
respective provider terms of service.
