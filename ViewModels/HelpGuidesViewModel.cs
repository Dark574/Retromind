using System.Collections.Generic;

namespace Retromind.ViewModels;

public sealed record HelpWorkflowSection(string Title, string Details);

public sealed record HelpWorkflowGuide(string Title, string Description, string Details)
{
    public IReadOnlyList<HelpWorkflowSection> Sections { get; init; } = [];
}

public sealed class HelpGuidesViewModel : ViewModelBase
{
    public string WindowTitle => T("Help.Window.Title", "Retromind Help");
    public string Title => T("Help.Workflows.Title", "Common workflows");
    public string Intro => T(
        "Help.Workflows.Intro",
        "Choose a topic and expand its guide to see the steps for that task.");
    public string OpenText => T("Help.Workflows.Open", "Open workflow guides...");
    public string CloseText => T("Button_Close", "Close");

    public IReadOnlyList<HelpWorkflowGuide> Guides { get; } =
    [
        new(
            T("Help.Workflow.Downloads.Title", "Download Manager"),
            T("Help.Workflow.Downloads.Description", "Queue a download and pick up where you left off."),
            T("Help.Workflow.Downloads.Details", "")),
        new(
            T("Help.Workflow.Archive.Title", "Game archive"),
            T("Help.Workflow.Archive.Description", "Keep installers and use them again offline."),
            T("Help.Workflow.Archive.Details", ""))
        {
            Sections =
            [
                ArchiveSection("Setup", "How do I set up my archive?"),
                ArchiveSection("Import", "How do I add games I already have?"),
                ArchiveSection("Addons", "How do I organize add-ons and patches?"),
                ArchiveSection("Find", "How do I find files and updates?"),
                ArchiveSection("Versions", "Why do the library and archive show different versions?"),
                ArchiveSection("Delete", "What can I delete?"),
                ArchiveSection("Troubleshoot", "What can I do if something goes wrong?")
            ]
        },
        new(
            T("Help.Workflow.Nodes.Title", "Organize the library into categories"),
            T("Help.Workflow.Nodes.Description", "Decide where your media belong and which launch settings they should share."),
            T(
                "Help.Workflow.Nodes.Details",
                """
                1. Create top-level categories such as Games, Movies or Books in the library tree. Add child categories for systems or collections as needed.
                2. Right-click a category and open Settings / Rename... In General, choose Game system for game identification. The search box beside the list filters by name. Under Launch options, set Default emulator (for this folder).
                3. Child categories and media entries can use their parent category’s settings. Use Advanced launch settings for shared settings and configure exceptions on the individual media entry.
                4. Apply default emulator to existing items switches eligible native entries with no custom launch configuration to the inherited emulator. You can include child categories.

                Each category has its own presentation settings. See Assign BigMode themes for the steps.
                """)),
        new(
            T("Help.Workflow.Shelf.Title", "Use the 3D shelf and magnifier"),
            T("Help.Workflow.Shelf.Description", "Browse covers in 3D, choose packaging and add artwork."),
            T("Help.Workflow.Shelf.Details", "")),
        new(
            T("Help.Workflow.Search.Title", "Search the library and save filters"),
            T("Help.Workflow.Search.Description", "Find media in the current category or across several parts of your library."),
            T(
                "Help.Workflow.Search.Details",
                """
                1. Select a category on the left and type a title or part of it in the search box. To search several categories, open the magnifying glass next to Library. In Global search, use Select nodes... to choose the categories to include.
                2. Open Add field filter using the funnel icon. For example, choose Genre and enter Adventure as the value. Add extends the current search. Replace starts a search with this filter. Use Favorites only to narrow the results further.
                3. Click + (Save term) next to the search box. To reuse the search later, select it from the search box’s list. Retromind also remembers the Favorites only setting for that term. Choose the category scope separately in Global search.
                4. Select a saved search term and click − (Clear term) to remove it from the list.
                """)),
        new(
            T("Help.Workflow.BigModeThemes.Title", "Assign BigMode themes"),
            T("Help.Workflow.BigModeThemes.Description", "Choose what a category looks like when you open it and what it previews in the system list."),
            T(
                "Help.Workflow.BigModeThemes.Details",
                """
                Example hierarchy Games → Commodore 64. Games contains the Commodore 64 category.

                1. Right-click Games and open Settings / Rename... → Presentation & assets. Under BigMode theme, choose System Navigator for a vertical list or System Showcase for a horizontal shelf. Save to use that layout when you open Games.
                2. Open Presentation & assets for Commodore 64. Under System theme (system selection), choose Commodore 64. Its hardware preview appears when you highlight the category in the system list. Both system browsers use the same assignment.
                3. Under BigMode theme on Commodore 64, choose Default for a multi-row cover grid with a large preview or Navigator for a vertical list. New categories use Default. Existing assignments are kept.

                Choose Default under System theme (system selection) for a generic preview with available category artwork. If the category has no artwork, System Showcase can use an image from its media. Set Game system for game identification separately under General.

                To show the top-level categories in a system list, choose BigMode theme for the main level under Settings → General → Appearance. Set the preview on each top-level category.
                """)),
        new(
            T("Help.Workflow.BigModeControls.Title", "Use BigMode"),
            T("Help.Workflow.BigModeControls.Description", "Open Home, search for titles and jump to a letter."),
            T(
                "Help.Workflow.BigModeControls.Details",
                """
                1. Open Big Picture Mode using the screen icon next to Library. Use the D-pad, left stick, keyboard or mouse to select media and categories. To see the current bindings, open System menu → Controller and keyboard. Change bindings under Settings → Controls.
                2. Under Settings → General → Appearance, enable Use the BigMode Home screen. With a theme that supports Home, the Home action switches between Home and the library. Home shows favorites and recently played titles when you have any.
                3. Choose Search in the system menu. Type with a physical keyboard or use the on-screen keyboard. Choose the current category as the search scope if needed. In the results, use Show medium to jump to the entry or Start medium to open it. The hints show the controls for the active part of the search.
                4. Open Alphabet selection from the system menu while browsing a media list. Choose an available letter or title group and confirm to jump there. You can assign shortcuts to Search and Alphabet selection under Controls.
                5. Choose Exit BigMode in the system menu to return to the desktop library.
                """)),
        new(
            T("Help.Workflow.Emulator.Title", "Create and assign an emulator profile"),
            T("Help.Workflow.Emulator.Description", "Save the program and launch arguments once and reuse them for several games."),
            T(
                "Help.Workflow.Emulator.Details",
                """
                1. Open Settings → Emulators. Click +, name the profile and select the emulator under Executable Path.
                2. Under Default Arguments, enter the options to pass to the program. Here is an example for RetroArch with the Snes9x SNES core

                   -L "/path/to/snes9x_libretro.so" "{file}"

                   Replace the example path with the path to your installed core. Retromind replaces the {file} placeholder with the path to the ROM when you launch it.
                3. Select the profile on a media entry under General and save. Right-click the entry and choose Test launch (without tracking).
                4. Once the test works, open the category’s Launch options and set Default emulator (for this folder). Keep shared settings in the profile or category. Set individual options on the media entry.

                A wrapper is an extra program that runs around the launch command, such as gamemoderun or mangohud. The order of wrappers determines how they enclose the final command.
                """)),
        new(
            T("Help.Workflow.RomBulk.Title", "Import a ROM folder and add metadata"),
            T("Help.Workflow.RomBulk.Description", "Prepare the category, then add game information and artwork in one pass."),
            T(
                "Help.Workflow.RomBulk.Details",
                """
                1. Set the game system and default emulator before importing. Right-click the target category and open Settings / Rename... Under General, set Game system for game identification. Under Launch options, set Default emulator (for this folder).
                2. In the category’s context menu, choose Import → Local folder (ROMs)... Select the folder and confirm or edit the comma-separated extensions. To add files without an extension, enable Include files without a file extension. Leave the extension list empty to import only those files. Retromind searches subfolders, skips data files already listed as disc tracks in CUE files and groups recognized disc sets.
                3. Under Settings → Metadata → Providers, configure a suitable service. Under Import, choose the game information and artwork to add and when Retromind may replace existing values.
                4. Right-click the category and choose Search metadata (all)... Select the source and click Launch. The search covers the category and its child categories.

                You can import the same ROM folder again. Retromind adds launch paths that are missing from the target category and keeps your existing entries.

                The summary distinguishes applied matches, missing matches, skipped entries and errors. A provider with a system filter skips entries whose platforms it cannot support or map reliably. For games without a clear match, open Search metadata... and check the results individually.
                """)),
        new(
            T("Help.Workflow.Windows.Title", "Install a Windows game manually"),
            T("Help.Workflow.Windows.Description", "Run the installer first, then use the same Windows environment to start the game."),
            T(
                "Help.Workflow.Windows.Details",
                """
                1. Register Wine or Proton under Settings → Launch if needed. Under Settings → Emulators, create a Wine profile or an UMU profile for Proton. UMU starts Proton outside Steam. For Proton, use the UMU profile in this workflow.
                2. Enable Use per-game prefix (WINEPREFIX) and enter {file} under Default Arguments. A prefix is the folder where Wine or Proton keeps the Windows environment and its files and settings.
                3. Add the installer, such as setup.exe, as a media entry. Under General → Profile, select the profile you prepared and save. Right-click the entry and choose Test launch (without tracking). On the first launch, Retromind creates the prefix. In the installer, Library/Games normally appears as drive R:. If R: is in use, Retromind chooses a free letter.
                4. After installation, reopen the entry. Under General → Launch file, choose Change... and select the installed game’s executable, such as game.exe. Save and test the launch. Keep the same profile and prefix so the game can find its installed files and settings.
                5. If you create a new media entry for the installed game, copy the existing prefix path from Launch options → Prefix (Wine/Proton/UMU) → PrefixPath (relative to Library/). Automatically created prefixes are stored in Library/Prefixes by default. Removing a media entry from the library keeps its prefix.

                A .exe launched as Native through system Wine uses Wine’s default prefix. For this setup, choose the profile with a dedicated prefix and portable games drive.
                """)),
        new(
            T("Help.Workflow.Stores.Title", "Import and manage store games"),
            T("Help.Workflow.Stores.Description", "Add Steam, GOG and Epic games or link entries already in your library."),
            T(
                "Help.Workflow.Stores.Details",
                """
                1. Right-click the target category and open Import. Import Steam games... adds all locally detected Steam games that are missing from that category after you confirm. For GOG or Epic, select one title, several titles or Select all filtered. Confirm with Add selection.
                2. Run the same import again later to add new games. Retromind keeps existing entries in the target category.
                3. To link an existing entry, right-click it and choose Store → Link to GOG game... or Link to Epic Games title... Select the matching game and confirm with Link game. The files, launch options, artwork and metadata stay with your entry.
                4. To change stores, choose Switch to GOG... or Switch to Epic Games... First remove any Retromind-managed installation with Store → Uninstall. The media entry stays in your library.
                5. Under Store, choose Install if the title is not installed yet. For Windows games, select the Wine or Proton version in the install dialog.
                6. Choose Check for GOG updates or Check for Epic Games updates. Update appears when one is available. GOG also offers Reinstall / Switch Version, and Epic offers Repair installation. You can also queue updates in the Download manager.

                Uninstall removes the managed installation and keeps the library entry, shared prefixes and files that cannot be clearly attributed to the installation. A clean GOG reinstall deletes the contents of the game folder, including mods stored there. Back up those files first.
                """)),
        new(
            T("Help.Workflow.Metadata.Title", "Find metadata and artwork"),
            T("Help.Workflow.Metadata.Description", "Add information such as release year, description and artwork from an online database."),
            T(
                "Help.Workflow.Metadata.Details",
                """
                1. Assign the correct game system to the category. An individual media entry can have its own assignment. Under Settings → Metadata → Providers, configure a scraper, a service that retrieves information from an online database. Under Import, choose the data and artwork to add.
                2. Right-click the entry and choose Search metadata... Select the source and, if offered, the correct platform. With the original title, Retromind first tries to identify supported ROMs from the file. If that finds no match, it searches by title.
                3. If there are no matches, check the source and platform. Edit the search text to use the published title, such as Mario Kart 7 instead of Mario Kart 7 (Europe) (Rev 1).3ds. To broaden the search, choose All systems when the filter is available. Compare platform, region and version before applying a result. Try another provider if needed.
                4. Read the message below the results. For ScreenScraper, it can indicate incorrect credentials, a request limit, a connection error or a problem with the provider’s response. Check your settings if access fails. If you have reached a limit, try again later.
                5. Select the information and artwork you want from the result. With ScreenScraper, you can select available PDF manuals, including regional variants, individually. Default for existing media controls which artwork is initially offered for import.
                """)),
        new(
            T("Help.Workflow.Artwork.Title", "Manage images, logos and videos"),
            T("Help.Workflow.Artwork.Description", "Add your own artwork to a media entry and customize a category’s preview."),
            T(
                "Help.Workflow.Artwork.Details",
                """
                1. Select an entry and open it with the Edit pencil icon. In the Media tab, choose Cover for the front image, Wall for a background, Logo for a title image or Videos for a preview. Select the files and click Save. The BigMode theme determines which images and videos are shown.
                2. To remove an attachment, select it in Media and click Delete. Check your selection before saving. Saving can remove the associated file from Retromind’s media folder.
                3. For a category, right-click it and open Settings / Rename... → Presentation & assets → BigMode Artwork (per category). Use Browse... to select a logo, wallpaper or video, then save.
                """)),
        new(
            T("Help.Workflow.Achievements.Title", "Set up and view achievements"),
            T("Help.Workflow.Achievements.Description", "View progress from RetroAchievements, Steam and GOG."),
            T(
                "Help.Workflow.Achievements.Details",
                """
                Achievements are goals you unlock in a game. A web API key lets Retromind fetch account progress from the provider. Keep the key private.

                1. For RetroAchievements, open Settings → Integrations → RetroAchievements. Enable the integration, enter your username and web API key and choose Test connection. Save. If a game has yet to be identified, check its launch file and game system. Choose Search RetroAchievements... on the game. To unlock achievements, use a compatible emulator signed in to the service.
                2. For Steam, open Integrations → Steam. Enable Steam achievements, select a detected account or enter SteamID64. Enter your Steam web API key, test the connection and save. Then select an imported Steam game.
                3. For GOG, open Integrations → GOG Galaxy. Enable GOG Galaxy services for linked games and save. This optional integration uses the bundled Comet service. Whether Comet can synchronize achievements depends on the game and runtime.
                4. Select a game to see its progress in the desktop details when the provider supplies achievements for it. For Steam or RetroAchievements, enable the corresponding BigMode display option if needed. In BigMode, use the displayed achievement shortcut to open the overview when available.

                Retromind stores keys in the system keyring when possible. Without a keyring, they are available for the current session.
                """)),
        new(
            T("Help.Workflow.Parental.Title", "Set up parental controls"),
            T("Help.Workflow.Parental.Description", "Set a password and hide protected content in Retromind."),
            T(
                "Help.Workflow.Parental.Details",
                """
                1. In the library tree, click Setup Lock and choose a password. If the lock is active, use Unlock before marking entries or changing their protection.
                2. Select a media entry and click the key icon in its details. Its tooltip is Toggle parental protection for this item. For a whole category, open Settings / Rename... → General → Parental control. Category protection also covers entries in child categories.
                3. Click Lock in the library tree. Retromind hides protected entries and blocks them from launching there. Use Unlock and enter the password to access them again.
                4. To change the password, open Settings → General → Parental control → Change parental password.

                The lock applies within Retromind. Access to the files through Linux follows the operating system’s permissions.
                """)),
        new(
            T("Help.Workflow.BulkEdit.Title", "Edit several media entries at once"),
            T("Help.Workflow.BulkEdit.Description", "Update shared information such as genre or status in one pass."),
            T(
                "Help.Workflow.BulkEdit.Details",
                """
                1. Turn on Select multiple items in the category view or search results. Mark the entries individually or use Select all shown. Check the number of selected entries.
                2. Open Edit selected... In Metadata, choose Set to enter a value for a field or Clear to remove it. Do not change keeps the field as it is. Under Custom fields, you can set or remove your own fields.
                3. Review the chosen edits and click Apply changes. The edits apply to all selected entries.

                To make a safety backup first, open Settings → Data, enable automatic metadata backups and select Before applying a bulk edit.
                """)),
        new(
            T("Help.Workflow.Statistics.Title", "Use library statistics and the library check"),
            T("Help.Workflow.Statistics.Description", "Review play time and find missing files or unused artwork."),
            T(
                "Help.Workflow.Statistics.Details",
                """
                1. Open Library statistics using the bar chart icon next to Library. Under Scope, choose the entire library or a category. The statistics include play time, launch counts and recently played titles.
                2. Click a statistic such as Favorites to see the matching entries. A title in Most played or Recently played takes you to its library entry.
                3. Open Settings → Data → Check library... Retromind looks for missing launch or media files, unused files in managed media folders and inconsistent entries. Filter the findings if needed or choose Copy report.

                The check only reports what it finds. It leaves files intact. The search for unused media is limited to the media folders Retromind manages for existing categories.
                """)),
        new(
            T("Help.Workflow.MultiDisc.Title", "Set up games with several discs"),
            T("Help.Workflow.MultiDisc.Description", "Keep a game’s discs together and put them in launch order."),
            T(
                "Help.Workflow.MultiDisc.Details",
                """
                1. Right-click the target category and choose Add Media.
                2. In the file picker, select all disc files for the same game at once. Confirm that you want to combine them into one entry and enter a shared title.
                3. Use clear filenames with Disc, Disk or CD followed by a number. Retromind sorts by those numbers. If it cannot recognize the numbering, it sorts by filename.
                4. If your emulator supports playlists, enable Use playlist (.m3u) for multi-disc items in its profile. Retromind creates a portable disc list at launch and passes it through {file}. With the option off, the game starts with Disc 1.

                Select all discs together when creating the entry. On an existing entry, General → Launch file → Change... replaces only the primary launch file. Keep all disc files in the Retromind data folder for a portable setup.
                """)),
        new(
            T("Help.Workflow.Portable.Title", "Move a portable Retromind installation"),
            T("Help.Workflow.Portable.Description", "Take your library, launch settings and custom themes to a new location."),
            T(
                "Help.Workflow.Portable.Details",
                """
                1. Under Settings → Launch, enable Store launch file paths relative to Retromind data folder (portable) before saving launch settings. For files inside the data folder, Retromind can then save paths that start from that folder. Paths to external files still point to their original locations.
                2. Close Retromind and copy the entire portable data folder. Include the AppImage, app_settings.json, retromind_tree.json, Library, Themes, Emulators and Tools. Also copy portable HOME data (the user folder carried with the installation) and the GOG installer archive if you use them.
                3. Open the copy at the new location. Retromind repairs managed Proton prefix links and portable game drives if they still point to the old location. On another computer, re-enter scraper credentials stored in the system keyring.
                4. In the copy, test a directly launched title, an emulated title and a Wine or Proton title before removing the original.
                """)),
        new(
            T("Help.Workflow.Backup.Title", "Back up and restore the library"),
            T("Help.Workflow.Backup.Description", "Save a copy of your library data and decide what to restore."),
            T(
                "Help.Workflow.Backup.Details",
                """
                1. Open Settings → Data. Enable Create automatic metadata backups and choose when they should run. To make one immediately, use Manage backups... → Create backup now.
                2. In Manage backups..., select an archive. Library only restores the library data and keeps your current settings. Library and settings restores both from the archive.
                3. Confirm Restore. Retromind closes after a successful restore and loads the restored data the next time it starts.

                A metadata backup contains the library database and settings. Back up the full data folder separately to protect games, artwork, videos, music, manuals, themes, prefixes and portable HOME data.
                """)),
        new(
            T("Help.Workflow.Diagnostics.Title", "Troubleshoot launch problems"),
            T("Help.Workflow.Diagnostics.Description", "Check which file Retromind starts and which settings it uses."),
            T(
                "Help.Workflow.Diagnostics.Details",
                """
                1. Right-click the entry and choose Test launch (without tracking) when available. This keeps the test out of your play statistics.
                2. Check the process window or right-click the entry and choose View last launch log. The log shows the program, launch arguments, working directory, Wine or Proton version, prefix and exit code. The exit code is the number the program returns when it closes.
                3. Compare the emulator profile and category defaults with the settings on the media entry. Pay particular attention to wrappers, the working directory and environment variables, which pass additional settings to the program.
                4. Check that the file type and launch profile match. A .exe launched as Native on Linux does not use a Retromind Wine or Proton profile. Assign the appropriate profile if you want to start it that way.
                5. If you need help, copy the diagnostics under Settings → Help → Support information. Check a launch log for personal information before sharing it.
                """)),
    ];

    private static HelpWorkflowSection ArchiveSection(string key, string title) =>
        new(T($"Help.Workflow.Archive.{key}.Title", title), T($"Help.Workflow.Archive.{key}.Details", ""));
}
