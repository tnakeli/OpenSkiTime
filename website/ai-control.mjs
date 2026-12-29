// The website deploys on a merge as well as on a release. Only advertise controls
// that are in the stable installer the visitor can actually download.
export function offersAiControl(release) {
  if (!release || release.draft || release.prerelease) return false;
  const version = /^v(\d+)\.(\d+)\.\d+$/.exec(release.tag_name);
  return !!version && (Number(version[1]) > 0 || Number(version[2]) >= 8);
}
