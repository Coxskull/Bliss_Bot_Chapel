import { readdir, readFile, writeFile } from "node:fs/promises";
import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import { dirname, relative, resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";

const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const sourceRoots = [
  "frontend/public",
  "frontend/operations",
  "bliss-frontend",
  "tools/commercial",
  "assets/alpha-prototypes",
];
const excludedDirectories = new Set(["node_modules", "bin", "obj", "dist", "coverage"]);
const sourceExtensions = new Set([".html", ".js", ".jsx", ".css", ".mjs"]);
export const portalPages = [
  "index.html", "join-creator.html", "join-advertiser.html", "privacy-request.html",
  "advertising-medellin.html", "advertising-bucharest.html", "creator-account.html",
  "creator-login.html", "advertiser-login.html", "alpha-privacy.html", "alpha-terms.html",
  "advertiser-account-privacy.html", "advertiser-account-terms.html", "services.html",
  "contact.html", "support.html", "source-media.html", "acquisition.html",
  "workspace-access.html", "support-operator.html", "real-estate-showcase.html",
];
const baseline = "df7b0610538630cf00456a727682d15f921c5f04";
const evidenceFields = [
  "owner", "original_condition", "design_upgrade_status", "functional_upgrade_status",
  "desktop_compatibility", "tablet_compatibility", "mobile_compatibility",
  "backend_integration", "production_deployment", "verification_evidence",
];
const header = [
  "interface_id",
  "interface_type",
  "name",
  "source_path",
  "runtime_route_or_action",
  "owner",
  "original_condition",
  "design_upgrade_status",
  "functional_upgrade_status",
  "desktop_compatibility",
  "tablet_compatibility",
  "mobile_compatibility",
  "backend_integration",
  "production_deployment",
  "verification_evidence",
];

function csvCell(value) {
  return `"${String(value ?? "").replaceAll('"', '""').replaceAll("\r", " ").replaceAll("\n", " ")}"`;
}

export function parseCsv(text) {
  const rows = [];
  let row = [], cell = "", quoted = false;
  for (let i = 0; i < text.length; i++) {
    const char = text[i];
    if (quoted && char === '"' && text[i + 1] === '"') {
      cell += '"';
      i++;
    } else if (char === '"') {
      quoted = !quoted;
    } else if (!quoted && char === ",") {
      row.push(cell);
      cell = "";
    } else if (!quoted && (char === "\n" || char === "\r")) {
      if (char === "\r" && text[i + 1] === "\n") i++;
      row.push(cell);
      if (row.some(Boolean)) rows.push(row);
      row = [];
      cell = "";
    } else {
      cell += char;
    }
  }
  if (cell.length || row.length) {
    row.push(cell);
    if (row.some(Boolean)) rows.push(row);
  }
  if (quoted) throw new Error("Unterminated CSV quoted field.");
  return rows;
}

async function listSources() {
  const files = [];
  for (const sourceRoot of sourceRoots) {
    const absoluteRoot = resolve(root, sourceRoot);
    async function walk(directory) {
      for (const entry of await readdir(directory, { withFileTypes: true })) {
        if (entry.isDirectory()) {
          if (!excludedDirectories.has(entry.name)) await walk(resolve(directory, entry.name));
        } else if (entry.isFile()
          && !/\.test\.(?:js|jsx|mjs)$/.test(entry.name)
          && sourceExtensions.has(entry.name.slice(entry.name.lastIndexOf(".")))) {
          files.push(relative(root, resolve(directory, entry.name)).split(sep).join("/"));
        }
      }
    }
    await walk(absoluteRoot);
  }
  files.push("scripts/build-vercel-portal.mjs");
  const result = [...new Set(files)].sort();
  const trackedInterfaceSources = execFileSync("git", ["ls-files", "-z"], { cwd: root })
    .toString()
    .split("\0")
    .filter(path => /\.(?:html|cshtml|razor|jsx|tsx|vue)$/i.test(path));
  const accountedFor = new Set(result);
  const undiscovered = trackedInterfaceSources.filter(path => !accountedFor.has(path));
  if (undiscovered.length) {
    throw new Error(`Tracked UI source files need an explicit inventory owner/root: ${undiscovered.join(", ")}`);
  }
  return result;
}

function runtimeRoute(sourcePath) {
  if (sourcePath.startsWith("frontend/public/")) {
    const path = sourcePath.slice("frontend/public/".length);
    if (path === "index.html") return "/";
    return `/${path}`;
  }
  if (sourcePath === "frontend/operations/index.html") return "/operations (also /operations/)";
  if (sourcePath.startsWith("frontend/operations/")) {
    return `/operations/${sourcePath.slice("frontend/operations/".length)}`;
  }
  if (sourcePath === "bliss-frontend/index.html") return "/operations/financial-review/index.html (build-packaged)";
  if (sourcePath.startsWith("bliss-frontend/src/")) return "/operations/financial-review/ (hashed Vite assets; build-packaged)";
  if (sourcePath === "scripts/build-vercel-portal.mjs") return "Generated official-host portal variants (build output)";
  return "Not routed from an official web root; source/prototype only";
}

function ownerFor(sourcePath, interfaceType = "") {
  if (/^(frontend\/operations\/|bliss-frontend\/|tools\/commercial\/)/.test(sourcePath)) return "Claude Max";
  if (/^assets\/alpha-prototypes\//.test(sourcePath)) return "Factory AI Max";
  if (interfaceType === "API action") {
    const controller = sourcePath;
    if (/(Operations|Staff|Operator|Admin|Academy|Financial|Commercial|Custody|MissionControl)/i.test(controller)) return "Claude Max";
    return "Factory AI Max; Claude Max reviews complex workflow contracts";
  }
  if (/\b(internal|operator|operations|staff|production|ai-workspace|campaign-handoff|campaign-measurement|source-media\/index|acquisition\/|demonstrations\/|real-estate-showcase)\b/i.test(sourcePath)) return "Claude Max";
  if (/^frontend\/public\/(advertiser-dashboard|creator-dashboard)\.html$/.test(sourcePath)) {
    return "Factory AI Max (presentation); Claude Max (data and workflow behavior)";
  }
  if (interfaceType === "Page" || interfaceType === "Source module") {
    return "Factory AI Max (presentation); Claude Max (interactive behavior)";
  }
  return "Claude Max (functional controls); Factory AI Max (presentation)";
}

function attrs(raw) {
  const result = {};
  for (const match of raw.matchAll(/([:\w-]+)\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s>]+))/g)) {
    result[match[1].toLowerCase()] = match[2] ?? match[3] ?? match[4] ?? "";
  }
  return result;
}

function readableText(markup) {
  return markup
    .replace(/<script\b[\s\S]*?<\/script>/gi, " ")
    .replace(/<style\b[\s\S]*?<\/style>/gi, " ")
    .replace(/<[^>]*>/g, " ")
    .replace(/&nbsp;|&#160;/gi, " ")
    .replace(/&amp;/gi, "&")
    .replace(/&lt;/gi, "<")
    .replace(/&gt;/gi, ">")
    .replace(/&quot;/gi, '"')
    .replace(/&#39;|&apos;/gi, "'")
    .replace(/\s+/g, " ")
    .trim();
}

function pageTitle(source, sourcePath) {
  return source.match(/<title\b[^>]*>([\s\S]*?)<\/title>/i)?.[1]
    ?.replace(/\s+/g, " ").trim() ?? sourcePath;
}

function initialStatus({ interfaceType, sourcePath, route }) {
  if (["API action", "Minimal API route", "Supabase edge function"].includes(interfaceType)) {
    return {
      original: interfaceType === "API action"
        ? "Registered MVC action from the current route export; runtime scope not yet individually revalidated"
        : "Source-discovered HTTP entry point; runtime scope not yet individually revalidated",
      design: "N/A — API endpoint",
      functional: "Source metadata inventoried; request/response behavior not individually accepted",
      desktop: "N/A — API endpoint",
      tablet: "N/A — API endpoint",
      mobile: "N/A — API endpoint",
      backend: interfaceType === "API action"
        ? "Controller/source metadata in docs/bliss/launch-controller-routes.csv"
        : "Source entry point inventoried; runtime contract not individually verified",
      production: "Deployment/runtime status not individually verified",
      evidence: "Route export only; no per-action runtime evidence recorded",
    };
  }
  const sourceOnly = route.startsWith("Not routed");
  const moduleOnly = interfaceType === "Source module";
  return {
    original: `Present at source baseline df7b061; this interface has not been individually assessed`,
    design: "Not started — visual review/evidence pending",
    functional: moduleOnly ? "Module inventoried; callers and behavior not individually exercised" : "Not started — action-specific acceptance pending",
    desktop: "Not verified",
    tablet: "Not verified",
    mobile: "Not verified",
    backend: sourceOnly ? "Offline/prototype source only; no hosted backend" : "Source references inventoried; live data/auth/role behavior not verified",
    production: sourceOnly ? "Not deployed from the official app roots" : "Official-host deployment/readback not verified per interface",
    evidence: "No individual before/after or functional acceptance evidence recorded",
  };
}

function addRow(rows, { id, type, name, sourcePath, route, owner, source }) {
  const status = initialStatus({ interfaceType: type, sourcePath, route });
  rows.push({
    interface_id: id,
    interface_type: type,
    name,
    source_path: sourcePath,
    runtime_route_or_action: route,
    owner: owner ?? ownerFor(sourcePath, type),
    original_condition: status.original,
    design_upgrade_status: status.design,
    functional_upgrade_status: status.functional,
    desktop_compatibility: status.desktop,
    tablet_compatibility: status.tablet,
    mobile_compatibility: status.mobile,
    backend_integration: status.backend,
    production_deployment: status.production,
    verification_evidence: status.evidence,
  });
}

export function scanMarkup(rows, sourcePath, source, route, owner) {
  const elementPattern = /<(a|button|form|input|select|textarea|summary|details|dialog)\b([^>]*)>/gi;
  const duplicates = new Map();
  for (const match of source.matchAll(elementPattern)) {
    const tag = match[1].toLowerCase();
    const attributes = attrs(match[2] ?? "");
    const rest = source.slice(match.index + match[0].length);
    const closing = rest.search(new RegExp(`</${tag}\\s*>`, "i"));
    const body = ["a", "button", "summary"].includes(tag) && closing >= 0
      ? rest.slice(0, closing) : "";
    const isTab = attributes.role === "tab" || attributes["data-view"] !== undefined;
    const type = isTab ? "Tab/view" : ({
      a: "Link",
      button: "Button/action",
      form: "Form",
      input: "Field",
      select: "Field",
      textarea: "Field",
      summary: "Disclosure control",
      details: "Disclosure panel",
      dialog: "Dialog",
    })[tag];
    const label = (attributes["aria-label"] || attributes.title || attributes.id
      || attributes.name || attributes["data-view"] || readableText(body)
      || attributes.placeholder || tag).slice(0, 200);
    const destination = attributes.href || attributes.action || attributes["data-view"] || "";
    const controlOwner = isTab || ["Form", "Field", "Button/action", "Dialog"].includes(type)
      ? "Claude Max (functional behavior); Factory AI Max (presentation)"
      : owner;
    const identity = attributes.id || createHash("sha256")
      .update(JSON.stringify([tag, attributes.name, attributes.type, destination, label]))
      .digest("hex").slice(0, 16);
    const repeated = duplicates.get(identity) ?? 0;
    duplicates.set(identity, repeated + 1);
    addRow(rows, {
      id: `${type}:${sourcePath}:${identity}${repeated ? `:${repeated}` : ""}`,
      type,
      name: `${label}${destination ? ` → ${destination}` : ""}`,
      sourcePath,
      route,
      owner: controlOwner,
      source,
    });
  }
}

export function preserveEvidence(freshRows, existingRows) {
  const oldById = new Map(existingRows.map(row => [row.interface_id, row]));
  return freshRows.map(row => {
    const previous = oldById.get(row.interface_id);
    if (!previous) return row;
    return { ...row, ...Object.fromEntries(evidenceFields
      .filter(field => previous[field])
      .map(field => [field, previous[field]])) };
  });
}

function parseRouteRows(text) {
  const parsed = parseCsv(text);
  const names = parsed.shift();
  if (!names?.includes("method") || !names.includes("controller.action")) {
    throw new Error("The registered MVC route inventory has an unexpected header.");
  }
  return parsed.map(values => Object.fromEntries(names.map((name, index) => [name, values[index] ?? ""])));
}

export async function generateInventory() {
  const sourcePaths = await listSources();
  const rows = [];
  const pagePaths = sourcePaths.filter(path => path.endsWith(".html"));
  const markupPaths = sourcePaths.filter(path => /\.(?:html|jsx)$/.test(path));
  const jsPaths = sourcePaths.filter(path => /\.(?:js|jsx)$/.test(path));

  for (const sourcePath of pagePaths) {
    const source = await readFile(resolve(root, sourcePath), "utf8");
    const route = runtimeRoute(sourcePath);
    const owner = ownerFor(sourcePath, "Page");
    addRow(rows, {
      id: `Page:${sourcePath}`,
      type: sourcePath.startsWith("assets/") || sourcePath.startsWith("tools/")
        ? "Offline source artifact"
        : "Page",
      name: pageTitle(source, sourcePath),
      sourcePath,
      route,
      owner,
      source,
    });
    scanMarkup(rows, sourcePath, source, route, owner);
  }

  for (const sourcePath of sourcePaths.filter(path => path.endsWith(".jsx"))) {
    const source = await readFile(resolve(root, sourcePath), "utf8");
    scanMarkup(rows, sourcePath, source, runtimeRoute(sourcePath), ownerFor(sourcePath, "Source module"));
  }

  for (const sourcePath of sourcePaths.filter(path => /\.(?:js|jsx|css|mjs)$/.test(path))) {
    const route = runtimeRoute(sourcePath);
    addRow(rows, {
      id: `Source module:${sourcePath}`,
      type: "Source module",
      name: sourcePath,
      sourcePath,
      route,
      owner: ownerFor(sourcePath, "Source module"),
    });
    if (jsPaths.includes(sourcePath) && !markupPaths.includes(sourcePath)) {
      const source = await readFile(resolve(root, sourcePath), "utf8");
      scanMarkup(rows, sourcePath, source, route, ownerFor(sourcePath, "Source module"));
    }
  }

  const routeText = await readFile(resolve(root, "docs/bliss/launch-controller-routes.csv"), "utf8");
  const apiRows = parseRouteRows(routeText);
  for (const action of apiRows) {
    const controller = action["controller.action"].split(".")[0];
    addRow(rows, {
      id: `API:${action.method}:${action.route}:${action["controller.action"]}`,
      type: "API action",
      name: `${action.method} ${action.route} · ${action["controller.action"]}`,
      sourcePath: action.source,
      route: `${action.method} ${action.route}`,
      owner: ownerFor(controller, "API action"),
    });
  }

  const program = await readFile(resolve(root, "Bliss.Api/Program.cs"), "utf8");
  const minimalRoutePattern = /\bapp\.(MapGet|MapPost|MapPut|MapDelete|MapPatch|MapMethods|MapFallbackToFile)\s*\(\s*(["'])([^"']+)\2/g;
  const minimalRoutes = [...program.matchAll(minimalRoutePattern)];
  for (const [index, match] of minimalRoutes.entries()) {
    const method = match[1] === "MapFallbackToFile" ? "GET (fallback)" : match[1].slice(3).toUpperCase();
    const route = `${method} ${match[3]}`;
    addRow(rows, {
      id: `Minimal:${index}:${route}`,
      type: "Minimal API route",
      name: route,
      sourcePath: "Bliss.Api/Program.cs",
      route,
      owner: "Claude Max",
    });
  }

  const edgeRoot = resolve(root, "supabase/functions");
  const edgeDirectories = await readdir(edgeRoot, { withFileTypes: true });
  const edgeFunctions = [];
  for (const entry of edgeDirectories.filter(candidate => candidate.isDirectory())) {
    for (const extension of ["ts", "js"]) {
      const sourcePath = `supabase/functions/${entry.name}/index.${extension}`;
      try {
        await readFile(resolve(root, sourcePath), "utf8");
        edgeFunctions.push({ name: entry.name, sourcePath });
        break;
      } catch (error) {
        if (error.code !== "ENOENT") throw error;
      }
    }
  }
  for (const { name, sourcePath } of edgeFunctions) {
    addRow(rows, {
      id: `Supabase:${name}`,
      type: "Supabase edge function",
      name: `${name} · HTTP/method contract requires source review`,
      sourcePath,
      route: `/functions/v1/${name}`,
      owner: /(operator|readback|review|preflight|support)/i.test(name) ? "Claude Max" : "Factory AI Max",
    });
  }

  for (const registrationEnabled of [false, true]) {
    for (const page of portalPages) {
      addRow(rows, {
        id: `VercelPortal:${page}:advertiser-registration-${registrationEnabled ? "enabled" : "disabled"}`,
        type: "Generated deployment variant",
        name: `Corporate ${page} · advertiser registration ${registrationEnabled ? "enabled" : "disabled"}`,
        sourcePath: `frontend/public/${page === "index.html" ? "global-media.html" : page}`,
        route: `https://alphacreativecontent.com/${page === "index.html" ? "" : page} · registration=${registrationEnabled}`,
        owner: "Factory AI Max",
      });
    }
  }

  const baselineSources = new Set(execFileSync("git",
    ["ls-tree", "-r", "--name-only", baseline], { cwd: root }).toString().trim().split("\n"));
  for (const row of rows) {
    if (!baselineSources.has(row.source_path) && !["API action"].includes(row.interface_type)) {
      row.original_condition = "New task source or generated surface; individual baseline assessment pending";
    }
  }
  let existingRows = [];
  try {
    const existing = parseCsv(await readFile(resolve(root, "docs/bliss/agm-ui-360-coverage.csv"), "utf8"));
    const columns = existing.shift();
    existingRows = existing.map(values => Object.fromEntries(columns.map((name, index) => [name, values[index] ?? ""])));
  } catch (error) {
    if (error.code !== "ENOENT") throw error;
  }
  const reconciled = preserveEvidence(rows, existingRows);
  const currentIds = new Set(rows.map(row => row.interface_id));
  for (const previous of existingRows) {
    if (!currentIds.has(previous.interface_id)
      && previous.verification_evidence
      && !previous.verification_evidence.startsWith("No individual")
      && !previous.verification_evidence.startsWith("Route export only")) {
      reconciled.push({ ...previous, interface_type: "Retired source — reconcile evidence" });
    }
  }
  rows.splice(0, rows.length, ...reconciled);
  rows.sort((a, b) => a.interface_type.localeCompare(b.interface_type)
    || a.source_path.localeCompare(b.source_path)
    || a.interface_id.localeCompare(b.interface_id));
  const output = [
    header.map(csvCell).join(","),
    ...rows.map(row => header.map(column => csvCell(row[column])).join(",")),
  ].join("\n") + "\n";
  await writeFile(resolve(root, "docs/bliss/agm-ui-360-coverage.csv"), output);

  const counts = Object.fromEntries([...new Set(rows.map(row => row.interface_type))]
    .sort().map(type => [type, rows.filter(row => row.interface_type === type).length]));
  const operationsViews = new Set(rows
    .filter(row => row.interface_type === "Tab/view" && row.source_path === "frontend/operations/index.html")
    .map(row => row.name));
  const primaryOperationsViews = [...operationsViews].filter(name => name.includes(" → #/")).length;
  const htmlCount = pagePaths.length;
  const routeCount = apiRows.length;
  const markdown = `# AGM-UI-360 interface coverage register

Generated from repository sources at commit \`df7b061\` (the \`#867\` merge baseline). Rebuild with:

\`\`\`sh
node scripts/agm-ui360-inventory.mjs
\`\`\`

## Inventory counts

- ${htmlCount} tracked HTML documents across runtime roots and local/offline source artifacts.
- ${counts["Page"] ?? 0} production/runtime HTML pages; ${counts["Offline source artifact"] ?? 0} offline/prototype documents are explicitly marked as not routed.
- ${operationsViews.size} distinct Mission Control tab/view controls, including ${primaryOperationsViews} primary hash-routed views and the remaining in-view tabs; ${counts["Tab/view"] ?? 0} total source-discovered tab/view rows.
- ${counts["Form"] ?? 0} forms, ${counts["Button/action"] ?? 0} buttons, ${counts["Link"] ?? 0} links, ${counts["Field"] ?? 0} fields, ${counts["Dialog"] ?? 0} dialog elements, and ${counts["Disclosure control"] ?? 0} disclosure controls in HTML/JSX or UI templates.
- ${counts["Source module"] ?? 0} CSS/JavaScript/JSX source modules.
- ${routeCount} registered MVC method/route actions, sourced from [the exact route export](launch-controller-routes.csv).
- ${minimalRoutes.length} source-discovered Minimal API/static-fallback mappings and ${edgeFunctions.length} Supabase Edge Function entry points are tracked separately from MVC rows.
- ${portalPages.length} generated Vercel HTML pages are tracked in each advertiser-registration build state (${portalPages.length * 2} deployment-variant rows).
- Full row-level register: [agm-ui-360-coverage.csv](agm-ui-360-coverage.csv).

## Ownership boundary

- **Factory AI Max:** shared ALPHA design tokens, corporate and customer-facing HTML/CSS, responsive visual shell, public portal presentation, and page-level evidence register.
- **Claude Max:** Mission Control and internal operations views, financial-review SPA, Commercial Desk, staff/operator workspaces, and behavior/API acceptance for stateful forms and dashboard actions. Claude should consume the shared design tokens rather than edit Factory-owned core presentation files without coordination.
- Interactive controls on public/customer pages are split by file boundary: Factory owns markup/styles; Claude owns coordinated behavioral changes to the dedicated JS/API workflow layer. Any exception must be called out before touching overlapping files.

## Acceptance status at inventory creation

Source discovery never marks an interface complete. Per-page screenshots, 1440/768/390px behavior, keyboard/accessibility checks, console/network findings, functional outcomes, authenticated role results, production-deployment readbacks, and rollback evidence must be entered explicitly. Regeneration preserves existing evidence/status fields and retains removed surfaces with recorded evidence for reconciliation. Initial rows are pending or unverified, not inferred successful from a source file, route registration, or HTTP 200.

The operations navigation and in-view tabs are enumerated from \`data-view\`/tab markup. Dynamic controls and data states are cross-referenced by their HTML/JS/JSX source module, but static scanning does not prove all runtime-generated controls or server-side authorization; they require the owning engineer's manual control/state audit. MVC route rows are endpoints, not visual pages. Existing authorization, tenant, consent, CSRF, payment and feature-gate contracts remain authoritative.

The financial-review screen is build-packaged from \`bliss-frontend\`; the offline commercial desk and artwork prototype are included for accountability but are not served pages. Vercel-generated portal variants are listed as build output and must be verified from their actual deployment artifacts. MVC, Minimal API, Edge Function, static-file and fallback rows are different runtime surfaces; source discovery is not proof of authorized execution. Internal routes remain protected and are not made public by this design inventory.

This register covers the Bliss repository. The entire Factory ecosystem and any external interfaces still need cross-repository reconciliation; these counts are not a claim of global-platform 100% coverage.
`;
  await writeFile(resolve(root, "docs/bliss/agm-ui-360-coverage.md"), markdown);
  return {
    rows: rows.length,
    htmlDocuments: htmlCount,
    mvcActions: routeCount,
    minimalRoutes: minimalRoutes.length,
    edgeFunctions: edgeFunctions.length,
    counts,
  };
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const result = await generateInventory();
  console.log(JSON.stringify(result, null, 2));
}
