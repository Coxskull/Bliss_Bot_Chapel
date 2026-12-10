const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const source = fs.readFileSync(require('node:path').join(__dirname, '../frontend/public/launch-status.js'), 'utf8');
async function render(host, release, session, fail = false, configured = false, operational = false) {
  const status = { textContent: '' }, handlers = {}, calls = [];
  const refresh = { disabled: false, addEventListener(type, fn) { handlers[type] = fn; } };
  const fetch = async (path, options) => {
    calls.push({path, options});
    return {ok: !fail && !(operational && path === '/preview-status'),
      status: operational && path === '/preview-status' ? 404 : fail ? 503 : 200,
      json: async () => path === '/preview-status' ? release : session};
  };
  vm.runInNewContext(source, { fetch, AbortSignal, location: {hostname:host}, document: {
    getElementById: id => id === 'launch-status' ? status : refresh,
    querySelector: () => configured ? {} : null
  }});
  await new Promise(resolve => setImmediate(resolve));
  return { status, refresh, calls, handlers };
}
test('real release and anonymous session produce availability, never payment permission', async () => {
  const r = await render('app.alphacreativecontent.com', {advertiserRegistrationOpen:true, creatorRegistrationOpen:false},
    {authenticationEnabled:true, isAuthenticated:false});
  assert.match(r.status.textContent, /Advertiser registration is open/);
  assert.doesNotMatch(r.status.textContent, /Creator registration is open/);
  assert.match(r.status.textContent, /not signed in/);
  assert.match(r.status.textContent, /does not grant access/);
  assert.equal(r.calls.length, 2);
  for (const call of r.calls) {
    assert.equal(call.options.method, 'GET');
    assert.equal(call.options.cache, 'no-store');
    assert.ok(['/preview-status','/api/auth/session'].includes(call.path));
    assert.equal(call.options.credentials, call.path === '/api/auth/session' ? 'same-origin' : 'omit');
  }
  await r.handlers.click();
  assert.equal(r.calls.length, 4);
  assert.equal(r.refresh.disabled, false);
});
test('operational app without preview middleware still reports its real session without invented release flags', async () => {
  const r = await render('app.alphacreativecontent.com', null,
    {authenticationEnabled:true,isAuthenticated:true}, false, false, true);
  assert.match(r.status.textContent, /availability is not confirmed/);
  assert.match(r.status.textContent, /You are signed in/);
  assert.doesNotMatch(r.status.textContent, /status is unavailable/);
});
test('signed-in account is not represented as an approved workspace or an eligible checkout', async () => {
  const r = await render('app.alphacreativecontent.com', {advertiserRegistrationOpen:true,creatorRegistrationOpen:true},
    {authenticationEnabled:true,isAuthenticated:true,csrfToken:'must-not-display'});
  assert.match(r.status.textContent, /Creator registration is open/);
  assert.match(r.status.textContent, /You are signed in/);
  assert.doesNotMatch(r.status.textContent, /must-not-display|approved workspace|checkout is open/);
});
test('locked, disabled and malformed or failed reads do not invent availability', async () => {
  const locked = await render('app.alphacreativecontent.com', {}, {authenticationEnabled:false,isAuthenticated:false});
  assert.match(locked.status.textContent, /availability is not confirmed/);
  assert.match(locked.status.textContent, /sign-in is not enabled/);
  for (const [session, fail] of [[null,false],[{isAuthenticated:true},false],[{},true]]) {
    const r = await render('app.alphacreativecontent.com', {advertiserRegistrationOpen:true}, session, fail);
    assert.match(r.status.textContent, /status is unavailable/);
    assert.doesNotMatch(r.status.textContent, /registration is open/);
    assert.equal(r.refresh.disabled, false);
  }
});
test('corporate pages and configured previews never read application cookies', async () => {
  for (const [host, configured] of [['alphacreativecontent.com',false],['www.alphacreativecontent.com',false],['preview.example',true]]) {
    const r = await render(host, {}, {}, false, configured);
    assert.equal(r.calls.length, 0);
    assert.match(r.status.textContent, /No application session is read/);
  }
});
