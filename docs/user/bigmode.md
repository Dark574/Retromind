# BigMode

[Documentation index](../documentation.md)

Open BigMode for a controller-friendly couch or TV layout. The Home screen gives you access to recently played titles, favorites and the library. BigMode returns to the same selection when a tracked game exits. You can also [start the AppImage directly in BigMode](getting-started.md#first-run).

- Large, readable layout for couch / TV usage
- New categories use the Default theme with a multi-row cover grid, a large artwork or video preview, and layered transitions when moving between items
- Gamepad input support with freely assignable BigMode action buttons
- Design and add your own themes through AXAML files

## Controller and keyboard controls

Default controller layout

| Input | Action |
| --- | --- |
| D-pad / left stick | Navigate |
| A / Cross | Select, open, or start |
| B / Circle | Back |
| X / Square | Details and achievements |
| Y / Triangle | BigMode Home screen |
| Guide / Home / PS | Exit BigMode |
| Start / Menu / Options | Open the system menu |
| L1 / LB | Previous page |
| R1 / RB | Next page |
| Unassigned | Open alphabet selection (optional) |
| Unassigned | Open search (optional) |
| Hold L1 + R1 | Request stopping the tracked game session; release and hold again to confirm a forced stop |

Open **Settings → Controls** to reassign the action buttons or either button of the game-stop combination by
pressing the desired button on the connected controller. Directional navigation remains fixed.
Short page presses jump ten entries in library and category lists. Holding a direction on the D-pad or left stick,
or holding an assigned page button, repeats navigation with progressively larger jumps. Repeats stop at the list
edge; release and press again to wrap. Small lists limit the jump size for more precise navigation.
This acceleration applies to library navigation. Home uses its existing pages, and the achievement browser moves
three rows per page action. Page Up and Page Down provide keyboard equivalents for page navigation.
The theme-independent system menu can resume BigMode, open alphabet selection or search, show the active controller layout,
return to the desktop library, or save and exit Retromind after confirmation.

Default keyboard layout

| Key | Action |
| --- | --- |
| Arrow keys | Navigate |
| Enter / Space | Select, open, or start |
| Backspace | Back one library level or go back within the current overlay |
| Esc | Exit BigMode directly |
| I | Details and achievements |
| Home | BigMode Home screen |
| F10 | Open the system menu |
| Page Up / Page Down | Previous / next page |
| Unassigned | Open alphabet selection (optional) |
| Unassigned | Open search (optional) |

Every keyboard action can also be reassigned under **Settings → Controls**. Assignments use individual keys;
modifier combinations such as Ctrl+Key are not supported.

At the top library level and on Home, the Back action keeps BigMode open. Use the dedicated Exit action
or **Exit BigMode** in the system menu to return to the desktop.

Under **Settings → General → Appearance**, turn off **Restore last navigation position on startup** to open BigMode
at the top level of the library every time. Home remains available through its configured action.

## BigMode search

Open **System menu → Search**, or assign **Open search** in **Settings → Controls**. It is unassigned by
default. Search covers the entire library, or the current category and its descendants. It uses the same
[query syntax as desktop search](search-and-sorting.md#power-query) and updates automatically after a 250-ms typing pause.

The shared overlay works with every theme. Its German QWERTZ / English QWERTY keyboard includes case,
numbers, punctuation, accented characters, space, backspace and clear. A physical keyboard can type directly;
Enter or Tab moves to results. Printable action bindings belong to text editing while the search field has focus.

| Existing action | In search (default controller assignment) |
| --- | --- |
| Directions | Move across keys or results; left/right in results moves five entries |
| Select (A / Cross) | Type the selected key, select a region, or **show** the selected result in its actual category |
| Details (X / Square) | Switch letters/symbols; in results, **start** the selected medium through the regular launcher |
| Home (Y / Triangle) | Switch keyboard/results |
| Previous page (LB / L1) | Delete a character; hold to repeat |
| Next page (RB / R1) | Switch entire-library/current-category scope |
| Back (B / Circle) | Results → keyboard; from keyboard, close search |

Custom action assignments apply here too and appear in the contextual hints. Five result rows are visible;
all matches remain scrollable with category breadcrumbs and a range indicator. Browsing results leaves the
library selection and its playing preview untouched. Closing cancels pending work and removes search observation.

## Alphabet selection

While browsing the library, open **System menu → Alphabet selection**, or assign the optional alphabet action
to a controller button or keyboard key under **Settings → Controls**. It is unassigned by default on both devices.
The alphabet entry is disabled on Home; enter the library first.

Use the D-pad, left stick or configured keyboard navigation keys to move through the compact grid. The current entry's group
is preselected. Confirm with your usual Select action to jump and close the grid, or use Back to cancel without
changing the library selection. Moving through the grid does not move the underlying library cursor.

Only groups present in the current visible list are selectable; missing groups are dimmed and skipped.
Accents and umlauts are grouped with their base letters (for example, Ä → A, Ö → O and É → E; ß → S).
Numbers, special characters and international writing systems have additional groups.
The jump selects the first matching entry in the existing visible order, including mixed category/media and
unsorted lists. Media grouping respects Sort Title and the leading-article sorting option. The list order stays
unchanged, and the grid works with shipped and external themes.

See the [Theme Author Guide](../themes.md) for custom AXAML themes and [Video and display](video-and-display.md) for preview playback and display settings.
