function validatedMetamodVersion(value) {
  return typeof value === 'string' && value.length <= 100 && /^\d+\.\d+\.\d+[a-zA-Z0-9.+-]*$/.test(value) ? value : null;
}

function parseMetamodVersion(output) {
  const match = output.match(/Metamod:Source version[ \t]+(\d\S*)[ \t]*$/im);
  return validatedMetamodVersion(match?.[1]);
}

function versionSummary(version) {
  // Only render bounded, validated values. Raw steam.inf is also an artifact.
  const patterns = {
    PatchVersion: /^\d+(\.\d+)+$/,
    ServerVersion: /^\d+$/,
    ClientVersion: /^\d+$/,
    SourceRevision: /^\d+$/,
    VersionDate: /^[a-zA-Z0-9 ,/-]+$/,
    VersionTime: /^[0-9:]+$/,
  };
  if (!Object.entries(patterns).every(([key, pattern]) =>
    typeof version[key] === 'string' && version[key].length <= 100 && pattern.test(version[key]))) {
    throw new Error('Invalid CS2 version');
  }
  return `**CS2:** ${version.PatchVersion} (server ${version.ServerVersion}, client ${version.ClientVersion})\n\n` +
    `**Source revision:** ${version.SourceRevision} — ${version.VersionDate} ${version.VersionTime}\n\n` +
    `**Metamod:** ${validatedMetamodVersion(version.MetamodVersion) ?? 'unavailable'}`;
}

module.exports = { parseMetamodVersion, versionSummary };
