import fs from "node:fs";
import path from "node:path";

/**
 * TypeScript implementation of scripts/sync/meta-filter.rules (Phase 6, 6A.4). Must select exactly the same files
 * as scripts/sync/select-meta.sh (a test runs both against the same fixture).
 */
export interface MetaRules {
  dirExcludes: string[];
  fileExcludes: string[];
  fileIncludes: string[];
  maxFileBytes: number;
}

export function parseRules(text: string): MetaRules {
  const rules: MetaRules = { dirExcludes: [], fileExcludes: [], fileIncludes: [], maxFileBytes: 50 * 1024 * 1024 };
  for (const raw of text.split(/\r?\n/)) {
    const line = raw.trimEnd();
    const mb = /^# max-file-mb:\s*(\d+)/.exec(line);
    if (mb) { rules.maxFileBytes = Number(mb[1]) * 1024 * 1024; continue; }
    if (!line || line.startsWith("#")) continue;
    if (line.startsWith("- ") && line.endsWith("/")) rules.dirExcludes.push(line.slice(2, -1));
    else if (line.startsWith("- ")) rules.fileExcludes.push(line.slice(2));
    else if (line.startsWith("+ ")) rules.fileIncludes.push(line.slice(2));
  }
  return rules;
}

export function loadRules(repoRoot: string): MetaRules {
  return parseRules(fs.readFileSync(path.join(repoRoot, "scripts", "sync", "meta-filter.rules"), "utf8"));
}

/** Shell-style glob on a single name: "*" any characters, "?" one character. */
export function globMatch(name: string, pattern: string): boolean {
  const re = new RegExp("^" + pattern.replace(/[.+^${}()|[\]\\]/g, "\\$&").replace(/\*/g, ".*").replace(/\?/g, ".") + "$");
  return re.test(name);
}

export interface Selection { files: string[]; skippedLarge: string[] }

/** Relative paths ("/" separated, sorted like LC_ALL=C sort) of the files to sync from `root`. */
export function selectMeta(root: string, rules: MetaRules): Selection {
  const files: string[] = [];
  const skippedLarge: string[] = [];
  const walk = (dir: string, rel: string) => {
    let entries: fs.Dirent[];
    try { entries = fs.readdirSync(dir, { withFileTypes: true }); } catch { return; }
    for (const e of entries) {
      const full = path.join(dir, e.name);
      if (e.isDirectory()) {
        if (rules.dirExcludes.some(p => globMatch(e.name, p))) continue;
        walk(full, `${rel}${e.name}/`);
      } else if (e.isFile()) {
        if (rules.fileExcludes.some(p => globMatch(e.name, p))) continue;
        if (!rules.fileIncludes.some(p => globMatch(e.name, p))) continue;
        if (fs.statSync(full).size > rules.maxFileBytes) { skippedLarge.push(`${rel}${e.name}`); continue; }
        files.push(`${rel}${e.name}`);
      }
    }
  };
  if (fs.existsSync(root)) walk(root, "");
  const byteOrder = (a: string, b: string) => (a < b ? -1 : a > b ? 1 : 0);
  return { files: files.sort(byteOrder), skippedLarge: skippedLarge.sort(byteOrder) };
}
