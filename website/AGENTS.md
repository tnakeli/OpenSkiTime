# Website engineering

Apply this guide to the public site and anything it consumes, including release metadata, workflows, screenshots, scripts and public documentation outside this directory. The [build and publishing guide](../docs/website-and-releases.md#website-development) describes the sources and production pipeline.

## Help a race organizer decide and get started

- Write for club volunteers, timing crews, secretaries and developers evaluating integrations. Give the answer in the opening paragraph, then prerequisites, steps, expected result and limitations. Use headings that make sense when quoted alone. Link specific product claims to released instructions, tested examples or the relevant authority.
- Match the visitor's language and purpose. English examples include “alpine ski race timing software”, “offline ski race results”, “ALGE Timy USB setup” and “ski race start list”. Finnish examples include “alppihiihdon ajanotto”, “alppikilpailun tulokset”, “lähtölista” and “ajanotto ilman internetiä”. Use natural terms where relevant. Avoid lists of search terms in published copy.
- Check every claim against the download offered today. Separate development builds and previews from stable features. Preserve warnings about testing before a race. Never imply official FIS certification, race readiness, device compatibility or support beyond verified evidence.
- Keep the small static site readable at phone widths, at zoom and with a keyboard. Use consistent navigation and existing typography, visible focus, meaningful link names, suitable contrast and text alternatives. Reserve image dimensions. Use synthetic data for examples and screenshots. Keep system requirements and safety limits near the download or instructions that need them.

## Indexing, answers and structured data

- Each indexable page needs a distinct descriptive title, a useful description of at most 160 characters, one clear main heading and logical subheadings, a correct document language and an absolute canonical for its own public route. Use matching Open Graph and card titles, summaries and preview images. Check final URLs, images and internal links from the generated pages.
- Pair genuine translations with reciprocal language alternates and the existing default. Keep navigation, factual answers, FAQ and download details available in static HTML. Link important content from ordinary crawlable anchors. Check robots rules, response headers, status codes and redirects. Include only canonical indexable pages in the sitemap. Derive last modification from substantive source history, omitting it when unavailable.
- Use one source for FAQ text and FAQPage questions and answers. Generate release facts from the same verified release metadata as the download and update manifest. Keep the public README, guides, privacy page, visible copy, JSON-LD, llms.txt and generated llms-full.txt consistent. A concise answer should identify OpenSkiTime, the supported version and conditions. The text files supplement discoverable pages. Indexing and AI citations are never guaranteed.
- Keep WebSite, SoftwareApplication, Offer, SoftwareSourceCode and maintainer facts accurate. Use BreadcrumbList on subpages, TechArticle for instructions and VideoObject or ItemList only for published videos. Validate JSON syntax, identifiers, language, canonical URLs and agreement with visible content using the local checker. For a changed vocabulary or template, also inspect representative generated markup with the Schema.org validator and relevant Google rich result tests. Never add unsupported ratings, offers or hidden answers.

## Review a change

Run from the repository root with Node 22.19 or newer, npm and Chrome or Chromium available to chrome-launcher. Set CHROME_PATH if needed. Keep development tools outside the deployed output.

```sh
node website/build.mjs
node website/check.mjs
node --test scripts/tests/*.test.mjs website/tests/*.test.mjs
npm ci --ignore-scripts --prefix website/quality
node website/quality/check.mjs --all
```

The Website job in Checks audits all sitemap routes on mobile and desktop using an isolated build with synthetic stable release metadata. The audit honors OPENSKITIME_WEBSITE_DIST and blocks requests outside the local origin. The locked Lighthouse version runs automated accessibility checks including axe. Require all automated accessibility criteria to pass, including visible text in accessible names, a 100% accessibility score and at least 95% SEO on each page. An audit error or unexpected redirect fails the check. Fix failed criteria in the source. Review performance manually because shared runner speed varies. These audits cannot verify keyboard order, translation quality, alternative text meaning or real search visibility. Review those separately and check the changed pages in both languages and sizes. Exercise preview, missing-release and stable-release cases when changing version gates.

## Publishing and monitoring

Follow the [publishing procedure](../docs/website-and-releases.md). A published release, approved workflow call or dispatch, or a matching push on master runs the existing Azure Static Web Apps workflow when enabled. Preserve repository and environment restrictions, minimal permissions, production concurrency, release validation, security headers, cache policy and IndexNow submission. Keep secrets in the existing protected environment. Never add analytics, credential requirements or deployment steps to the local audit.

After publication, check public page status, language links, assets, version, installer destination, applicable update manifest, robots, sitemap and IndexNow result. Verify the served site against the reviewed build. Treat accepted submissions as requests to crawl.

With existing owner access, verify the site manually in Google Search Console and Bing Webmaster Tools, submit the sitemap and inspect a representative URL per language. Record the date, release, indexed pages, crawl issues, impressions, clicks and top queries by language for the preceding 28 days. Compare the next 28 days monthly and after releases. Inspect unexpected exclusions, broken canonicals, failed IndexNow submissions and important pages losing visibility. If access is missing, record that gap and continue public checks.

Repeat a small fixed sample of the English and Finnish questions above in available search and AI answer surfaces. Record date, locale, service, cited URL, factual errors and missing context. Check cited pages before changing copy. Results vary by user and time. Use the sample to find confusing or outdated information. It cannot establish ranking, coverage or causality.
