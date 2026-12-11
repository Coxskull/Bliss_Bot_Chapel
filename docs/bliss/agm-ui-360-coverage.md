# AGM-UI-360 interface coverage register

Generated from repository sources at commit `df7b061` (the `#867` merge baseline). Rebuild with:

```sh
node scripts/agm-ui360-inventory.mjs
```

## Inventory counts

- 61 tracked HTML documents across runtime roots and local/offline source artifacts.
- 59 production/runtime HTML pages; 2 offline/prototype documents are explicitly marked as not routed.
- 56 distinct Mission Control tab/view controls, including 28 primary hash-routed views and the remaining in-view tabs; 56 total source-discovered tab/view rows.
- 82 forms, 374 buttons, 714 links, 584 fields, 2 dialog elements, and 34 disclosure controls in HTML/JSX or UI templates.
- 88 CSS/JavaScript/JSX source modules.
- 384 registered MVC method/route actions, sourced from [the exact route export](launch-controller-routes.csv).
- 5 source-discovered Minimal API/static-fallback mappings and 9 Supabase Edge Function entry points are tracked separately from MVC rows.
- 21 generated Vercel HTML pages are tracked in each advertiser-registration build state (42 deployment-variant rows).
- Full row-level register: [agm-ui-360-coverage.csv](agm-ui-360-coverage.csv).

## Ownership boundary

- **Factory AI Max:** shared ALPHA design tokens, corporate and customer-facing HTML/CSS, responsive visual shell, public portal presentation, and page-level evidence register.
- **Claude Max:** Mission Control and internal operations views, financial-review SPA, Commercial Desk, staff/operator workspaces, and behavior/API acceptance for stateful forms and dashboard actions. Claude should consume the shared design tokens rather than edit Factory-owned core presentation files without coordination.
- Interactive controls on public/customer pages are split by file boundary: Factory owns markup/styles; Claude owns coordinated behavioral changes to the dedicated JS/API workflow layer. Any exception must be called out before touching overlapping files.

## Acceptance status at inventory creation

Source discovery never marks an interface complete. Per-page screenshots, 1440/768/390px behavior, keyboard/accessibility checks, console/network findings, functional outcomes, authenticated role results, production-deployment readbacks, and rollback evidence must be entered explicitly. Regeneration preserves existing evidence/status fields and retains removed surfaces with recorded evidence for reconciliation. Initial rows are pending or unverified, not inferred successful from a source file, route registration, or HTTP 200.

The operations navigation and in-view tabs are enumerated from `data-view`/tab markup. Dynamic controls and data states are cross-referenced by their HTML/JS/JSX source module, but static scanning does not prove all runtime-generated controls or server-side authorization; they require the owning engineer's manual control/state audit. MVC route rows are endpoints, not visual pages. Existing authorization, tenant, consent, CSRF, payment and feature-gate contracts remain authoritative.

The financial-review screen is build-packaged from `bliss-frontend`; the offline commercial desk and artwork prototype are included for accountability but are not served pages. Vercel-generated portal variants are listed as build output and must be verified from their actual deployment artifacts. MVC, Minimal API, Edge Function, static-file and fallback rows are different runtime surfaces; source discovery is not proof of authorized execution. Internal routes remain protected and are not made public by this design inventory.

This register covers the Bliss repository. The entire Factory ecosystem and any external interfaces still need cross-repository reconciliation; these counts are not a claim of global-platform 100% coverage.
