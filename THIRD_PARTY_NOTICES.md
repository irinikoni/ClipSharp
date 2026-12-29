# Third-Party Notices

ClipSharp includes or interacts with the following open-source projects and assets:

## Bundled / NuGet Runtime Dependencies
- **DemoFile.Game.Cs** (`0.47.1`) - MIT License - Source 2 `.dem` parser.
- **Google.Protobuf** (`3.22.1`) - BSD-3-Clause License - protobuf wire codec for Steam CM/GC messages.
- **Microsoft.Data.Sqlite** (`10.0.16`) & **SQLitePCLRaw.lib.e_sqlite3** (`2.1.14`) - MIT / Apache-2.0 / Public Domain (SQLite) - local SQLite ledger.
- **SharpCompress** (`1.0.0`) - MIT License - `.dem.bz2` decompression.
- **System.Security.Cryptography.ProtectedData** (`10.0.16`) - MIT License - Windows DPAPI secret storage.
- **Microsoft Edge WebView2 Loader** (`WebView2Loader.dll`) - BSD-style / Microsoft WebView2 Runtime SDK license.

## Embedded Fonts (SIL Open Font License 1.1)
- **Albert Sans** (`albert-sans.woff2`)

## Downloaded Separately On Demand (Not Bundled)
- **FFmpeg** - LGPL / GPL (user-installed per machine into `%LOCALAPPDATA%\ClipSharp\deps`).
- **f0e/blur** (`blur-cli`) - GPL-3.0 (optional motion-blur pipeline installed into `%LOCALAPPDATA%\ClipSharp\deps`).
- **HLAE / advancedfx** - MIT (optional, hides the spectator bar; SHA-256-checked release installed into `%LOCALAPPDATA%\ClipSharp\deps`).
- **SteamRE/DepotDownloader** (`3.4.0`) - GPL-2.0 (optional SHA-256-pinned delta archiver installed into `%LOCALAPPDATA%\ClipSharp\deps`).

## Reference Recoil Data
- **CS2 `1.41.9.0` ideal spray compensation coordinates** (`AK-47`, `M4A1-S`, `M4A4`) displayed in Coach → Spray Pattern - sourced from measured degree tables at `https://imbaboost.com/tools/cs2-recoil-patterns`.

## Counter-Strike 2 Equipment & UI Icons
- **53 Panorama SVG icons** under `src/ClipSharp.App/wwwroot/icons/cs2/` (weapons, grenades, equipment, `kill_headshot`, `crosshair`, `shield`, `map_smoke`, `trophy`) - Counter-Strike 2 game assets © Valve Corporation, tracked via `https://github.com/Juknum/counter-strike-icons` for informational display inside ClipSharp. Not covered by this repository's MIT License.

## Counter-Strike 2 Radar Overviews
- **12 compressed radar WebP images** under `src/ClipSharp.App/wwwroot/radars/` (`de_dust2`, `de_mirage`, `de_inferno`, `de_nuke`, `de_ancient`, `de_anubis`, `de_overpass`, `de_vertigo`, `de_train`, `de_cache`, `cs_office`, `cs_italy`) and overview projection metadata (`pos_x`, `pos_y`, `scale`) - Counter-Strike 2 game assets © Valve Corporation, tracked via `https://github.com/MurkyYT/cs2-map-icons` for offline heatmap display inside ClipSharp. Not covered by this repository's MIT License.
