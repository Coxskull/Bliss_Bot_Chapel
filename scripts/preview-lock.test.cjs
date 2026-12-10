const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');

const source = fs.readFileSync(path.join(__dirname, '../frontend/public/preview-lock.js'), 'utf8');

function element(attributes = {}) {
  return {
    attributes: { ...attributes },
    style: {},
    disabled: false,
    textContent: '',
    getAttribute(name) { return this.attributes[name] ?? null; },
    setAttribute(name, value) { this.attributes[name] = String(value); },
    removeAttribute(name) { delete this.attributes[name]; }
  };
}

async function run(json, ok = true, origin = 'https://preview.example') {
  const links = [
    element({ href: '#about' }), element({ href: '/' }),
    element({ href: '/source-media/index.html' }),
    element({ href: '/ai-workspace.html' }),
    element({ href: 'https://outside.example/action' }),
    element({ href: '/advertiser-login.html' }),
    element({ href: '/services.html' }),
    element({ href: '/api/auth/login?returnUrl=%2Fadvertiser-dashboard.html' }),
    element({ href: '/join-advertiser.html?service=starter' }),
    element({ href: '/creator-dashboard.html' }),
    element({ href: 'mailto:hello@example.test' })
  ];
  const menu = element();
  const controls = [element(), element(), element()];
  const online = element();
  const banners = [];
  const document = {
    body: { prepend(node) { banners.push(node); } },
    createElement() { return element(); },
    querySelector(sel) { return sel === '.planner-profile .online' ? online : null; },
    querySelectorAll(sel) {
      if (sel === 'a[href]') return links;
      if (sel.includes('.suggestions button')) return controls;
      if (sel === '.menu-button') return [menu];
      return [];
    }
  };
  const window = { location: { href: origin + '/', origin, hostname: new URL(origin).hostname } };
  const fetch = async () => ({ ok, json: async () => json });
  vm.runInNewContext(source, { fetch, document, window, URL });
  await new Promise(resolve => setImmediate(resolve));
  return { links, controls, menu, online, banners };
}

test('restricted mode banners and disables blocked links and business controls', async () => {
  const r = await run({ restrictedPreview: true, operational: false });
  assert.equal(r.banners.length, 1);
  assert.match(r.banners[0].textContent, /INTERFACE PREVIEW/);
  assert.equal(r.online.textContent, 'Guided information available · No live AI');
  assert.equal(r.links[0].getAttribute('href'), '#about');
  assert.equal(r.links[1].getAttribute('href'), '/');
  for (const link of r.links.slice(2, 10)) {
    assert.equal(link.getAttribute('href'), null);
    assert.equal(link.getAttribute('aria-disabled'), 'true');
  }
  assert.ok(r.controls.every(c => c.disabled));
  assert.equal(r.menu.disabled, false);
});

test('operational and unmarked hosts are not modified', async () => {
  for (const status of [
    { restrictedPreview: false, operational: true },
    { restrictedPreview: true, operational: true },
    { restrictedPreview: false, operational: false }
  ]) {
    const r = await run(status);
    assert.equal(r.banners.length, 0);
    assert.equal(r.links[2].getAttribute('href'), '/source-media/index.html');
    assert.equal(r.controls[0].disabled, false);
  }
});

test('failed status response leaves ordinary site unchanged', async () => {
  const r = await run(null, false);
  assert.equal(r.banners.length, 0);
  assert.equal(r.links[3].getAttribute('href'), '/ai-workspace.html');
});

const APP = 'https://app.alphacreativecontent.com';
const OPEN_ADVERTISER = ['/', '/index.html', '/advertiser-login.html', '/creator-login.html', '/login.html',
  '/advertiser-registration.html', '/advertiser-dashboard.html', '/services.html', '/contact.html'];

test('advertiser-only release: no banner, served pages and sign-in stay live, closed pages labelled honestly', async () => {
  const r = await run({ restrictedPreview: true, operational: false, advertiserRegistrationOpen: true,
    creatorRegistrationOpen: false, releaseMode: 'advertiser-registration-only', openPages: OPEN_ADVERTISER }, true, APP);
  assert.equal(r.banners.length, 0);
  assert.equal(r.online.textContent, 'Guided information available · No live AI');
  assert.equal(r.links[5].getAttribute('href'), '/advertiser-login.html');
  assert.equal(r.links[6].getAttribute('href'), '/services.html');
  assert.match(r.links[7].getAttribute('href'), /^\/api\/auth\/login\?/);
  assert.equal(r.links[8].getAttribute('href'), 'https://alphacreativecontent.com/join-advertiser.html?service=starter');
  assert.equal(r.links[4].getAttribute('href'), 'https://outside.example/action');
  assert.equal(r.links[10].getAttribute('href'), 'mailto:hello@example.test');
  for (const i of [2, 3, 9]) {
    assert.equal(r.links[i].getAttribute('href'), null);
    assert.equal(r.links[i].getAttribute('title'), 'Not available in this release');
  }
  assert.ok(r.controls.every(c => !c.disabled), 'released mode must not blanket-disable forms');
});

test('advertiser and creator release keeps creator pages live', async () => {
  const r = await run({ restrictedPreview: true, operational: false, advertiserRegistrationOpen: true,
    creatorRegistrationOpen: true, releaseMode: 'advertiser-and-creator-registration',
    openPages: [...OPEN_ADVERTISER, '/creator-dashboard.html', '/creator-registration.html', '/join-creator.html'] }, true, APP);
  assert.equal(r.banners.length, 0);
  assert.equal(r.links[9].getAttribute('href'), '/creator-dashboard.html');
  assert.equal(r.links[3].getAttribute('href'), null);
});

test('released status off the app host does not rewrite to the apex', async () => {
  const r = await run({ restrictedPreview: true, operational: false, advertiserRegistrationOpen: true,
    openPages: OPEN_ADVERTISER }, true, 'https://bliss-bot-production-5eb8.up.railway.app');
  assert.equal(r.links[8].getAttribute('href'), null);
});

test('a status without openPages falls back to the honest locked preview', async () => {
  const r = await run({ restrictedPreview: true, operational: false, advertiserRegistrationOpen: true }, true, APP);
  assert.equal(r.banners.length, 1);
  assert.equal(r.links[5].getAttribute('href'), null);
});
