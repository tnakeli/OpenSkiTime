export const sha = 'ab'.repeat(32);

// Synthetic release metadata in the shape of the GitHub release API; never used for deployment.
export function release({ tag = 'v1.2.3', prerelease = false, ...change } = {}) {
  const name = `OpenSkiTime-${tag.slice(1)}-win-x64-setup.exe`;
  const asset = { name, size: 123456789, digest: `sha256:${sha}`, browser_download_url: `https://github.com/tnakeli/OpenSkiTime/releases/download/${tag}/${name}`, ...change };
  for (const key of Object.keys(asset)) if (asset[key] === undefined) delete asset[key];
  return { tag_name: tag, prerelease, draft: false, published_at: '2026-01-02T03:04:05Z', body: 'Synthetic', assets: [asset] };
}

// The CI accessibility audit needs the release-gated pages even on a checkout without a GitHub token.
if (import.meta.main) console.log(JSON.stringify(release()));
