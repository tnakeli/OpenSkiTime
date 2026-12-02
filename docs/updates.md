# Updates

OpenSkiTime checks openskiti.me for a newer release and tells the operator in Settings > About and with a passive title-bar chip. Installed Windows copies can download and verify an offered installer from About. The operator starts the download.

## What the operator sees

- **Title-bar chip** (`UpdateChipButton`): `Update available`, left of the File menu. It is passive: it never takes keyboard focus, and clicking it opens Settings > About. It is hidden while the application is up to date, while no check has succeeded and after a failed check.
- **Settings > About**, under the version line:
  - `UpdateStatusText`: `Not checked yet`, `Checking for updates…`, `Up to date · checked 10:42`, `OpenSkiTime 0.6.0 is available`, or `Could not check for updates · last checked 10:42` (the time is left out until a check has succeeded).
  - `CheckForUpdatesButton` (**Check now**), disabled while a check runs.
  - `UpdateReleaseNotesLink` (**What's new**): the GitHub release page of the offered version.
  - **Download update** starts the installer transfer for installed Windows copies (with `unins000.exe` next to the application). About shows progress and **Cancel**. The download runs independently of timing capture.
  - **Restart to update** appears after an installed Windows copy verifies a newer installer. Click it when you are ready to close OpenSkiTime and start setup.
  - **Download page** opens the website for portable and development copies and provides a fallback when a download fails. About reports the reason for a failed download and lets the operator retry.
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

## Download verification

Downloads follow HTTPS redirects and are streamed into an updater-owned `.partial` file in the local OpenSkiTime `Updates` directory (normally `%LOCALAPPDATA%\OpenSkiTime\Updates`). The updater enforces the manifest size and SHA-256, verifies Authenticode trust with Windows, checks the verified signer's certificate against the release allowlist and requires the exact product version, including any prerelease suffix. Only then does it rename the file to `.exe` and offer **Restart to update**. Downloading and ordinary close never start setup.

Failed and cancelled downloads remove their temporary file. On startup, installed Windows copies remove updater-owned partial files and installers older than seven days. Other files are preserved.

### Release signing

The desktop allowlist accepts one identity per line. A certificate common name must match exactly, including case. SHA-1 thumbprints are compared after removing whitespace, colons, hyphens and directional marks and ignoring case. The production list pins the Certum release certificate by thumbprint because a publisher common name can be shared across projects. Before switching certificates, ship a desktop release signed by the current certificate that trusts both pins. Verify the signed transition installer from the previously released desktop and rehearse an update from the transition release to an installer signed by the replacement certificate. Users on an older desktop that lacks the new pin can install the transition release or use the official download page for a manual installation. Retire the old pin after the rollout.

Windows verifies the signature and chain using local trust information. The updater skips online revocation checks so the trust step can complete without reaching certificate authority servers. As a result, a revocation that requires an online lookup may go undetected. The desktop repeats the size, SHA-256, Authenticode, signer and exact product-version checks immediately before starting setup.

## Restart and recovery

**Restart to update** requests a normal application close. If OpenSkiTime asks you to save or discard changes, resolve the issue and select **Restart to update** again. Capture and live publishing stop as they do on ordinary close. Start them again after the update.

The desktop keeps the previous and target versions, installer hash, installer log path and open series path, if any, in the local Updates folder. It tracks the installer process ID there to avoid replacing an update attempt while setup is running. A normal startup leaves the pending information alone. Setup uses the desktop process ID to wait for it to exit, writes `install-<version>.log` in the Updates folder, and starts the desktop with `--after-update` after a successful installation.

The restarted desktop consumes the pending information and checks its running version. If it matches, the status line reports the update and OpenSkiTime reopens the previous series through the same flow as **File → Open recent**. About shows the previous version and a **What's new** link. If the series is unavailable, use **File → Open** to locate it. If the running version differs, the status line gives the installer log path. The path and log remain local.

If Windows cannot start setup, OpenSkiTime shows an error. If setup itself fails, read its error and the log. Reopen OpenSkiTime and use **Check now** in About. If the current offer still matches the cached installer, OpenSkiTime verifies it again and offers a new **Restart to update** attempt.

### Release readiness

Before enabling installer downloads for a release, run the desktop verifier against a genuine signed Windows installer and confirm that its `ProductVersion` resource matches the manifest version exactly. Check a stable installer and a prerelease installer. For example, `0.6.0.0` fails for an offer of `0.6.0`, and `0.6.0-beta.1` requires the full prerelease suffix in the resource.

Packaging work in #223 must set the full text version with `VersionInfoProductTextVersion` and implement the wait, log and restart contract. Before stable release, rehearse a signed preview-to-preview update on Windows, including series restoration and failure reporting.

## Tests

- `UpdateVersionTests` (Application): precedence, invalid versions, manifest parsing and the offer rule with independent expected values.
- `UpdateCheckWorkflowTests` (Desktop): request rules against a fake handler and a loopback listener, the view model states (startup delay, About, Check now, offline, cancellation and disposal, off) and the chip and About controls, including portable copies.
- `UpdateInstallerTests` (Desktop): streaming checks, redirects, cancellation, retry and cleanup, Windows trust and signer policy, release pin compatibility, and exact product-version matching.
- `UpdateRestartTests` (Desktop) and the update workflow tests cover the fake process handoff, refused close, launch failure and retry, final verification, startup outcomes and series restoration.
- `UpdateCheckTests` (Desktop E2E): the real window against a local loopback manifest server.
