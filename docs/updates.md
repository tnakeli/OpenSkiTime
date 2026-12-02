# Updates

OpenSkiTime checks openskiti.me for a newer release and tells the operator in Settings > About and with a passive title-bar chip. This version only checks and informs; it does not download, verify or run an installer. The full design, including the later download and installation steps, is in [Automatic updates implementation plan](automatic-updates-plan.md).

## What the operator sees

- **Title-bar chip** (`UpdateChipButton`): `Update available`, left of the File menu. It is passive: it never takes keyboard focus, and clicking it opens Settings > About. It is hidden while the application is up to date, while no check has succeeded and after a failed check.
- **Settings > About**, under the version line:
  - `UpdateStatusText`: `Not checked yet`, `Checking for updates…`, `Up to date · checked 10:42`, `OpenSkiTime 0.6.0 is available`, or `Could not check for updates · last checked 10:42` (the time is left out until a check has succeeded).
  - `CheckForUpdatesButton` (**Check now**), disabled while a check runs.
  - `UpdateReleaseNotesLink` (**What's new**): the GitHub release page of the offered version.
  - `UpdateDownloadPageLink` (**Download page**, `https://openskiti.me/download/`): shown for copies the installer did not install, that is, without `unins000.exe` next to the executable (portable ZIP, development builds).
- A failed check (offline, timeout, error status, redirect, oversized or invalid manifest) appears only in About. It never shows a dialog, a chip or a status-bar error.

## When it checks

About 30 seconds after the main window opened, whenever Settings > About is opened, and on **Check now**. There is no other schedule. Checks run off the UI thread, so they never delay startup, rendering or timing capture. Closing the application cancels a running check; a cancelled check is not a failure.

## The request

One HTTPS GET of `https://openskiti.me/updates/v1/latest.json`:

- no redirects (any redirect is a failed check), no cookies, no query string, no request body and no race data;
- `User-Agent: OpenSkiTime/<version>`;
- a 10 second timeout and a 16 KB response limit (a larger `Content-Length`, or a body that is still running after 16 KB, fails the check);
- never the GitHub API.

## Manifest

```json
{
  "version": "0.6.0",
  "windowsInstaller": {
    "size": 290898632,
    "sha256": "<64 lowercase hex digits>"
  }
}
```

Parsing is strict and typed (`OpenSkiTime.Application.Updates.UpdateManifest`): the file is at most 16 KB, `version` is a Semantic Versioning string, `windowsInstaller.size` is an integer greater than 0 and `windowsInstaller.sha256` is exactly 64 lowercase hex digits. Missing, wrong-typed, invalid or oversized input is rejected. Unknown properties are ignored, so fields can be added later. The manifest contains no URLs: the release notes address `https://github.com/tnakeli/OpenSkiTime/releases/tag/v<version>` and the installer address are derived from the validated version only.

## Which version is offered

`ReleaseVersion` implements Semantic Versioning 2.0.0 precedence: `0.10.0` is newer than `0.9.0`, `0.6.0` is newer than `0.6.0-preview.2`, and numeric pre-release identifiers compare as numbers (`preview.10` is newer than `preview.9`). Build metadata (`+abc123`) is ignored. The offer rule (`UpdateOffer`) then applies:

- an equal or older version is never offered, so the application never downgrades;
- in production only stable `vX.Y.Z` versions are offered; a computer running a preview is offered the next stable version;
- a rehearsal (explicit manifest override, below) may also offer a pre-release, because the release rehearsal serves a hand-written manifest for a preview.

## OPENSKITIME_UPDATE_MANIFEST

For developers and automation only; it is not a user setting.

| Value | Effect |
|---|---|
| unset or blank | The production manifest address. |
| `off` | No update request is ever made and About shows no update controls. Tests, E2E (`tests/OpenSkiTime.Desktop.E2E/DesktopApp.cs` sets it by default), demonstrations and screenshots use it. |
| `https://...` or `http://127.0.0.1[:port]/...` | Replaces the manifest address for a rehearsal; pre-releases may be offered. The address must have no query string, fragment or user information. |
| anything else | Treated as `off`, so a mistyped value never sends a request to another host. |

## Not included yet

Downloading the installer, Authenticode and hash verification, pending-update handling and starting the installer are separate steps of the plan.

## Tests

- `UpdateVersionTests` (Application): precedence, invalid versions, manifest parsing and the offer rule with independent expected values.
- `UpdateCheckWorkflowTests` (Desktop): request rules against a fake handler and a loopback listener, the view model states (startup delay, About, Check now, offline, cancellation and disposal, off) and the chip and About controls, including portable copies.
- `UpdateCheckTests` (Desktop E2E): the real window against a local loopback manifest server.
