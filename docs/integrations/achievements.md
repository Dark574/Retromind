# Achievements

[Documentation index](../documentation.md)

Achievement integrations are **experimental**. Use the provider-specific setup below for the games you want to track. See [BigMode controls](../user/bigmode.md#controller-and-keyboard-controls) for the Details and achievements action.

## Steam Achievements (Experimental)

Retromind can show the achievement progress recorded by Steam for imported Steam games. Steam remains
responsible for unlocking and synchronizing achievements; Retromind only reads and presents the resulting
progress. The Steam App ID stored during library import provides the game identity automatically, so no
separate per-game identification is needed.

### Connect the Steam account

1. Make sure at least one Steam library path is configured under **Settings -> Integrations -> Steam**.
2. Register a personal Steam Web API key at <https://steamcommunity.com/dev/apikey>. Steam currently requires
   the Steam Mobile Authenticator before a personal key can be registered. If the form requests a domain for
   this local desktop integration, the Retromind project-page host is `dark574.github.io`.
3. Enable Steam achievements below the library paths in the same settings tab.
4. Select one of the locally detected Steam accounts, or enter its 17-digit SteamID64 manually.
5. Enter the Web API key, select **Test connection**, and save the settings.

The profile's game details must be accessible through the Steam Web API. If progress cannot be loaded, check
the account's Steam profile privacy settings. The API key is stored through the system keyring and is never
written to `app_settings.json`, the library, or metadata backups. When no persistent keyring is available,
the key remains available only for the current Retromind session.

### Progress and hidden achievements

Select an imported Steam game to see its completion summary in the desktop detail panel. Expand the list to
view titles, descriptions, icons, unlock state, and unlock time. The shared BigMode achievement browser is
available through the normal Details/Achievements control and can be disabled independently in the Steam
settings.

Locked hidden achievements reveal neither their title, description, nor icon. Retromind only shows how many
hidden achievements remain; their real information appears after Steam reports them as unlocked. Results are
kept in a short-lived memory cache to avoid repeated API calls while browsing, and the last successful progress is
stored locally for offline viewing after a restart. Achievement icons that have been displayed are cached there as
well. Normal library browsing reuses progress for one hour and the mostly static Steam achievement definitions for
30 days. Manual refreshes and completed tracked sessions still request the latest progress immediately. If a watch
process is configured, Retromind refreshes the
selected game's progress automatically after that process exits. Without process monitoring, launching through
Steam remains a delegated handoff without a reliable game-exit signal; use **Refresh** in the desktop details after
returning from the game.

## GOG Achievements (Experimental)

Retromind can show native GOG achievement progress and use the bundled Comet service to synchronize newly unlocked
achievements for compatible games. Sign in under **Settings → Integrations → GOG**, enable the experimental GOG
Galaxy services, and import the game from GOG or link an existing library item through **Store → Link to GOG
game**. Retromind then shows the progress, rarity, unlock times, and privacy-safe hidden achievements in the desktop
details and shared BigMode achievement browser.

The last successful progress response is stored in an account-separated local cache, so it remains available when
GOG cannot be reached after a restart. Cache paths contain a hash instead of the Galaxy user ID and no credentials
are written to the cache. Achievement icons that have been displayed are retained alongside it for offline use.
Normal library browsing reuses progress for one hour; use **Refresh** in the desktop details to request the latest
server state manually. Retromind also refreshes immediately after a completed tracked session.

Comet starts only while Retromind directly tracks an eligible GOG-linked game. Whether a title can unlock and
synchronize achievements depends on the Galaxy SDK included by that game; native Linux, Wine, Proton, and UMU
support therefore varies by title. A Comet startup or synchronization problem does not block the game launch.
Credential-redacted errors are retained in `Tools/Comet/Data/comet-errors.log` for diagnosis.

## RetroAchievements (Experimental)

The RetroAchievements integration is currently **experimental** and has not yet been broadly tested across
the many supported systems, game-file formats, and emulator configurations. Existing functionality should
be usable, but identification or progress display may still expose compatibility gaps. Test reports are welcome.

Retromind can identify compatible game files through RetroAchievements and show the configured user's
achievement progress, badges, points, unlock times, and separate Casual/Hardcore summaries in the desktop
detail panel. BigMode themes can additionally provide a compact progress summary; this can be disabled
independently in the RetroAchievements settings.

Retromind does not unlock achievements itself. Achievement unlocking is handled by a compatible emulator
with RetroAchievements enabled. Configure the same RetroAchievements account in the emulator if you want
the progress shown by Retromind to reflect your gameplay.

### 1. Create and connect an account

1. Create an account at <https://retroachievements.org/>.
2. While signed in, open the account control panel and copy the **Web API key** from its **Keys** section:
   <https://retroachievements.org/controlpanel.php>
3. In Retromind, open **Settings -> Integrations -> RetroAchievements**.
4. Enable the integration and enter your username and Web API key.
5. Select **Test connection**, then save the settings.

Use the Web API key, not an emulator password, Connect API token, or another API credential. The official
[RetroAchievements API guide](https://api-docs.retroachievements.org/getting-started.html) also explains where
to find this key and recommends treating it like a password.

When a system keyring is available, Retromind stores the key there. It is never written to
`app_settings.json`, the library, metadata backups, or the RetroAchievements cache. Without an available
keyring, the key remains available only for the current Retromind session.

### 2. Assign the game system

RetroAchievements identification needs the technical game system in addition to the ROM/disc file:

1. Right-click the category containing the games and open **Settings**.
2. Under **Integrations**, select the correct **Game system** and save.

The assignment is inherited by child categories and games unless they override it. It is independent of the
free-text platform metadata and the selected emulator. Only systems supported by Retromind's bundled
RetroAchievements hashing library are eligible; the mass-identification menu is disabled for unsupported
system assignments.

### 3. Identify games

There are three supported workflows:

- **Single game:** Open **Edit media -> General**, select or inherit the game system, then choose
  **Identify game** in the RetroAchievements section. Save the media entry to retain the match.
- **Existing category:** Right-click the category and choose **Search RetroAchievements (All)...**. The scan
  includes descendant categories, skips games already identified, and retains completed matches if canceled.
- **ROM folder import:** When importing through **Import -> Local folder (ROMs)**, identification runs
  automatically if the integration is configured and the target category has a supported game system.

Identification uses the game file's system-specific RetroAchievements hash rather than its filename. A
compatible dump is therefore required; a correct title alone is not sufficient. Disc images in CHD format
are supported through the bundled decoder.

### 4. View and refresh progress

Select an identified game to see its progress in the right-hand detail panel. The achievement list can be
expanded to show badges, descriptions, points, unlock state, and unlock time. The Default and Prism BigMode themes
show a compact Casual/Hardcore summary after the selection has settled. With the default controls, press
**X / Square** on a controller or **I** on the keyboard to open the detailed achievement browser. Navigate badges
with the D-pad or arrow keys and close it with **X / Square**, **B / Circle**, Backspace, or **Esc**. These inputs
follow their assignments under **Settings → Controls**. Badge images are downloaded lazily when
the detailed view is opened. Retromind refreshes the selected game after a normally tracked play session;
**Refresh** can also be used manually in the desktop view.

Successful progress responses and badge images are cached locally. If RetroAchievements is temporarily
unavailable, Retromind can display the latest cached progress and marks it as cached data. The cache is stored
under `Cache/RetroAchievements` in the portable data root, or under
`Home/.cache/retromind/RetroAchievements` when portable AppImage HOME is enabled.

Thanks to the RetroAchievements team and community for providing the achievement database, Web API, artwork,
and rcheevos library that make Retromind's RetroAchievements integration possible.
