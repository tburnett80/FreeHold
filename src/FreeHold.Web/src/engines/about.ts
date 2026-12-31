// Where the source of the running app is, which its licence (AGPL, section 13) asks to be offered to its users.

export interface Source {
  url: string;
  /** Such as "Source code, version 1.2.3". */
  label: string;
}

/**
 * A released version links to its tag in the repository. Any other build, such as one of a developer's own, can only
 * link to the repository.
 */
export function sourceOf(version: string, repository: string): Source {
  if (!/^\d+\.\d+\.\d+$/.test(version) || version === '0.0.0') {
    return { url: repository, label: version ? `Source code (version ${version})` : 'Source code' };
  }
  return { url: `${repository}/tree/v${version}`, label: `Source code (version ${version})` };
}
