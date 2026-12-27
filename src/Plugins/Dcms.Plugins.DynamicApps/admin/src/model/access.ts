import type { AppConfig, TableDef } from '../api';

/** The relationships a table's records can be followed through, by the name used from this side. */
export function navigations(config: AppConfig, tableId: string): { id: string; name: string; tableId: string }[] {
  return config.relationships.flatMap((r) => [
    ...(r.sourceTableId === tableId ? [{ id: r.id, name: r.apiName, tableId: r.targetTableId }] : []),
    ...(r.targetTableId === tableId && r.inverseApiName ? [{ id: r.id, name: r.inverseApiName, tableId: r.sourceTableId }] : []),
  ]);
}

/** Every relationship a table's row rules go through on their way to the field they check. */
export function rulePaths(config: AppConfig, table: TableDef): Set<string> {
  const through = new Set<string>();
  for (const rule of table.public.rules ?? []) {
    let at = table.id;
    for (const step of rule.path) {
      const next = navigations(config, at).find((n) => n.name === step);
      if (!next) break;
      through.add(next.id);
      at = next.tableId;
    }
  }
  return through;
}

/** Whether the public site reaches the table at all. */
export const isPublic = ({ public: p }: TableDef) => p.read !== 'none' || p.create || p.updateOwn || p.deleteOwn || (p.rules ?? []).length > 0;
