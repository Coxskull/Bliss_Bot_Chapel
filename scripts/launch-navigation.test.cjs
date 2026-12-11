const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const navigation = require('../frontend/public/launch-navigation.js');
const source = fs.readFileSync(path.join(__dirname, '../frontend/public/launch-navigation.js'), 'utf8');
const app = 'https://app.alphacreativecontent.com';
const corporate = 'https://alphacreativecontent.com';

test('corporate links use the application origin for every account and staff entry', () => {
  for (const route of navigation.applicationPaths) {
    assert.equal(navigation.href(route, corporate, app, true), app + route);
  }
  assert.equal(navigation.href('/api/auth/login?returnUrl=%2Fcreator-dashboard.html', corporate, app, true),
    app + '/api/auth/login?returnUrl=%2Fcreator-dashboard.html');
  assert.equal(navigation.href('/advertiser-registration.html#account-recovery', corporate, app, true),
    app + '/advertiser-registration.html#account-recovery');
});

test('application inquiries and public privacy/support use their real corporate host', () => {
  for (const route of navigation.corporatePaths) {
    assert.equal(navigation.href(route, app, app, false), corporate + route);
  }
  assert.equal(navigation.href('/join-advertiser.html?service=starter&market=MANILA', app, app, false),
    corporate + '/join-advertiser.html?service=starter&market=MANILA');
});

test('in-page, external, unknown and application-local links are unchanged', () => {
  for (const value of ['#creators', '/', '/services.html', '/contact.html', '/operations',
    '/api/advertisers/me', '/creator-dashboard.html', 'mailto:team@example.invalid',
    'https://external.example/creator-login.html', '/source-media/index.html']) {
    assert.equal(navigation.href(value, app, app, false), value);
  }
  for (const value of ['/join-advertiser.html', '/services.html', '#ask-alpha']) {
    assert.equal(navigation.href(value, corporate, app, true), value);
  }
});

test('invalid application configuration falls back to the official application, not a credentialed URL', () => {
  for (const value of ['', 'http://insecure.example', 'https://user:password@site.example',
    'https://site.example/path', 'https://site.example?query=1', 'https://site.example#fragment']) {
    assert.equal(navigation.applicationOrigin(value), app);
  }
  assert.equal(navigation.applicationOrigin('https://application.example/'), 'https://application.example');
});

function render(url, configured, withIntake = false, release = null) {
  const current = new URL(url);
  const links = ['/api/auth/login?returnUrl=%2Fcreator-dashboard.html', '/join-advertiser.html?service=starter',
    '/services.html', '#content', '/creator-registration.html', '/creator-dashboard.html'].map(value => ({
      value, getAttribute() { return this.value; }, setAttribute(key, next) { if (key === 'href') this.value = next; }
    }));
  const notices = [];
  const intake = { hidden: false, before(value) { notices.push(value); } };
  const document = {
    querySelector(selector) {
      if (selector.startsWith('meta')) return configured ? { getAttribute: () => configured } : null;
      if (selector === 'form[data-endpoint]') return withIntake ? intake : null;
      return null;
    },
    querySelectorAll() { return links; },
    createElement(tag) { return { tag, children: [], append(child) { this.children.push(child); } }; }
  };
  const window = { document, location: current };
  if (release) {
    window.AbortSignal = AbortSignal;
    window.fetch = async (url, options) => {
      assert.equal(url, '/preview-status');
      assert.equal(options.credentials, 'omit');
      assert.ok(options.signal);
      return {ok:true,json:async()=>release};
    };
  }
  vm.runInNewContext(source, { window, URL });
  return { window, links, notices, intake };
}

test('real script rewrites static and dynamic links without fetching a session or changing controls', () => {
  const a = render(app + '/');
  assert.equal(a.links[0].value, '/api/auth/login?returnUrl=%2Fcreator-dashboard.html');
  assert.equal(a.links[1].value, corporate + '/join-advertiser.html?service=starter');
  assert.equal(a.window.alphaLaunchHref('/privacy-request.html'), corporate + '/privacy-request.html');
  const b = render(corporate + '/', app);
  assert.equal(b.links[0].value, app + '/api/auth/login?returnUrl=%2Fcreator-dashboard.html');
  assert.equal(b.links[1].value, '/join-advertiser.html?service=starter');
  assert.equal(b.links[3].value, '#content');
  assert.doesNotMatch(source, /api\/auth\/session|XMLHttpRequest|sendBeacon|localStorage|sessionStorage/);
});

test('advertiser-only release routes closed creator links to their concrete requirements', async () => {
  const a = render(app + '/', null, false, {advertiserRegistrationOpen:true,creatorRegistrationOpen:false});
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(a.links[0].value, '/workspace-access.html#creator');
  for (const link of a.links.slice(4)) assert.equal(link.value, '/workspace-access.html#creator');
  assert.equal(a.links[1].value, corporate + '/join-advertiser.html?service=starter');
  const b = render(app + '/', null, false, {advertiserRegistrationOpen:true,creatorRegistrationOpen:true});
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(b.links[4].value, '/creator-registration.html');
  assert.equal(b.links[5].value, '/creator-dashboard.html');
});

test('direct app inquiry explains the origin restriction and offers the real form without transferring entered data', () => {
  const a = render(app + '/join-creator.html?market=MANILA&email=private&service=planning#private', null, true);
  assert.equal(a.intake.hidden, true);
  assert.equal(a.notices.length, 1);
  const link = a.notices[0].children[0];
  assert.equal(link.href, corporate + '/join-creator.html?service=planning&market=MANILA');
  assert.equal(link.textContent, 'Open the public inquiry form');
  assert.equal(render(corporate + '/join-creator.html', app, true).intake.hidden, false);
});

test('home navigation is explicit and stale public preview claims are removed without enabling AI or payment', () => {
  const html = fs.readFileSync(path.join(__dirname, '../frontend/public/index.html'), 'utf8');
  for (const route of ['/advertiser-login.html', '/creator-login.html', '/advertiser-registration.html',
    '/creator-registration.html', '/services.html', '/contact.html', '/source-media.html',
    '/acquisition.html', '/workspace-access.html']) {
    assert.ok(html.includes(`href="${route}"`), route);
  }
  assert.doesNotMatch(html, /Skip to the Wedding Planner|Wedding Planner preview|Online now|href="#success"|href="#about"/);
  assert.match(html, /Guided information available · No live AI/);
  assert.match(html, /data-image-enabled="false"/);
  assert.match(html, /href="https:\/\/alphacreativecontent.com\/join-advertiser.html/);
  const planner = fs.readFileSync(path.join(__dirname, '../frontend/public/wedding-planner.js'), 'utf8');
  assert.match(planner, /window\.alphaLaunchHref\(href\)/);
});

test('public guides have concrete dependencies and no business requests or misleading private workspace links', () => {
  for (const file of ['source-media.html', 'acquisition.html', 'workspace-access.html']) {
    const html = fs.readFileSync(path.join(__dirname, '../frontend/public', file), 'utf8');
    assert.match(html, /launch-navigation\.js/);
    assert.match(html, /launch-status\.js/);
    assert.doesNotMatch(html, /<form\b|href="\/operations|href="\/source-media\/index.html|href="\/acquisition\/index.html/);
  }
  const workspace = fs.readFileSync(path.join(__dirname, '../frontend/public/workspace-access.html'), 'utf8');
  assert.match(workspace, /A public checkout is not available/);
  assert.match(workspace, /verified staff access/);
  assert.match(workspace, /assigned reviewer permissions/);
});

test('first-order dashboard routes customers to actual saved offers without blanket disabled claims', () => {
  const html = fs.readFileSync(path.join(__dirname, '../frontend/public/advertiser-dashboard.html'), 'utf8');
  const script = fs.readFileSync(path.join(__dirname, '../frontend/public/advertiser-dashboard.js'), 'utf8');
  assert.doesNotMatch(html, /\$149/);
  assert.match(html, /Request a customized proposal/);
  assert.match(html, /Existing accepted orders and payment or fulfillment records remain readable/);
  assert.doesNotMatch(html + script, /payments remain disabled|payments, quotes, billing and account edits remain disabled/);
});
