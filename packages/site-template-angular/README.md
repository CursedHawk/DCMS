# The Angular starter

The files a new Angular site begins from (ADR 0052). admin-api embeds `template/` (see
`src/Services/Dcms.AdminApi/ApiClientGen/SiteTemplates.cs`), and adds what it shares with the React
content template (`packages/site-template-react`: the API client instance, the content helpers, the
styles) and the tenant's generated layer. `template/src/dcms/` is DCMS's own part of an Angular site.

There is no package.json here: `apps/admin/src/features/site-source/angularService.test.ts` checks the
assembled starter with `strictTemplates`, and `e2e/admin/ideAngular.spec.ts` runs it.

After changing a version in `template/package.json`, make its lockfile again in that folder:

```bash
npm install --package-lock-only --ignore-scripts
```

The editor's own `@angular/*` packages (apps/admin/package.json) stay on the same major version.
