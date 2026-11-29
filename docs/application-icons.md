# Application icons

OpenSkiTime uses the existing dark teal mountain mark from the public website. Live Timing uses a blue stopwatch with broadcast waves and an amber signal dot, so the two applications are distinguishable in Explorer, shortcuts, taskbar entries and window titles.

The source SVGs, 256 px PNG previews and Windows ICO files live in `assets/icons/`. Each ICO contains transparent 32-bit PNG frames at 16, 24, 32, 48, 64, 128 and 256 px. The executable resource is set with `ApplicationIcon`; the two Avalonia applications also embed the matching resource for their windows. The live control panel, worker and server share the live icon. The isolated Timy USB host uses the main application icon.

The Windows installer uses the main icon for setup and the installed executable for its uninstall entry. Start-menu shortcuts use their target executable's embedded icon.

To regenerate the checked-in ICO and PNG files from their SVG sources on Windows:

```powershell
./scripts/Generate-AppIcons.ps1
```

Builds use the checked-in ICO files and do not need an image conversion dependency. Icon generation uses only PowerShell and Windows System.Drawing. The small SVG renderer deliberately supports the simple shapes used by these two marks and rejects unsupported elements.

## Live timing web icons

The live timing server's pages (`/` and `/r/{id}`) declare their own icon so browser tabs, bookmarks and phone home screens do not show a generic icon. The files live in `src/OpenSkiTime.LiveTiming.Server/wwwroot/` and are rendered from `assets/icons/live-timing.svg` with the same shapes as the application icon:

- `favicon.svg` is a copy of the SVG source, used by current browsers.
- `favicon.ico` holds PNG frames at 16, 32 and 48 px for `/favicon.ico` requests and older browsers.
- `apple-touch-icon.png` is 180 × 180 px, a full opaque square on the `#225eaa` background without rounded corners or transparency, because iOS rounds the corners itself and shows transparent pixels as black.

`index.html` links them with absolute paths. The server serves them itself, so Local keeps working without the Internet, and caches them for a day (`Cache-Control: public, max-age=86400`) like the bundled flag font. Every other response stays `no-store`.

`scripts/Generate-AppIcons.ps1` does not generate these three files yet. They are checked in; when `assets/icons/live-timing.svg` changes, regenerate them by hand from the SVG.
