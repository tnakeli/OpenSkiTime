# FIS points-list integration

Public API race-information lookups, separate Member Section personal access tokens for XML test uploads, per-run metadata and optional weather browsing are described in [Results race information](results-race-information.md). The restricted general OAuth2 API is not used.

The Competitors view can read a cached alpine FIS points list offline. Expand **Update from FIS** below the grid and above category rules to stage updates to existing competitors by exact Code match, or select multiple search results and stage new competitors. Both use the same yellow-cell review and atomic **Commit Changes** operation as grid editing and paste. Bulk update skips duplicate local Codes and rows with pending edits, except Code-only rows that need their FIS details filled in. Adding from FIS does not enter a competitor in any competition.

Registrations of Finnish races come from other services, regs.fissi.fi (FIS races) and regs-youth.fissi.fi (other races), each with its own API key; see [Update from fissi.fi](competitors.md#update-from-fissifi).

Category rules remain stored in each portable event-series database. **Save rules for reuse** saves a [named set](competitors.md#save-and-switch-category-sets) on this computer. **Load saved rules (replace)** validates the chosen set and atomically replaces the current series' rules. **Update categories** recalculates the read-only category labels from the current rules and competitor birth year and gender.

The effective-date box defaults to the first competition date when available. The download request uses `yyyy-MM-dd` at `/data-feeds/fis-points-lists/normal/AL/download` and the configured key in `X-CSRF-TOKEN`, following the supplied API example. A downloaded list is validated before replacing the cached original ZIP. The cache is shared across event series under the current user's local application data; downloads occur only on request. Settings stores the API key in Windows Credential Manager, separate from series files.

`ALxxxxhdr.csv` supplies the displayed version and validity dates. `ALxxxxcom.csv` supplies Code and athlete details. `ALxxxxpts.csv` joins by competitor ID and supplies DH, SG, SL, GS and AC points for the search results and read-only competitor grid columns. Blank points are permitted. The provided `ALFP1327F.zip` opened successfully: 10,041 competitor records and 24,513 points rows. FIS points are currently kept in the cached list, not copied to competitor records or the event-series database.

Synthetic parser, downloader and headless desktop workflow tests cover the cache, Code matching, review and Commit. The supplied real ZIP was also opened locally without committing it. A live authenticated FIS download and saving a key in Windows Credential Manager could not be verified in this sandbox account; `CredWrite` returned Windows error 1312 (no logon session). Those steps need verification in a normal interactive Windows account.
