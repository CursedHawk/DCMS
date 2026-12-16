import type { Environment, Solution } from '../environments/api';

/** A solution's address: main's is `/solutions/main`, the others' their id. */
export const solutionPath = (s: Pick<Solution, 'id' | 'isMain'>) => `/solutions/${s.isMain ? 'main' : s.id}`;

/** The environments in pipeline order, production last: how every strip on these pages reads. */
export const inOrder = (all: Environment[]) => {
  // Lane by lane (ADR 0046), the main lane (production's) first; each front to live.
  const main = all.find((e) => e.isProduction)?.laneId;
  const lane = (e: Environment) => (e.laneId === main || !e.laneId ? '' : e.laneId);
  return [...all]
    .filter((e) => e.purpose !== 'feature')
    .sort((a, b) => lane(a).localeCompare(lane(b)) || Number(a.isProduction) - Number(b.isProduction) || a.order - b.order);
};

/** One stage as the pipeline tab edits it: Main's is the environment's own, a solution's its install there. */
export interface Stage {
  environment: Environment;
  promotesFrom: string[];
  branchSources: string;
  autoDeployFrom: string;
  requiredApprovals: number;
  version: string | null;
  head: string | null;
  managed: boolean;
}

export function stagesOf(solution: Solution, environments: Environment[]): Stage[] {
  return environments.flatMap((e) => {
    if (solution.isMain) {
      return [{
        environment: e, promotesFrom: e.promotesFrom, branchSources: e.branchSources ?? '', autoDeployFrom: e.autoDeployFrom ?? '',
        requiredApprovals: e.requiredApprovals ?? 0, version: null, head: e.headCommit ?? null, managed: false,
      }];
    }
    const i = solution.installs.find((x) => x.environmentId === e.id);
    return i
      ? [{
          environment: e, promotesFrom: i.promotesFrom, branchSources: i.branchSources ?? '', autoDeployFrom: i.autoDeployFrom ?? '',
          requiredApprovals: i.requiredApprovals, version: i.version, head: i.headCommit, managed: i.managed,
        }]
      : [];
  });
}

/** A version's numbers, or null for anything that is not one. */
export const parseVersion = (v: string) => (/^\d+(\.\d+){1,3}$/.test(v.trim()) ? v.trim().split('.').map(Number) : null);

/** -1, 0 or 1, missing parts counting as 0: 1.2 = 1.2.0. */
export const compareVersions = (a: string, b: string) => {
  const x = parseVersion(a) ?? [];
  const y = parseVersion(b) ?? [];
  for (let i = 0; i < Math.max(x.length, y.length); i++) {
    const d = (x[i] ?? 0) - (y[i] ?? 0);
    if (d !== 0) return Math.sign(d);
  }
  return 0;
};

/** The next major, minor and patch after `latest` (1.0.0 first). */
export function nextVersions(latest: string | null) {
  const [major = 0, minor = 0, patch = 0] = latest ? (parseVersion(latest) ?? []) : [];
  if (!latest) return { major: '1.0.0', minor: '0.1.0', patch: '0.0.1' };
  return { major: `${major + 1}.0.0`, minor: `${major}.${minor + 1}.0`, patch: `${major}.${minor}.${patch + 1}` };
}
