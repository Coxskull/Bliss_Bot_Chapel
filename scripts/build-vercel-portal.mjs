import { mkdir, readFile, copyFile, writeFile } from 'node:fs/promises';
import { resolve, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';
import navigation from '../frontend/public/launch-navigation.js';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const input = process.env.BLISS_APPLICATION_ORIGIN;
if (!input) throw new Error('Set BLISS_APPLICATION_ORIGIN to the deployed Railway application HTTPS origin.');
const origin = new URL(input);
if (origin.protocol !== 'https:' || origin.username || origin.password || origin.pathname !== '/' || origin.search || origin.hash) {
  throw new Error('BLISS_APPLICATION_ORIGIN must be an HTTPS origin without credentials, path, query or fragment.');
}
const source = resolve(root, 'frontend/public');
const output = resolve(root, '.vercel-portal');
function publicPage(page) {
  page = page.replace(/href="([^"]+)"/g, (_, value) => {
    const target = new URL(value, 'https://alphacreativecontent.com');
    if (process.env.ALPHA_ADVERTISER_REGISTRATION_PUBLIC_ENABLED !== 'true'
        && target.pathname === '/advertiser-registration.html'
        && ['https://alphacreativecontent.com', origin.origin].includes(target.origin))
      return `href="${new URL('/advertiser-login.html', origin).href}" title="Check advertiser registration availability on the application website"`;
    return `href="${navigation.href(value, 'https://alphacreativecontent.com', origin.origin, true)}"`;
  });
  if (!page.includes('name="alpha-application-origin"'))
    page = page.replace('</head>', `<meta name="alpha-application-origin" content="${origin.origin}">\n</head>`);
  return page;
}
let html = await readFile(resolve(source, 'global-media.html'), 'utf8');
// Open the whole protected workspace on the application origin. Never split
// its session, CSRF and OIDC requests across Vercel and Railway origins.
for (const route of ['/', '/production.html', '/brand-intake.html', '/login.html']) {
  html = html.replaceAll(`href="${route}"`, `href="${new URL(route, origin).href}"`);
}
html = html.replaceAll('href="/global-media.html"', 'href="/"');
// Owner-authorized fictional, browser-only advertising trial. Never expose protected
// Creative Academy, registered accounts, campaigns, payment, or live creator inventory.
const demoSlot = html.includes('<!-- public-demo-slot -->') ? '<!-- public-demo-slot -->' : '</main>';
if (!html.includes(demoSlot) || html.includes('id="alpha-demo-heading"')) {
  throw new Error('Public demo placement missing or duplicate');
}
html = html.replace(demoSlot, '<section class="journey" aria-labelledby="alpha-demo-heading"><div><p class="eyebrow">FICTIONAL ADVERTISING DEMONSTRATION</p><h2 id="alpha-demo-heading">Try our 2, 4 and 6-space creative layout.</h2><p>Preview original fictional advertisement frames in your browser. This is not a creator booking, paid campaign, or available placement.</p></div><div><p>Generate an original PNG draft or a short fictional WebM illustration. Zero AI credits and no account required; nothing is uploaded or delivered.</p><p><a href="/real-estate-showcase.html">Open the free fictional ad composer</a></p></div></section>\n' + demoSlot);


if (process.env.ALPHA_ASK_ALPHA_FRONTEND_ENABLED === 'true') {
  // Website release switch: NOT sufficient for paid API activation.
  // The existing Supabase gateway independently checks consent, network
  // provenance, provider configuration, emergency disable and usage receipts.
  if (!html.includes('data-ask-alpha-ai="false"') ||
      !html.includes('id="ask-alpha-ai-consent-panel" hidden'))
    throw Error('Ask Alpha AI consent/release controls missing; refuse public build');
  html = html.replace('data-ask-alpha-ai="false"', 'data-ask-alpha-ai="true"');
  html = html.replace(
    'This is a scripted informational guide, not a live AI model or human support. The chat itself does not collect account data or submit forms.',
    'Optional AI answers are available with your explicit processing consent. AI can make mistakes and is not a human representative, approved campaign or binding quote.'
  );
}

await mkdir(resolve(output, 'assets'), { recursive: true });
if(process.env.ALPHA_ASK_ALPHA_IMAGE_FRONTEND_ENABLED==="true"){
  if(!html.includes('data-image-enabled="false"')||!html.includes('id="illustration-consent" type="checkbox"')||!html.includes('id="illustration-live" hidden'))
    throw Error("Illustration consent/release controls missing");
  html=html.replace('data-image-enabled="false"','data-image-enabled="true"');
}
// AGM-019 Task 8: Ask Alpha links to the authenticated dashboard and reads the public catalog on the
// application origin. Public configuration, not a credential.
if (!html.includes('</head>') || html.includes('name="alpha-application-origin"')) throw new Error('Portal head changed; fail closed');
html = html.replace('</head>', `<meta name="alpha-application-origin" content="${origin.origin}">\n</head>`);
await writeFile(resolve(output, 'index.html'), publicPage(html));
await copyFile(resolve(source, 'global-media.css'), resolve(output, 'global-media.css'));
for (const filename of ['robots.txt','sitemap.xml']) await copyFile(resolve(source, filename), resolve(output, filename));
await copyFile(resolve(source, 'alpha-brand-system.css'), resolve(output, 'alpha-brand-system.css'));
await copyFile(resolve(source, 'bliss-ui.css'), resolve(output, 'bliss-ui.css'));
await copyFile(resolve(source, 'favicon.ico'), resolve(output, 'favicon.ico'));
await copyFile(resolve(source, 'launch-navigation.js'), resolve(output, 'launch-navigation.js'));
await copyFile(resolve(source, 'launch-status.js'), resolve(output, 'launch-status.js'));
await copyFile(resolve(source, 'public-catalog.js'), resolve(output, 'public-catalog.js'));
await copyFile(resolve(source, 'assets/alpha-global-media-logo.svg'), resolve(output, 'assets/alpha-global-media-logo.svg'));

// The two account-specific notices are READ-ONLY, effective-dated policy pages.
// Publishing them NEVER publishes advertiser-registration.html, sign-in cookies,
// private account-rights forms or protected API endpoints.
// Public interest forms, policy pages and the creator account explainer may
// be published on Vercel. The authenticated dashboard and password setup stay
// on Railway so OIDC cookies, CSRF and API calls remain same-origin.
for (const filename of [
  'join-creator.html', 'join-advertiser.html', 'privacy-request.html',
  'advertising-medellin.html', 'advertising-bucharest.html',
  'creator-account.html', 'creator-login.html', 'advertiser-login.html',
  'alpha-privacy.html', 'alpha-terms.html',
  'advertiser-account-privacy.html', 'advertiser-account-terms.html',
  'services.html', 'contact.html', 'support.html',
  'source-media.html', 'acquisition.html', 'workspace-access.html',
  'support-operator.html', 'support-operator.css', 'support-operator.js',
  'alpha-intake.css', 'alpha-intake.js'
]) {
  if (filename.endsWith('.html') && filename !== 'support-operator.html')
    await writeFile(resolve(output, filename), publicPage(await readFile(resolve(source, filename), 'utf8')));
  else await copyFile(resolve(source, filename), resolve(output, filename));
}
let creatorAccount = await readFile(resolve(source, 'creator-account.html'), 'utf8');
for (const route of [
  '/creator-dashboard.html',
  '/creator-registration.html',
  '/api/auth/login?returnUrl=%2Fcreator-dashboard.html'
]) {
  creatorAccount = creatorAccount.replaceAll(
    `href="${route}"`,
    `href="${new URL(route, origin).href}"`
  );
}
await writeFile(resolve(output, 'creator-account.html'), publicPage(creatorAccount));

// Only account login redirects leave Vercel: passwords and sessions remain
// on Railway. Never publish protected dashboards or their API requests here.
for (const [filename, routes] of [
  ['creator-login.html', ['/api/auth/login?returnUrl=%2Fcreator-dashboard.html', '/creator-registration.html']],
  ['advertiser-login.html', [
    '/api/auth/login?returnUrl=%2Fadvertiser-registration.html',
    '/advertiser-registration.html#account-recovery'
  ]]
]) {
  let page = await readFile(resolve(source, filename), 'utf8');
  for (const route of routes) {
    page = page.replaceAll(`href="${route}"`, `href="${new URL(route, origin).href}"`);
  }
  if (filename === 'advertiser-login.html') {
    // Account creation and auth cookies must remain on the application origin.
    // Until a separately verified hosted-registration release, do not send
    // Vercel visitors to an unbuilt registration page (a misleading 404).
    const link = '<a class="submit secondary-action" href="/advertiser-registration.html">Register advertiser account</a>';
    if (!page.includes(link)) throw new Error('Advertiser registration entry changed; fail closed');
    if (process.env.ALPHA_ADVERTISER_REGISTRATION_PUBLIC_ENABLED === 'true') {
      page = page.replace(link, link.replace(
        'href="/advertiser-registration.html"',
        `href="${new URL('/advertiser-registration.html', origin).href}"`
      ));
    } else {
      page = page.replace(link,
        `<a class="submit secondary-action" href="${new URL('/advertiser-login.html', origin).href}">Check advertiser registration availability</a>`);
    }
  }
  await writeFile(resolve(output, filename), publicPage(page));
}

// Public-only files: deterministic vectors and non-sensitive browser-side rendering.
for (const filename of [
  'ad-composer.js', 'real-estate-showcase.js',
  'real-estate-showcase-page.js', 'production.css'
]) await copyFile(resolve(source, filename), resolve(output, filename));
let demoHtml = await readFile(resolve(source, 'real-estate-showcase.html'), 'utf8');
demoHtml = demoHtml.replace('href="/production.html"', 'href="/"');
await writeFile(resolve(output, 'real-estate-showcase.html'), demoHtml);

await copyFile(resolve(source, 'wedding-planner.js'), resolve(output, 'wedding-planner.js'));
await copyFile(resolve(source, 'assets/bliss-chapel-hero.jpg'), resolve(output, 'assets/bliss-chapel-hero.jpg'));
await mkdir(resolve(output, 'assets/agx'), { recursive: true });
for (const name of ['globe-560', 'globe-1120', 'chapel-480', 'chapel-800', 'askalpha-480', 'askalpha-800', 'academy-480', 'academy-800',
  'matchmaking-480', 'matchmaking-800', 'fleet-480', 'fleet-800', 'realestate-480', 'realestate-800'])
  for (const ext of ['webp', 'avif']) await copyFile(resolve(source, `assets/agx/${name}.${ext}`), resolve(output, `assets/agx/${name}.${ext}`));
// P0 milestone 1: one corporate departments index. Every department opens on the application origin through the
// temporary (307) redirects in vercel.json, so sessions, CSRF and OIDC never split across origins; no proxy.
const vercelConfig = JSON.parse(await readFile(resolve(root, 'vercel.json'), 'utf8'));
const departmentLabels = {
  '/ask-alpha': ['Ask Alpha', 'Consultation on this website (corporate home)'],
  '/chapel': ['Bliss Chapel', 'Creator and advertiser matchmaking home (application)'],
  '/operations': ['Mission Control console', 'All 29 operations views (staff sign-in)'],
  '/mission-control': ['Mission Control overview', 'Operational activity, commands and reconciliation'],
  '/executive': ['Executive overview', 'Stored readings across departments'],
  '/fleet': ['Fleet', 'Independent fleets, lane tempo and spend ceilings'],
  '/factory': ['Factory (staff preparation)', 'Campaign preparation and Factory artwork'],
  '/academy': ['Creative Academy', 'Production briefs, candidates and reviews'],
  '/academy-assessment': ['Academy assessment', 'Internal assessment workspace'],
  '/planner': ['The Wedding Planner', 'Brand intake and planning workspace'],
  '/handoff': ['Creative handoff', 'Approvals, campaigns and plans'],
  '/measurement': ['Campaign evidence', 'Observations, proposals and reviews'],
  '/commercial-desk': ['Commercial Desk', 'Quotes, orders and fulfillment (staff)'],
  '/financial-review': ['Financial review', 'Ledger review (payments stay disabled)'],
  '/ai-workspace': ['AI workspace', 'Controlled AI drafts (consent and budget enforced)'],
  '/advertiser': ['Advertiser portal', 'Advertiser dashboard (sign-in)'],
  '/creator': ['Creator portal', 'Creator dashboard (sign-in)'],
  '/sign-in': ['Sign in', 'Existing secure sign-in']
};
// vercel.json is static, so the redirects name the production application domain. Test builds may use another
// BLISS_APPLICATION_ORIGIN; the redirects must still target only the production application origin, over HTTPS.
const productionApplicationOrigin = 'https://app.alphacreativecontent.com';
const departmentRedirects = vercelConfig.redirects || [];
for (const r of departmentRedirects) {
  // Either the corporate home's own Ask Alpha anchor, or the production application origin over HTTPS.
  const sameOriginAnchor = /^\/#[a-z-]+$/.test(r.destination);
  const target = new URL(r.destination, 'https://alphacreativecontent.com');
  if ((!sameOriginAnchor && (target.origin !== productionApplicationOrigin || target.username || target.password))
      || r.permanent !== false || !departmentLabels[r.source])
    throw new Error('Department redirect must be a labelled temporary redirect to the production application origin: ' + r.source);
}
if (departmentRedirects.length !== Object.keys(departmentLabels).length) throw new Error('Department index and redirects differ');
const escapeText = value => value.replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
// Group the existing canonical routes into work areas; never invent a new endpoint.
const departmentGroups = [
  ['Command', ['/operations', '/executive', '/mission-control', '/fleet']],
  ['Creative production', ['/factory', '/academy', '/academy-assessment', '/planner', '/handoff', '/measurement']],
  ['Commercial', ['/chapel', '/commercial-desk', '/financial-review', '/ai-workspace']],
  ['Customer access', ['/ask-alpha', '/advertiser', '/creator', '/sign-in']]
];
const departmentDescriptions = {
  '/operations': 'Operations console', '/executive': 'Executive readings',
  '/mission-control': 'Activity and commands', '/fleet': 'Fleets and lane tempo',
  '/factory': 'Campaign preparation and artwork', '/academy': 'Briefs, candidates and reviews',
  '/academy-assessment': 'Internal assessment', '/planner': 'Brand intake and planning',
  '/handoff': 'Approvals and handoff', '/measurement': 'Campaign evidence',
  '/chapel': 'Creator–advertiser matchmaking', '/commercial-desk': 'Quotes and fulfillment',
  '/financial-review': 'Ledger review · payments disabled', '/ai-workspace': 'AI drafts · consent and budget',
  '/ask-alpha': 'Consultation', '/advertiser': 'Advertiser dashboard',
  '/creator': 'Creator dashboard', '/sign-in': 'Existing ALPHA account'
};
const groupedPaths = departmentGroups.flatMap(([, paths]) => paths);
if (new Set(groupedPaths).size !== groupedPaths.length ||
    groupedPaths.length !== departmentRedirects.length ||
    departmentRedirects.some(r => !groupedPaths.includes(r.source) || !departmentDescriptions[r.source]))
  throw new Error('Department groups must contain every canonical route exactly once');
const departmentSections = departmentGroups.map(([label, paths], i) => `<section aria-labelledby="group-${i}">
<h2 id="group-${i}">${escapeText(label)}</h2>
<ul class="agm-grid department-grid">
${paths.map(path => `<li><a class="agm-card department-card" href="${path}"><strong>${escapeText(departmentLabels[path][0])}</strong><span class="agm-muted">${escapeText(departmentDescriptions[path])}</span><span class="department-arrow" aria-hidden="true">→</span></a></li>`).join('\n')}
</ul></section>`).join('\n');
await writeFile(resolve(output, 'departments.html'), `<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Departments | ALPHA GLOBAL MEDIA</title><meta name="robots" content="noindex,nofollow">
<link rel="stylesheet" href="/alpha-brand-system.css"><link rel="icon" href="/favicon.ico" sizes="any">
<style>
*{box-sizing:border-box}body{margin:0;color:var(--agm-text);background:var(--agm-paper);font-family:var(--agm-font)}
.department-header{background:var(--agm-navy);border-bottom:3px solid var(--agm-gold);padding:12px clamp(16px,4vw,48px)}
.department-header-inner{max-width:1240px;margin:auto;display:flex;gap:16px;align-items:center;justify-content:space-between;flex-wrap:wrap}
.department-header .brand{max-width:200px;height:52px}
.department-main{max-width:1336px;margin:auto;padding:clamp(20px,4vw,48px)}
.department-intro{display:flex;align-items:flex-end;justify-content:space-between;gap:16px;flex-wrap:wrap;margin-bottom:32px}
.department-intro p{margin:8px 0 0;font-size:.95rem}
.department-main section{margin:0 0 28px}
.department-main h2{margin:0 0 12px;font-size:1.12rem;color:var(--agm-navy)}
.department-grid{margin:0;padding:0;list-style:none;grid-template-columns:repeat(auto-fit,minmax(min(100%,240px),1fr))}
.department-grid li{min-width:0}
.department-card{position:relative;display:flex;flex-direction:column;gap:7px;height:100%;min-height:108px;padding:18px 44px 18px 18px;border-left:3px solid var(--agm-gold);text-decoration:none;color:var(--agm-navy)}
.department-card strong{font-size:1rem;line-height:1.35;overflow-wrap:anywhere}
.department-card .agm-muted{font-size:.83rem;line-height:1.45}
.department-card:hover{border-color:var(--agm-gold);box-shadow:var(--agm-shadow-raised)}
.department-arrow{position:absolute;right:17px;top:20px;color:var(--agm-gold-deep);font-size:1.2rem}
</style></head>
<body><header class="department-header"><div class="department-header-inner">
<a class="brand" href="/" aria-label="ALPHA GLOBAL MEDIA home">ALPHA GLOBAL MEDIA</a>
<a href="/sign-in" class="agm-button agm-button--accent">Sign in</a>
</div></header>
<main class="department-main"><div class="department-intro"><div>
<h1 class="agm-page-heading">Departments</h1>
<p class="agm-muted">Choose a workspace. Approved accounts are required for protected pages.</p>
</div></div>
${departmentSections}
</main></body></html>
`);

// Fail Vercel builds if the public inquiry hero loses safe routes or disclosures.
await import('./task19-public-cta-smoke.mjs');
await import('./alpha-corporate-ui-smoke.mjs');
await import('./bliss-open-page-ui.test.mjs');
await import('./task21-public-manual-support-smoke.mjs');
await import('./task21-production-operator-browser-safety.mjs');
await import('./alpha-public-demo-safety.test.mjs');
await import('./alpha-commercial-discovery.test.mjs');
console.log('Built Vercel workspace portal. Application origin is public configuration, not a credential.');
