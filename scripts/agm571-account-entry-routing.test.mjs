import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile, access } from 'node:fs/promises';

const root = new URL('../', import.meta.url);
const load = file => readFile(new URL(file, root), 'utf8');
const config = JSON.parse(await load('vercel.json'));
const applicationOrigin = 'https://app.alphacreativecontent.com';
const entryPaths = [
  '/advertiser-registration.html', '/creator-registration.html',
  '/advertiser-dashboard.html', '/creator-dashboard.html',
  '/api/auth/login', '/account-setup.html', '/oauth-consent.html'
];
const disabledPaths = [
  '/advertiser-account-rights.html', '/advertiser-signin-preview.html', '/ai-workspace.html',
  '/ask-alpha-consent-preview.html', '/brand-intake.html', '/campaign-handoff.html',
  '/campaign-measurement.html', '/creator-registration-preview.html', '/creator-signin-preview.html',
  '/login.html', '/production.html'
];
const staffPaths = [
  '/advertiser-operator-review.html', '/creator-operator-review.html',
  '/internal-academy-assessment.html', '/staff-creative-preparation.html'
];

test('account entry paths redirect only to the first-party application host', () => {
  assert.deepEqual(config.redirects.map(route => route.source).sort(), [...entryPaths].sort());
  for (const route of config.redirects) {
    assert.deepEqual(Object.keys(route).sort(), ['destination', 'source', 'statusCode']);
    assert.equal(route.destination, applicationOrigin + route.source);
    assert.doesNotMatch(route.destination, /railway\.app|vercel\.app/);
    // 303 is temporary and converts unexpected POST requests to GET instead
    // of forwarding a credential-bearing body like 307/308.
    assert.equal(route.statusCode, 303);
    const destination = new URL(route.destination);
    assert.equal(destination.search + destination.hash + destination.username + destination.password, '');
  }
});

test('rewrites stay inside the deployment: no proxy to any external origin', () => {
  for (const rule of config.rewrites) {
    assert.ok(rule.destination.startsWith('/') && !rule.destination.startsWith('//'), rule.source);
    assert.doesNotMatch(rule.source, /[:*(]/, 'exact paths only');
  }
  assert.equal(config.routes, undefined);
});

test('disabled and staff paths keep their exact address and show branded status pages', () => {
  const target = Object.fromEntries(config.rewrites.map(rule => [rule.source, rule.destination]));
  for (const path of disabledPaths) assert.equal(target[path], '/unavailable.html', path);
  for (const path of staffPaths) assert.equal(target[path], '/restricted.html', path);
  assert.equal(target['/global-media.html'], '/index.html');
  const robots = config.headers.find(rule => rule.source.includes('unavailable'));
  for (const path of [...disabledPaths, ...staffPaths, '/unavailable.html', '/restricted.html']) {
    assert.ok(new RegExp('^' + robots.source + '$').test(path), 'noindex header for ' + path);
  }
});

test('auth callbacks, APIs and internal operations are neither redirected nor rewritten', () => {
  const routed = new Set([...config.redirects, ...config.rewrites].map(rule => rule.source));
  for (const path of [
    '/api/auth/session', '/api/auth/logout', '/api/auth/supabase-config', '/signin-oidc',
    '/signout-callback-oidc', '/api/creators/register', '/api/advertisers/register',
    '/api/internal/creative-readiness', '/operations', '/webhooks/stripe/starter', '/mcp',
    '/creator-registration.js', '/advertiser-dashboard.js', '/staff-creative-preparation.js'
  ]) assert.ok(!routed.has(path), path);
});

test('status pages are informational only', async () => {
  for (const file of ['unavailable.html', 'restricted.html']) {
    const page = await load('.vercel-portal/' + file);
    assert.match(page, /ALPHA GLOBAL MEDIA/);
    assert.match(page, /<meta name="robots" content="noindex, nofollow">/);
    assert.doesNotMatch(page, /<form\b|<input\b|<script\b|https?:\/\//i);
  }
  const restricted = await load('.vercel-portal/restricted.html');
  for (const path of staffPaths) assert.ok(!restricted.includes(path), 'no link to ' + path);
});

test('generated public account pages use local entry links and never collect passwords', async () => {
  for (const [file, paths] of [
    ['creator-account.html', ['/creator-registration.html', '/creator-dashboard.html', '/api/auth/login?returnUrl=%2Fcreator-dashboard.html']],
    ['creator-login.html', ['/creator-registration.html', '/api/auth/login?returnUrl=%2Fcreator-dashboard.html']],
    ['advertiser-login.html', ['/api/auth/login?returnUrl=%2Fadvertiser-registration.html', '/advertiser-registration.html#account-recovery']]
  ]) {
    const page = await load('.vercel-portal/' + file);
    for (const path of paths) assert.ok(page.includes(`href="${path}"`), `${file}: ${path}`);
    assert.doesNotMatch(page, /<input\b[^>]*type=["']password["']|<form\b|railway\.app/i);
  }
});

test('public creator account notices are published as static pages', async () => {
  for (const file of ['creator-account-privacy.html', 'creator-account-terms.html']) {
    const page = await load('.vercel-portal/' + file);
    assert.doesNotMatch(page, /<form\b|<script\b/i);
  }
});

test('advertiser registration discovery keeps its existing explicit release gate', async () => {
  const page = await load('.vercel-portal/advertiser-login.html');
  const enabled = process.env.ALPHA_ADVERTISER_REGISTRATION_PUBLIC_ENABLED === 'true';
  assert.equal(page.includes('href="/advertiser-registration.html"'), enabled);
  assert.equal(page.includes('Account registration not yet available'), !enabled);
});

test('protected registration, dashboard and staff files remain absent from the static portal', async () => {
  for (const file of [
    'creator-registration.html', 'creator-registration.js', 'advertiser-registration.html',
    'advertiser-registration.js', 'creator-dashboard.html', 'creator-dashboard.js',
    'advertiser-dashboard.html', 'advertiser-dashboard.js', 'creator-operator-review.html',
    'advertiser-operator-review.html', 'advertiser-account-rights.html', 'staff-creative-preparation.html',
    'internal-academy-assessment.html', 'oauth-consent.html', 'account-setup.html',
    'login.html', 'brand-intake.html', 'production.html'
  ]) await assert.rejects(access(new URL('.vercel-portal/' + file, root)), { code: 'ENOENT' });
});

test('support operator security headers remain restrictive', () => {
  const values = Object.fromEntries(config.headers.find(route => route.source === '/support-operator.html')
    .headers.map(header => [header.key, header.value]));
  assert.equal(values['Cache-Control'], 'no-store, max-age=0');
  assert.equal(values['X-Robots-Tag'], 'noindex, nofollow, noarchive');
  assert.ok(values['Content-Security-Policy'].includes("default-src 'none'"));
  assert.ok(values['Content-Security-Policy'].includes("form-action 'none'"));
});
