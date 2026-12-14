# Search and sorting

[Documentation index](../documentation.md)

## SortTitle
- Retromind sorts media entries by `SortTitle` attribute if it is set.
- If `SortTitle` is empty, Retromind falls back to `Title`.
- This is useful for series ordering (for example: `Series 001 - ...`, `Series 002 - ...`).

## Power Query
- Available in both search fields: global search and local node search.
- Plain text terms search title by default.
- Field terms: `key:value` or `key=value`.
- Metadata and media completeness terms: `has:<field>` and `missing:<field>`.
- Year comparisons: `year:>=YYYY`, `year:>YYYY`, `year:<=YYYY`, `year:<YYYY` (or exact `year:YYYY` / `year=YYYY`).
- Logical operators: `AND`, `OR`, `NOT`, and parentheses `(` `)`.
- Space between terms is treated as `AND`.
- In mixed queries, plain terms still search title (example: `zelda AND platform:switch`).
- Use quotes for values with spaces (example: `developer:"Treasure Co. Ltd."`).

Supported keys (aliases included):
- `title`, `sorttitle`, `description`/`notes`, `developer`, `publisher`, `platform`, `source`
- `genre`, `series`, `releasetype`, `playmode`, `players`/`maxplayers`
- `status`/`state`, `year`, `date`/`released`, `tag`/`tags`, `id`, `favorite`, `played`/`started`, `store`, `gogupdate`
- Media fields: `cover`, `wallpaper`, `logo`, `video`, `marquee`, `music`, `banner`, `bezel`, `controlpanel`, `manual`, `screenshot`
- `played:true` matches an item when it has a launch count, recorded play time, or a last-played timestamp;
  `played:false` matches items without any of that play evidence.
- Custom fields:
  - `cf:<text>` searches custom field keys and values.
  - `cfk:<text>` searches only custom field keys.
  - `cfv:<text>` searches only custom field values.
  - `cf.<fieldname>:<text>` searches a specific custom field key (example: `cf.rating:5`).

Examples:
- `zelda` -> title-only search
- `platform:snes AND developer:nintendo`
- `maxplayers:2 AND status:completed`
- `year=1998 favorite=true`
- `status:incomplete AND played:true`
- `status:incomplete AND played:false`
- `year:>=1995 AND year:<2000`
- `missing:genre OR missing:developer`
- `missing:logo OR missing:music`
- `has:genre AND NOT genre:unknown`
- `store:gog AND gogupdate:true` (or the shorthand `has:gogupdate`)
- `(genre:platformer OR genre:metroidvania) AND NOT missing:rating`
- `cf.rating:5`
- `zelda AND platform:switch`
