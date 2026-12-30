# Website, live hosting and Windows releases

## Scope and deployment status

This repository contains the website, infrastructure, deployment workflows and Windows packaging and signing. Keep them beside the application: source changes, release metadata and deployment reviews then refer to the same commit. No separate private deployment repository is required. Secrets are in Azure and GitHub environment secrets, never source.

The target domain is **openskiti.me**, not openskitime.me. The live service runs in **Sweden Central** (`swedencentral`). The website's template default control-plane region is West Europe, subject to subscription eligibility and capacity. On 2026-10-03 Azure rejected West Europe for this subscription; East US 2 passed live ARM validation and was selected explicitly for bootstrap. Use `-WebsiteLocation eastus2` when repeating this deployment. Static Web Apps distributes static content globally; this website has no Functions backend. It does not promise Sweden-only delivery of website assets. See [Static Web Apps FAQ](https://learn.microsoft.com/en-us/azure/static-web-apps/faq).

Infrastructure scripts are prepared for authenticated bootstrap. A successful local build does not establish an Azure deployment, DNS change or production acceptance. Record actual acceptance below after bootstrap.

| Address | Host | Configuration |
|---|---|---|
| `https://openskiti.me` | Azure Static Web Apps | Free plan, managed TLS |
| `https://www.openskiti.me` | Same Static Web App | Second custom domain, managed TLS; pages declare the apex canonical URL |
| `https://live.openskiti.me` | Azure Container Apps | Consumption, Sweden Central, 0.5 CPU / 1 GiB, zero to one replica, single active revision, managed TLS |

There is no ACR, cloud database, Redis, Azure SignalR Service, paid workload profile or Log Analytics workspace in these templates. Environment application-log destination is `none`. Log Analytics primarily incurs ingestion/retention charges, rather than adding application-process memory. Live state itself uses server RAM.

## Costs and scale to zero

The Azure consumption grants and Free website limits apply monthly, across the relevant billing scope. With `minReplicas=0`, no traffic between races and usage within the grants, live compute can cost effectively zero. This is not a guaranteed zero bill: ongoing publishers/viewers, WebSockets, bandwidth, other subscription usage and changed pricing can incur charges. Keep `maxReplicas=1`; this RAM-only service cannot safely run multiple replicas. Refer to [Container Apps billing](https://learn.microsoft.com/en-us/azure/container-apps/billing) and [scaling](https://learn.microsoft.com/en-us/azure/container-apps/scale-app).

Scaling to zero, container replacement or restart loses published state. Stable signing keys allow an active desktop publisher to restore the same session by sending a full snapshot. A stopped publisher does not restore a view automatically. First requests can experience a cold start. An active publisher performs health checks, so it may keep the service running throughout a race even without viewers. Do not configure a frequent external uptime poll if the intent is to sleep between races. Cloud outages do not affect local timing capture.

Azure budgets are **monthly alerts in the subscription billing currency**, not spending caps. The default budget template amount is 20; change it deliberately. The domain registration/renewal is a separate registrar charge, normally annual. Free Cloudflare DNS does not make domain registration free. No numeric estimate here is a Sweden-specific price quotation.

Optional resource-group budget:

```powershell
# Dates and email are account configuration, not credentials. Use the first day of the current billing month.
az deployment sub create --location swedencentral --template-file deploy/azure/budget.bicep `
  --parameters resourceGroupName=openskitime-production amount=20 `
    'contactEmails=["YOUR-ALERT-EMAIL"]' startDate=YYYY-MM-01 endDate=YYYY-MM-01
```

Use an end date later than the start date. Azure may require time before cost data and budget alerts become available. Trial credit is temporary; inspect its expiry and billing/spending-limit settings separately.

## Website development

The AI control guides at `/ai/` and `/fi/tekoaly/` are published with the first stable desktop installer that supports them (0.8.0). The site also gates their links, screenshot, FAQ entries, structured data and privacy text on the installer selected for download. A build with an older release, a preview or no release metadata omits them. Set `OPENSKITIME_RELEASE_FILE` to the release metadata file for both the build and the check when testing a specific release. The website tests use synthetic releases to check both sides of this boundary, including switching back to an older release in the same output folder.

The dependency-free Node builder publishes English and Finnish home pages, Windows downloads (`/download/` and `/fi/lataa/`), first-race guides (`/guide/` and `/fi/opas/`), the [Live API](live-timing.md#live-api), privacy and code signing policies, the dated field test summary and a noindex 404. The illustrated TIMY3, EET and timing report guides are paired under `/guide/` and `/fi/opas/`. Keep English and Finnish task routes together in `taskRoutes` in `website/build.mjs`. Each task links to its video in the tutorial index, and each index links back to the corresponding guide. Update introductory answers, version limits and screenshots together. Keep field observations separate from simulated examples and bench results.

The tutorial indexes at `/tutorials/` and `/fi/opetusvideot/` use `website/tutorials.mjs`. Each language has its own YouTube ID, ISO 8601 upload timestamp including offset and duration in seconds. Use the public watch page's `uploadDate` and `itemprop="duration"` for that ID. Do not copy the other language's date or the local render duration. Set the ID to null until the recording is published. Wrap a guide link to a recording in `{{#recording:settings}}...{{/recording}}` using its task key. Both directions of the link are then active only for a published recording in that language. Preserve the task key for links such as `/tutorials/#b-clock`. The visible index and its ItemList of VideoObjects use the same recordings. YouTube thumbnails occur only in structured data. The site uses local screenshots and posters and links to YouTube without loading a third-party player. There are no visitor scripts, forms or analytics cookies.

The document language and reciprocal alternates describe each translation. The SoftwareApplication on both home pages describes the same English desktop. Race radio has Finnish audio and embedded English captions. The home pages carry WebSite, SoftwareApplication, SoftwareSourceCode, VideoObject and FAQPage data. Subpages carry BreadcrumbList and instructions also carry TechArticle. The FAQ in `website/faq.mjs` supplies the HTML, JSON-LD and full text. The builder fills the current release into `website/llms.txt`. The extended `llms-full.txt` includes the FAQs, getting-started guide, task guides and field tests. `website/guide-text.mjs` preserves lists and resolves links against each page. The checker validates their targets and fragments as well as canonical routes, titles, descriptions, alternates and tutorial metadata.

Sharing previews use `docs/screenshots/og-image.png` (1200×630). It, `website/apple-touch-icon.png` (180×180) and `website/favicon.ico` (32 and 48 px) are static images drawn from the favicon shapes and the overview screenshot; regenerate them if the logo or the overview screenshot changes. Sitemap dates come from the committed page source and relevant shared content (screenshots used in the page, FAQ, tutorial listings or embedded Live API readers). Both home pages, both AI guides and both download pages display the version and also consider the offered release date. The getting-started guides, both tutorial indexes and the privacy page count [the 0.8.0 release](https://github.com/tnakeli/OpenSkiTime/releases/tag/v0.8.0) on 29 December 2026 once, when their AI sections became available. Later installer releases alone leave those pages unchanged. A builder-only commit leaves these dates alone. `website/lastmod.mjs` omits uncertain dates, including in shallow checkouts, for uncommitted content and without Git. The deployment checks out full history. After each deployment, `website/indexnow.mjs` submits the sitemap URLs to IndexNow (Bing and other participating engines). Its key in `website/indexnow-key.txt` is public by design; the step waits until the deployed key file matches and never fails the deployment. Google Search Console is verified with a DNS TXT record; register Bing Webmaster Tools separately (it can import the Google verification).

`staticwebapp.config.json` uses `trailingSlash: "auto"`, so `/download` redirects to `/download/`. The explicit public `/` rule must precede the permanent redirects from `/index` and `/index.html`. [Static Web Apps](https://learn.microsoft.com/en-us/azure/static-web-apps/configuration#routes) can also match an index file rule to the directory itself. Verify the served root returns 200 and each alias reaches it in one hop after deployment. Azure may normalize paths before applying rules. Set `openskiti.me` as the Static Web App's default domain (Azure portal: Custom domains → Set default) so that `www.openskiti.me` and the generated `azurestaticapps.net` hostname redirect to the canonical apex domain; `Configure-Domains.ps1` does not set this.

Security headers are in `website/staticwebapp.config.json`. Download links are generated from the newest published stable `vX.Y.Z` release with the expected upstream installer. The download card shows that version as its heading with the release date, its button says "Download X.Y.Z for Windows", and the English and Finnish landing-page buttons name the version; `website/check.mjs` verifies this when the build had a release. While no stable release exists, the newest `vX.Y.Z-preview.N` release is offered instead, labelled as a preview with a backup-timing warning. Without either, the site offers source instructions.

```powershell
node website/build.mjs
node website/check.mjs
node --test scripts/tests/*.test.mjs
node --test website/tests/*.test.mjs
npm ci --ignore-scripts --prefix website/quality
node website/quality/check.mjs --all
node website/preview.mjs
# Open http://127.0.0.1:4173
```

### Update manifest

For a stable `vX.Y.Z` release (not a prerelease, not a draft) `website/build.mjs` writes `/updates/v1/latest.json` with only the version and the Windows installer asset's `size` and `sha256`: `{"version": "X.Y.Z", "windowsInstaller": {"size": <bytes>, "sha256": "<64 lowercase hex>"}}`. Both values come from the release data (`size` and `digest` of the `OpenSkiTime-X.Y.Z-win-x64-setup.exe` asset); the manifest contains no URLs. A missing, non-SHA-256 or malformed digest, or a missing or non-positive-integer size, fails the build. A preview fallback or a build without `OPENSKITIME_RELEASE_FILE` writes no manifest, and the build removes any `updates/` output of an earlier build. `staticwebapp.config.json` serves `/updates/*` with `Cache-Control: no-cache`, and `website/check.mjs` verifies the manifest against the release file and that rule. The manifest is published by the website deployment that `windows-sign.yml` runs after the release is public. See [Automatic updates](automatic-updates-plan.md#update-manifest).

The tests in `website/tests/` use synthetic release data and build into temporary folders (`OPENSKITIME_WEBSITE_DIST`), never `website/dist`. Run them with `node --test website/tests/*.test.mjs`; the Website CI job runs them too.

The local quality check samples four routes by default. CI runs `--all` against every canonical sitemap route on mobile and desktop. It builds a separate copy in the runner’s temporary directory using the synthetic stable installer from `website/tests/release-fixture.mjs`. This covers the release-gated AI guides without downloading a release or publishing test metadata. For local checks of the real offer, use the same release metadata for the build and checker.

### Search and directory checks

Run the following searches after indexing and again after the 28-day comparison period. Record the date, interface language, service, cited pages and factual errors. Treat each search as a sample.

| Search | Check the answer against |
| --- | --- |
| `club ski race timing software` | [Club start blocks and per-class rankings](https://openskiti.me/guide/#start-list) |
| `alppihiihdon seurakilpailu ajanotto` | [Finnish registration and start list instructions](https://openskiti.me/fi/opas/#prepare), including separate registration services |
| `alppihiihdon ajanotto-ohjelma lataa` | [Finnish Windows download](https://openskiti.me/fi/lataa/) and the installer version |
| `free alternative to Split Second ski timing` and `open source Vola Ski alternative` | [Supported race formats](https://openskiti.me/#race-formats), Windows and clock requirements, independent main timing and hosting costs. Avoid claims of file compatibility or feature parity without tests. |

On 30 December 2026 a public search found the [OpenDeer listing](https://opendeer.net/en/repo/tnakeli/openskitime) dated 6 October, which still described FIS submission as test-only. The sample did not identify a verified [AlternativeTo](https://alternativeto.net/) or [OpenAlternative](https://openalternative.co/) entry or an independent club report. Recheck the directories before submitting a listing. Cite a club or organizer only if it publishes its own account. A mirrored GitHub description is not independent field evidence.

Suggested directory description for the current release:

> OpenSkiTime is free, MIT-licensed alpine ski race timing software for Windows 11. Organizers can import spreadsheet entries, prepare club or FIS start lists, time runs offline and produce results and PDF reports. Online spectator publishing requires an organizer-provided server. For 2026/27 use OpenSkiTime alongside independent main timing.

`winget search --query OpenSkiTime --source winget` returned no match on 30 December 2026. A [WinGet package submission](https://learn.microsoft.com/en-us/windows/package-manager/package/repository) is a distribution change. It requires a tested manifest for the published installer, an upstream pull request and a plan for new releases. Verify install, upgrade, uninstall and per-user behavior on a clean Windows system before offering a WinGet command.

### Monitoring after publication

After publication, check the deployed routes, redirects and IndexNow result. Record the deployment date and compare the following 28 days with the preceding 28 days. In Search Console, compare non-brand clicks and impressions by task page and language. In Bing Webmaster Tools, check AI Performance citations and cited URLs. Repeat the TIMY3, EET, reporting and OpenSkiTime AI setup queries after indexing. Check whether answers preserve the main timing requirement and distinguish test submissions from normal ones. Record the locale, search service and season when interpreting changes.

Before publication, review the website on a desktop and narrow/mobile viewport. Local HTML/link checks are not a substitute for browser review. Every application release triggers a rebuild after publication, so installer links cannot get ahead of release publication. Once a stable release exists, later previews remain available on GitHub Releases but do not replace the stable website download.

## Security boundaries

Use a public source repository for the free OSS setup. Private repositories require a GitHub plan that supports the intended protection features and a separate public distribution plan. Bootstrap refuses a private repository rather than assuming its environments/rules are enforced. Changing visibility also publishes history; scan it for secrets and personal data first. The scripts never change visibility themselves.

`Configure-Repository.ps1` restricts production environments to approved branches/tags, requires master PRs with code-owner review and successful Secrets / Website / Windows tests / Infrastructure / Windows security / Container security checks, allows merge commits only (each merge then gets its own complete master run) without requiring a branch to be up to date, enables secret scanning with push protection, Dependabot alerts/security updates and immutable releases, blocks branch deletion/force pushes, and reserves `v*` / `live-v*` tag creation, replacement and deletion for repository administrators. The sole maintainer can bypass branch rules through a PR to avoid requiring self-approval. Administrators remain inherently trusted and can change repository settings. Keep administrator/collaborator membership small and use MFA. See [software supply-chain checks](software-supply-chain.md) for SBOM generation, CVE gates, weekly checks and coverage limits.

PR CI runs for pull requests to master. It has read-only permissions and no deployment environments. There is no `pull_request_target` pipeline. Actions are pinned to commit SHAs, with Dependabot updates requiring review. Fork workflows cannot publish official artifacts because of the upstream repository guard. Production images and packages must originate from protected master history. Version tags must never be moved after publication. Do not give write access to untrusted contributors.

Live deployment uses GitHub OIDC, with the exact federation subject `repo:tnakeli/OpenSkiTime:environment:production-live` for this existing repository. There is no Azure client password. Its Entra service principal gets Contributor on the **one Container App**, and Reader on its environment, not Contributor on the resource group/subscription. It can still alter that app and access its secrets; app deployment authority necessarily trusts the reviewed code. Re-review the federation when renaming/transferring the repository or changing OIDC subject settings. New GitHub repositories may have different default subject claims.

Static Web Apps deployment uses its app-scoped deployment token in the **production-website** environment. The official upload action uses this token; this website pipeline does not pretend to be secret-free OIDC. Rotate the token if compromised. Its scope does not grant Azure subscription administration. Release publishing has `contents: write` only in a separate production-release job, which accepts only the master-dispatched signing workflow (the release tag is checked out and validated by the job itself); package builds have read-only repository access. Code signing stores no secret in GitHub: the `code-signing` environment holds only the Certum account e-mail as a variable, and each release needs the maintainer's one-time SimplySign code ([release process](release-process.md#code-signing-certum-simplysign)).

Cloudflare DNS credentials are needed only in the local bootstrap shell: Zone Read + DNS Edit limited to the `openskiti.me` zone. They are not stored in GitHub. Keep records DNS-only for Azure validation and managed-certificate renewal. Never enable shell tracing or Azure CLI `--debug` around credentials; never paste tokens into chat.

## One-time bootstrap

Prerequisites: PowerShell 7, .NET 10 SDK for local packaging, Node 22+, Azure CLI with the Container Apps extension, authenticated GitHub CLI, Azure subscription with resource/role-assignment permissions and Entra application creation permissions. GitHub authentication needs repository administration, environments/rules and secrets access. Routine workflows use their own short-lived tokens.

1. Review and merge the changes to master. Review history and explicitly choose public visibility. Authenticate locally:

   ```powershell
   gh auth login
   az login
   az account list --query '[].{name:name,id:id}' --output table
   az extension add --name containerapp --upgrade
   ./deploy/azure/Configure-Repository.ps1
   ```

   Setup creates no manual deployment approval gates. Review occurs at PR/tag authority instead. Deployment variables initially remain false.

2. Build the first image using the **Live deployment** workflow on master, with `deploy=false`:

   ```powershell
   gh workflow run live.yml --repo tnakeli/OpenSkiTime --ref master -f deploy=false
   ```

   Wait for its checks and image build. Read the immutable `ghcr.io/tnakeli/openskitime-live@sha256:...` reference from the run summary. Make that GHCR package publicly readable in its GitHub package settings; public source does not automatically mean public packages. Azure pulls anonymously, avoiding registry credentials and ACR charges. This package-visibility choice is a one-time registry setup, not a release signing approval. Verify anonymous pull access before provisioning. There is currently no local Docker-engine verification.

3. Provision in the selected subscription, using the exact image digest:

   ```powershell
   ./deploy/azure/Initialize-Azure.ps1 -SubscriptionId YOUR-SUBSCRIPTION-ID -WebsiteLocation eastus2 `
     -Image ghcr.io/tnakeli/openskitime-live@sha256:YOUR-64-HEX-DIGEST
   ./deploy/azure/Configure-GitHub.ps1 -SubscriptionId YOUR-SUBSCRIPTION-ID
   ```

   Resource group defaults to `openskitime-production`. The bootstrap preserves the existing HMAC signing key on repeated runs. A secured temporary parameter file avoids printing or passing the key in command-line arguments. Do not manually replace a signing key during an image update. Creation needs bootstrap administrator authority; normal image deployment does not have it.

4. Supply the Cloudflare token privately in the shell, then configure DNS/domain validation:

   ```powershell
   # Populate CLOUDFLARE_API_TOKEN with your local secret manager; never put its value in a script or Git.
   ./deploy/azure/Configure-Domains.ps1 -CloudflareZoneId YOUR-ZONE-ID
   Remove-Item Env:CLOUDFLARE_API_TOKEN
   ```

   If the website is ready while the live environment is still provisioning, run `Configure-Domains.ps1 -WebsiteOnly -CloudflareZoneId YOUR-ZONE-ID` first. This validates and configures only apex/www records and website certificates. Run the normal command once the live app exists. Region checks accept both Azure's display name (`Sweden Central`) and its location code (`swedencentral`).

   The script verifies the exact zone and validates all initial DNS changes before mutation. It refuses conflicting existing records or proxied records; it never deletes another destination or mail records. Cloudflare flattens the apex CNAME. It adds `asuid.live` and the generated apex TXT token at `@`, validates www through its CNAME on the Free plan, attaches both SWA names and binds live managed TLS. TXT ownership records can coexist with Cloudflare's flattened apex CNAME. DNS/certificate propagation can require a later rerun; this is not rolled back by deleting validation records. Keep them for renewal. See [Azure SWA apex validation](https://learn.microsoft.com/en-us/azure/static-web-apps/apex-domain-external), [www CNAME validation](https://learn.microsoft.com/en-us/azure/static-web-apps/custom-domain-external) and [Container Apps managed certificates](https://learn.microsoft.com/en-us/azure/container-apps/custom-domains-managed-certificates).

5. Wait for SWA custom domains to report Ready and the live certificate to bind. Enable and dispatch the first website deployment, then verify both website names and live behavior:

   ```powershell
   ./deploy/azure/Enable-Deployments.ps1 -WebsiteOnly
   # Wait for Website deployment to complete in GitHub Actions.
   ./deploy/azure/Enable-Deployments.ps1
   ```

   WebsiteOnly verifies HTTPS reachability and enables only website deployment, permitting the first content upload. The final check verifies actual OpenSkiTime content on both names and live REST/SignalR behavior before enabling live automation. The live smoke test creates and deletes only its synthetic session, checks invalid credentials, full state, WebSocket initial state, a result event and pause. It does not prove race-day load capacity or desktop/phone visual behavior.

6. Rehearse desktop Cloud publishing against `https://live.openskiti.me`, restart/resync, Internet loss, paused/deleted view and real-time browser updates. Confirm Local capture remains usable offline. Delete synthetic sessions after testing. Record date, deployed commit/digest, certificate status and any remaining acceptance gaps.

## Routine deployment and recovery

Website changes merged into master automatically deploy when enabled. Live release tags use `live-vX.Y.Z` (optional prerelease suffix), or dispatch live.yml on master with `deploy=true`. These are separate from Windows version tags. A tag requires its `CHANGELOG-LIVE.md` section and, after successful deployment, creates a GitHub release created with *Latest* disabled. GitHub still reports it as latest while no stable application release exists, so `scripts/read-release.mjs` selects the newest stable `vX.Y.Z` release itself instead of using `releases/latest`. Dispatched deployments create no release. The image reference is a digest. `Deploy-Live.ps1` verifies region and single-replica configuration, updates only the existing app, waits until the new image is the only active revision (checking earlier would test the previous revision still serving traffic), performs the synthetic acceptance check and verifies the custom HTTPS health endpoint. If verification fails, it restores the previous image and tests it again. A failed rollback requires operator action. Both update and rollback may reset RAM state; avoid race windows and expect the publisher to restore its snapshot.

Bootstrap Bicep is not the routine image-deployment mechanism. Reapplying full bootstrap to an existing service can affect domains/configuration; review `az deployment group what-if` before infrastructure updates. Do not rotate the signing key as an error-recovery shortcut. Live-session deletion revocation is RAM-only and is lost on restart; see [live timing credentials and deletion](live-timing.md#credentials-expiry-and-deletion).

To stop automatic deployments without deleting resources:

```powershell
gh variable set LIVE_DEPLOY_ENABLED --repo tnakeli/OpenSkiTime --body false
gh variable set WEBSITE_DEPLOY_ENABLED --repo tnakeli/OpenSkiTime --body false
```

These flags stop deployment jobs, not an already running service or all spending. Adjust/disable public ingress or remove resources deliberately if service operation must stop. Do not stop a race's local capture.

## Versioning

OpenSkiTime uses [Semantic Versioning](https://semver.org/) `MAJOR.MINOR.PATCH`, with optional `-preview.N` pre-release labels. `VersionPrefix` in `Directory.Build.props` is the single source; `ProductInfo` in `OpenSkiTime.Application` reads it from the informational version, dropping build metadata. While the version is `0.x`, the `.ost` format and APIs are not yet stable. Bump `VersionPrefix` in the release commit, then tag `vX.Y.Z`; `Assert-ReleaseSource.ps1` refuses a tag whose version differs from `VersionPrefix`. Version rules, changelogs and the release checklist are in [release process](release-process.md). The version appears in the window title, Settings → About, general PDF footers, the timing report form and the timing report XML `Software` element. The implemented FIS rule season (`ProductInfo.FisRulesSeason`, currently 2026-27) is shown beside it and changes only with a reviewed rules update. Live server tags (`live-vX.Y.Z`) version the hosted service independently; the live protocol version defines compatibility between the two.

## Windows release

`vX.Y.Z` creates a stable release marked *Latest*; `vX.Y.Z-preview.N` creates a prerelease. A tag starts `windows-release.yml`, which builds and tests the unsigned package and publishes nothing. The maintainer then starts `windows-sign.yml`, which signs, retests, scans and publishes; see [release process](release-process.md#code-signing-certum-simplysign). Release notes come from the tagged `CHANGELOG.md` section; a tag without one fails before building. The Windows runner provides Inno Setup 6; compilation fails rather than silently falling back if it is missing. The package contains the desktop UI, separate control panel, worker, local server, OCR assets, MIT license and notices. Each .NET component is self-contained for Windows x64; the legacy USB host still requires Windows .NET Framework 4.8. Vendor Timy driver/SDK are separate.

```powershell
./scripts/Package-Windows.ps1 -Version 0.1.0-preview.1 -Iscc 'PATH-TO-INNO-SETUP-6/ISCC.exe'
./scripts/Test-WindowsPackage.ps1 -PackageDirectory artifacts/windows/app
./scripts/Test-WindowsRace.ps1 -PackageDirectory artifacts/windows/app
```

Use a new output directory for each local build (`-OutputDirectory artifacts/windows-ANOTHER-VERSION`). Local builds are unsigned. `-Stage Publish` only publishes the app directory; `-Stage Assemble` builds the ZIP, installer and checksums from an existing app directory (the signing workflow uses it with `-SignTool`). The script refuses stale existing output, publishes each process independently, checks runtime/assets, builds an Inno per-user installer and portable ZIP, and produces `SHA256SUMS.txt` in standard `sha256sum` format (lowercase `<hash>  <name>`, LF line endings, no BOM). CI and the release workflow check the file with `scripts/verify-checksums.sh`, which also runs `sha256sum --check --strict`, after packaging and again after the security reports are appended. The package test removes access to installed .NET from child processes, publishes a synthetic snapshot, kills only its own packaged server, verifies restart/resync, tests REST/SignalR and closes the worker. It does not exercise desktop GUI or physical hardware. CI also runs `Test-WindowsInstaller.ps1` on an ephemeral Windows runner: silent installation, packaged process checks, reinstall and uninstall preservation of a synthetic user file. This script deliberately refuses to install on a normal operator machine.

The installer needs no administrator privileges, has stable AppId/shortcuts, and contains no event-data deletion rules. Installation, reinstall and uninstall-preservation acceptance is required before publishing: `Checks` does it for an unsigned installer of the released commit, and the signing workflow for the signed release. Review the desktop GUI and hardware on a clean Windows machine before the first release. Release executables, the installer and its uninstaller are signed with the maintainer's Certum certificate; locally built packages are not. Checksums demonstrate integrity; the signature demonstrates the publisher.

No production release/tag is created automatically by merging this setup. Rehearse and back up before updating. Series files of earlier supported versions are upgraded when opened, after a backup copy; files of newer versions or earlier development formats are rejected unchanged (see [series database and migration policy](development-database-policy.md)). Do not overwrite an existing release's assets.

## Verification record

On 2026-10-03 local website build/link checks, Node failure-cleanup tests, Bicep compilation and self-contained ZIP/live process checks passed. GitHub Windows CI verified installer compilation, installation, packaged processes, reinstall and uninstall preservation. Azure provisioning completed with live Consumption in Sweden Central and Static Web Apps Free in East US 2. Cloudflare DNS and Azure managed TLS were configured for all three public names; live REST/SignalR acceptance passed on both the Azure hostname and `live.openskiti.me`. The website was published through its GitHub workflow. A monthly 20 EUR resource-group budget with email alerts was configured; this is not a spending cap. Scoped GitHub OIDC and the website environment secret were configured. Desktop and 390px mobile website previews were reviewed. Race-day load, real hardware and an operator's desktop Cloud publishing rehearsal remain unverified.

Core boundary test scenarios run sequentially to avoid unrelated OCR and durable SQLite workloads competing for CI resources. Each scenario retains its own capture/concurrency assertions and production drain deadlines. Live coalescing tests wait for the worker to acknowledge the complete snapshot batch: an event timestamp alone can also identify the first event of that batch.

Live ARM validation requires `appLogsConfiguration.destination: null` to disable persistent logs; the string `'none'` is rejected even though Bicep compilation accepts it. No Log Analytics workspace is provisioned.
