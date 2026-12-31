/**
 * `ng serve` without the command line around it, which takes a second to load and starts npm to ask
 * its version. The same as it does after that (@angular/cli's architect-base-command-module.js), with
 * the packages it does it with. Run by Node inside Vivari.
 */
export const SERVE = `
const { createRequire } = require('node:module');
const from = createRequire('/site/node_modules/@angular/cli/index.js'); // Where it would look, though it is not installed.
const { NodeJsSyncHost, createConsoleLogger } = from('@angular-devkit/core/node');
const { json, workspaces } = from('@angular-devkit/core');
const { Architect } = from('@angular-devkit/architect');
const { WorkspaceNodeModulesArchitectHost } = from('@angular-devkit/architect/node');
(async () => {
  const { workspace } = await workspaces.readWorkspace('/site/angular.json', workspaces.createWorkspaceHost(new NodeJsSyncHost()));
  const project = [...workspace.projects].find(([, { extensions, targets }]) => extensions.projectType !== 'library' && targets.has('serve'));
  if (!project) throw new Error('angular.json has no project that can be served.');
  const registry = new json.schema.CoreSchemaRegistry();
  registry.addPostTransform(json.schema.transforms.addUndefinedObjectDefaults);
  const run = await new Architect(new WorkspaceNodeModulesArchitectHost(workspace, '/site'), registry).scheduleTarget(
    { project: project[0], target: 'serve' },
    { port: Number(process.argv[2]), host: '127.0.0.1' },
    { logger: createConsoleLogger() },
  );
  const { success, error } = await run.lastOutput;
  if (error) console.error(error);
  process.exit(success ? 0 : 1);
})().catch((error) => {
  console.error(error);
  process.exit(1);
});
`;
