import type { Environment, Environments, Lane } from './api';

/** One lane as drawn (ADR 0046): its stages front to live, and each stage's temporary environments. */
export interface LaneView {
  lane: Lane;
  stages: Environment[];
  /** Feature and preview environments, by the stage they branched from (through other features). */
  temporary: Map<string, Environment[]>;
}

/** The stage a feature (or a feature of one) stands for. */
export function stageOf(all: Environment[], env: Environment): Environment {
  let at = env;
  const seen = new Set<string>();
  while (at.purpose === 'feature' && at.forkedFrom && !seen.has(at.id)) {
    seen.add(at.id);
    const parent = all.find((e) => e.id === at.forkedFrom);
    if (!parent) break;
    at = parent;
  }
  return at;
}

/** The workspace's lanes with what is in each; a lane the server has not listed yet is shown as main's. */
export function lanesOf(data: Environments | undefined): LaneView[] {
  if (!data) return [];
  const all = data.environments;
  const lanes = data.lanes?.length ? data.lanes : [{ id: data.workspaceId, name: 'Main', color: 'harbor', order: 0, isMain: true }];
  const known = new Set(lanes.map((l) => l.id));
  const laneOf = (e: Environment) => (e.laneId && known.has(e.laneId) ? e.laneId : data.workspaceId);
  return lanes.map((lane) => {
    const stages = all
      .filter((e) => e.purpose !== 'feature' && laneOf(e) === lane.id)
      .sort((a, b) => a.order - b.order || a.name.localeCompare(b.name));
    const temporary = new Map<string, Environment[]>();
    for (const e of all.filter((x) => x.purpose === 'feature' && laneOf(x) === lane.id)) {
      const stage = stageOf(all, e);
      temporary.set(stage.id, [...(temporary.get(stage.id) ?? []), e]);
    }
    return { lane, stages, temporary };
  });
}

/** Where an environment is: its lane, the stage it stands for, and that stage's place. */
export function placeOf(data: Environments | undefined, name: string) {
  const lanes = lanesOf(data);
  const env = data?.environments.find((e) => e.name === name);
  if (!env) return null;
  const view = lanes.find((l) => l.stages.some((s) => s.id === env.id) || [...l.temporary.values()].some((t) => t.some((x) => x.id === env.id)));
  if (!view) return null;
  const stage = stageOf(data!.environments, env);
  const index = view.stages.findIndex((s) => s.id === stage.id);
  return { env, view, stage, index, count: view.stages.length, temporary: env.purpose === 'feature', live: index === view.stages.length - 1 && env.purpose !== 'feature' };
}
