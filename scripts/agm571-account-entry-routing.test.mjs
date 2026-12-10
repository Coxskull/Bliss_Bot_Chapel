import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile, access } from 'node:fs/promises';

const root = new URL('../', import.meta.url);
const load = file => readFile(new URL(file, root), 'utf8');
const config = JSON.parse(await load('vercel.json'));
const applicationOrigin = 'https://bliss-bot-production-5eb8.up.railway.app';
const entryPaths = [
  '/advertiser-registration.html',
  '/creator-registration.html',
  '/advertiser-dashboard.html',
  '/creator-dashboard.html',
  '/api/auth/login'
];

test('only five exact supported entry paths redirect to the existing application', () => {
  assert.deepEqual(config.redirects.map(route => route.source).sort(), [...entryPaths].sort());
  assert.equal(config.rewrites, undefined, 'never proxy protected APIs or cookies');
  assert.equal(config.routes, undefined, 'no alternate catch-all routing');
  for (const route of config.redirects) {
    assert.deepEqual(Object.keys(route).sort(), ['destination', 'source', 'statusCode']);
    assert.equal(route.destination, applicationOrigin + route.source);
    // 303 is temporary and converts unexpected POST requests to GET instead
    // of forwarding a credential-bearing body across origins like 307/308.
    assert.equal(route.statusCode, 303);
    const destination = new URL(route.destination);
    assert.equal(destination.search, '', 'Vercel preserves the incoming query');
    assert.equal(destination.hash, '', 'browser preserves the recovery fragment');
    assert.equal(destination.username + destination.password, '');
  }
});

test('auth callbacks, internal APIs, operator pages and restricted workspaces are not redirected', () => {
  const privatePaths = [
    '/api/auth/session', '/api/auth/logout', '/api/auth/supabase-config',
    '/signin-oidc', '/signout-callback-oidc', '/api/creators/register',
    '/api/advertisers/register', '/api/internal/creative-readiness',
    '/staff-creative-preparation.html', '/internal-academy-assessment.html',
    '/creator-operator-review.html', '/advertiser-operator-review.html',
    '/operations', '/webhooks/stripe/starter', '/mcp',
    '/login.html', '/brand-intake.html', '/production.html',
    '/creator-registration.js', '/advertiser-dashboard.js'
  ];
  for (const path of privatePaths) {
    assert.ok(!config.redirects.some(route => route.source === path), path);
  }
});

test('generated public account pages use local entry links and never collect passwords', async () => {
  for (const [file, paths] of [
    ['creator-account.html', [
      '/creator-registration.html', '/creator-dashboard.html',
      '/api/auth/login?returnUrl=%2Fcreator-dashboard.html'
    ]],
    ['creator-login.html', [
      '/creator-registration.html', '/api/auth/login?returnUrl=%2Fcreator-dashboard.html'
    ]],
    ['advertiser-login.html', [
      '/api/auth/login?returnUrl=%2Fadvertiser-registration.html',
      '/advertiser-registration.html#account-recovery'
    ]]
  ]) {
    const page = await load('.vercel-portal/' + file);
    for (const path of paths) assert.ok(page.includes(`href="${path}"`), `${file}: ${path}`);
    assert.doesNotMatch(page, /<input\b[^>]*type=["']password["']|<form\b/i);
    assert.doesNotMatch(page, /href="https:\/\/[^"]+\/(?:api\/auth\/login|creator-registration\.html|creator-dashboard\.html|advertiser-registration\.html)/);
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
    'creator-registration.html', 'creator-registration.js',
    'advertiser-registration.html', 'advertiser-registration.js',
    'creator-dashboard.html', 'creator-dashboard.js',
    'advertiser-dashboard.html', 'advertiser-dashboard.js',
    'creator-operator-review.html', 'advertiser-operator-review.html',
    'advertiser-account-rights.html', 'staff-creative-preparation.html',
    'internal-academy-assessment.html', 'oauth-consent.html', 'account-setup.html',
    'login.html', 'brand-intake.html', 'production.html'
  ]) {
    await assert.rejects(access(new URL('.vercel-portal/' + file, root)), { code: 'ENOENT' });
  }
});

test('support operator security headers remain restrictive', () => {
  const headers = config.headers.find(route => route.source === '/support-operator.html').headers;
  const values = Object.fromEntries(headers.map(header => [header.key, header.value]));
  assert.equal(values['Cache-Control'], 'no-store, max-age=0');
  assert.equal(values['X-Robots-Tag'], 'noindex, nofollow, noarchive');
  assert.equal(values['Referrer-Policy'], 'no-referrer');
  assert.ok(values['Content-Security-Policy'].includes("default-src 'none'"));
  assert.ok(values['Content-Security-Policy'].includes("form-action 'none'"));
  assert.ok(values['Content-Security-Policy'].includes("frame-ancestors 'none'"));
});
