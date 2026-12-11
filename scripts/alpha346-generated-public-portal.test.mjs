import test from 'node:test';
import assert from 'node:assert/strict';
import {readFile, access} from 'node:fs/promises';

const generated = file => new URL('../.vercel-portal/' + file, import.meta.url);
const load = file => readFile(generated(file), 'utf8');

test('offline Vercel portal build contains the existing consented advertiser inquiry', async () => {
  const advertiser = await load('join-advertiser.html');
  const privacy = await load('alpha-privacy.html');
  const terms = await load('alpha-terms.html');
  assert.match(advertiser, /data-kind="advertiser"/);
  assert.match(advertiser, /processing_acknowledged/);
  assert.match(advertiser, /marketing_opt_in/);
  assert.match(advertiser, /alpha-public-intake/);
  assert.match(advertiser, /href="\/alpha-privacy.html"/);
  assert.match(advertiser, /does not purchase ads/);
  assert.ok(privacy.length > 100);
  assert.ok(terms.length > 100);
});

test('effective advertiser account notices are public and match app+browser receipt versions without signup', async () => {
  const privacy = await load('advertiser-account-privacy.html');
  const terms = await load('advertiser-account-terms.html');
  const registrationJs = await readFile(new URL('../frontend/public/advertiser-registration.js', import.meta.url), 'utf8');
  const registrationHtml = await readFile(new URL('../frontend/public/advertiser-registration.html', import.meta.url), 'utf8');
  const registrationApi = await readFile(new URL('../Bliss.Api/Controllers/AdvertiserRegistrationController.cs', import.meta.url), 'utf8');
  const privacyVersion = 'advertiser-privacy-2026-11-20-v2';
  const termsVersion = 'advertiser-terms-2026-11-20-v2';
  for (const [content, version] of [
    [privacy, privacyVersion], [terms, termsVersion],
    [registrationJs, privacyVersion], [registrationJs, termsVersion],
    [registrationHtml, privacyVersion], [registrationHtml, termsVersion],
    [registrationApi, privacyVersion], [registrationApi, termsVersion]
  ]) assert.ok(content.includes(version), 'mismatched disclosed/accepted consent version ' + version);
  assert.match(privacy, /Effective November 20, 2026/);
  assert.match(terms, /Effective November 20, 2026/);
  assert.match(privacy, /mailto:alpha7auto@gmail.com/);
  assert.match(privacy, /do not claim to have an automated account-deletion schedule/);
  assert.match(terms, /There is no charge simply to submit/);
  assert.doesNotMatch(privacy + terms, /LEGAL REVIEW DRAFT|Not yet approved for live registration|pending owner approval/i);
  // Publishing policies does not create a route to collect customer passwords
  // or publish protected account registration / privacy forms on Vercel.
  await assert.rejects(access(generated('advertiser-registration.html')), { code: 'ENOENT' });
  await assert.rejects(access(generated('advertiser-account-rights.html')), { code: 'ENOENT' });
});

test('generated services explain exactly five planning-only outputs and no checkout', async () => {
  const services = await load('services.html');
  const start = services.indexOf('<h2>Campaign Planning &amp; Coordination');
  const end = services.indexOf('<h2>How a commercial engagement', start);
  assert.ok(start >= 0 && end > start);
  const offer = services.slice(start, end);
  assert.equal((offer.match(/<li>/g) || []).length, 5);
  assert.ok(offer.includes('href="/join-advertiser.html?service=planning"'));
  assert.match(offer, /creates no order or payment obligation/);
  assert.match(services, /No online checkout is enabled/);
});

test('generated contact provides the selected inquiry mailbox without claiming paid support', async () => {
  const contact = await load('contact.html');
  assert.match(contact, /mailto:dejesuserwin1@gmail.com/);
  assert.match(contact, /mailto:alphaglobalmedia\.official@gmail\.com/);
  assert.match(contact, /paid-customer support service and response time are not yet verified/);
  assert.match(contact, /not currently available/);
  assert.match(contact, /href="\/privacy-request.html"/);
});

test('public advertiser login keeps an actionable application-host availability entry before verified registration release', async () => {
  const login = await load('advertiser-login.html');
  if (process.env.ALPHA_ADVERTISER_REGISTRATION_PUBLIC_ENABLED === 'true')
    assert.match(login, /Register advertiser account/);
  else assert.match(login, /Check advertiser registration availability/);
  assert.doesNotMatch(login, /<span[^>]*aria-disabled="true"/);
  assert.ok(!login.includes('href="/advertiser-registration.html"'));
  assert.match(login, /href="https:\/\/[^\/@?#"\s]+\/api\/auth\/login\?returnUrl=%2Fadvertiser-registration\.html"/); // Only the exact issuer-backed app route, never same-origin Vercel or userinfo.
  assert.ok(!login.includes('href="/api/auth/login?returnUrl='), 'Vercel must not receive sign-in credentials');
});

test('registration build switch covers every generated corporate entry', async () => {
  for (const file of ['index.html', 'source-media.html', 'acquisition.html', 'workspace-access.html', 'creator-account.html']) {
    const html = await load(file);
    if (process.env.ALPHA_ADVERTISER_REGISTRATION_PUBLIC_ENABLED !== 'true')
      assert.doesNotMatch(html, /href="[^"]*\/advertiser-registration\.html(?:[#?][^"]*)?"/, file);
    else if (file !== 'index.html' || html.includes('Advertiser registration'))
      assert.match(html, /href="https:\/\/[^"]+\/(?:advertiser|creator)-registration\.html/, file);
  }
});

test('generated portal does not publish internal proposal tools or restricted operator routes', async () => {
  const index = await load('index.html');
  assert.ok(index.length > 100);
  for (const privatePath of ['alpha346-proposal-desk.html', 'tools/commercial/alpha346-proposal-desk.html', 'internal/admin/index.html', 'creator-dashboard.html']) {
    await assert.rejects(access(generated(privatePath)), { code: 'ENOENT' });
  }
});


test('consolidated advertiser page agrees with the five planning outputs, not the conflicting four-output package', async () => {
  const advertiser = await load('join-advertiser.html');
  const services = await load('services.html');
  for (const item of ['discovery brief', 'creator/channel suitability', 'creative direction', 'coordination schedule', 'final planning summary']) {
    assert.ok(advertiser.includes(item), 'advertiser explanation missing ' + item);
  }
  assert.match(advertiser, /revision count, price, currency and delivery dates require separate written approval/);
  assert.doesNotMatch(advertiser, /up to three content formats|one in-scope revision/);
  assert.match(services, /five proposed deliverables/);
});

test('consolidated homepage directly exposes consented public forms with accessible actions', async () => {
  const homepage = await load('index.html');
  const css = await load('global-media.css');
  assert.match(homepage, /class="hero-actions" role="group"/);
  assert.match(homepage, /href="\/join-advertiser.html"/);
  assert.match(homepage, /href="\/join-creator.html"/);
  assert.match(homepage, /href="#ask-alpha"/);
  assert.match(css, /\.hero-actions a:focus-visible/);
  assert.match(css, /min-height:\s*48px/);
  assert.doesNotMatch(homepage, /payment checkout is now available|book your creator now/i);
});


test('generated customized-proposal inquiry remains non-transactional',async()=>{
 const services=await load('services.html');
 assert.match(services,/data-pricing-policy="country-native-custom"/);
 assert.doesNotMatch(services,/\$149|149 USD|service=starter/);
 assert.ok(services.includes('href="/join-advertiser.html?service=custom"'));
 assert.match(services,/free inquiry, not a purchase or a request for payment/);
 assert.doesNotMatch(services,/buy\.stripe\.com/);
});

test('localized acquisition pages remain nontransactional and route to existing consented intake',async()=>{
 const advertiser=await load('join-advertiser.html'),js=await load('alpha-intake.js');
 for(const [file,language,market,currency] of [['advertising-medellin.html','es','MEDELLIN','COP'],['advertising-bucharest.html','ro','BUCHAREST','RON']]){
  const page=await load(file);
  assert.ok(page.includes('<html lang="'+language+'">'));
  assert.ok(page.includes(currency)&&!page.includes('149 USD'));
  assert.ok(page.includes('href="/join-advertiser.html?service=custom&amp;market='+market+'"'));
  assert.ok(page.includes('href="/alpha-privacy.html"'));
  assert.doesNotMatch(page,/<form\b|<script\b|buy\.stripe\.com|<input\b/i);
  assert.ok(advertiser.includes('href="/'+file+'"'));
 }
 assert.match(js,/Object\.hasOwn\(defaults,market\)/);
 assert.match(advertiser,/name="contact_consent" required/);
});

test('customized service details and local budget validation align with acquisition pages',async()=>{
 const services=await load('services.html'),js=await load('alpha-intake.js');
 for(const item of ["country, preferred currency, customer budget, objectives","market evidence","no universal price, minimum or fixed tier","not an invented price or automatic currency conversion"])assert.ok(services.includes(item),item);
 for(const path of ["advertising-medellin.html","advertising-bucharest.html"])assert.ok(services.includes('href="/'+path+'"'));
 const {INTAKE_MARKET_CURRENCIES}=await import('../supabase/functions/alpha-public-intake/marketplace-intake.mjs');
 const {runInNewContext}=await import('node:vm');
 const match=js.match(/const inquiryCurrencies=Object\.freeze\((\{[^}]+\})\);/);
 assert.ok(match);
 assert.deepEqual(JSON.parse(JSON.stringify(runInNewContext('('+match[1]+')'))),INTAKE_MARKET_CURRENCIES);
 assert.match(js,/draft\.budget_currency !== expectedCurrency/);
 assert.match(js,/No conversion is performed/);
 assert.match(js,/expectedCurrency==="IDR" \?/);
});
