import { createClient } from '@supabase/supabase-js';
const status = document.getElementById('status');
const login = document.getElementById('login');
const consent = document.getElementById('consent');
const authorizationId = new URLSearchParams(location.search).get('authorization_id');
const standalone = location.pathname === '/login.html';
const requestedReturn = new URLSearchParams(location.search).get('returnUrl');
const allowedReturnPaths = new Set(['/', '/production.html', '/brand-intake.html',
  '/ai-workspace.html', '/campaign-handoff.html', '/campaign-measurement.html']);
const returnPath = allowedReturnPaths.has(requestedReturn) ? requestedReturn : '/';
// Every network request and every sign-in stage is bounded so the page can never
// wait silently forever; each stage reports its own safe progress and failure text.
const REQUEST_TIMEOUT_MS = 20000;
const STAGE_TIMEOUT_MS = 25000;
let supabase, config;
class StageError extends Error {}
function fail(message) { status.textContent = message; }
function timedFetch(input, init = {}) {
  const controller = new AbortController();
  const upstream = init.signal;
  if (upstream) {
    if (upstream.aborted) controller.abort();
    else upstream.addEventListener('abort', () => controller.abort(), { once: true });
  }
  const timer = setTimeout(() => controller.abort(), REQUEST_TIMEOUT_MS);
  return fetch(input, { ...init, signal: controller.signal }).finally(() => clearTimeout(timer));
}
async function stage(progress, timeoutMessage, work) {
  status.textContent = progress;
  let timer;
  const timeout = new Promise((_, reject) => {
    timer = setTimeout(() => reject(new StageError(timeoutMessage)), STAGE_TIMEOUT_MS);
  });
  try { return await Promise.race([Promise.resolve().then(work), timeout]); }
  finally { clearTimeout(timer); }
}
function redirect(target) {
  const url = new URL(target);
  // Only the one registered callback is allowed, including error redirects.
  if (url.origin !== location.origin || url.pathname !== '/signin-oidc') throw new StageError('Unexpected callback. Start again from Bliss Bot.');
  status.textContent = 'Returning to Bliss Bot…';
  location.assign(url.href);
}
function showLogin(message) { consent.hidden = true; login.hidden = false; status.textContent = message; }
async function showConsent({ afterSignIn = false } = {}) {
  // Supabase password login alone never grants a Bliss session. The existing
  // code+PKCE callback must still verify the tokens, subject approval and roles.
  if (standalone && !authorizationId) {
    status.textContent = 'Continuing to Bliss Bot…';
    location.assign('/api/auth/login?returnUrl=' + encodeURIComponent(returnPath));
    return;
  }
  const { data: userData, error } = await stage('Checking your session…',
    'Your session could not be confirmed in time. Check your connection and try again.',
    () => supabase.auth.getUser());
  if (error || !userData?.user) {
    if (afterSignIn) throw new StageError('Signed in, but the session could not be confirmed. Try again or start again from Bliss Bot.');
    showLogin('Enter the email and password for your approved ALPHA account.');
    return;
  }
  const { data, error: detailError } = await stage('Checking the Bliss Bot sign-in request…',
    'The sign-in request could not be checked in time. Start again from Bliss Bot.',
    () => supabase.auth.oauth.getAuthorizationDetails(authorizationId));
  if (detailError || !data) throw new StageError('Unable to validate this sign-in request. Start again from Bliss Bot.');
  if (!('authorization_id' in data)) { redirect(data.redirect_url); return; }
  if (data.client?.id !== config.clientId || new URL(data.redirect_uri).origin !== location.origin
      || new URL(data.redirect_uri).pathname !== '/signin-oidc') throw new StageError('This application is not approved.');
  login.hidden = true; consent.hidden = false;
  document.getElementById('scope').textContent = 'Requested information: ' + data.scope;
  status.textContent = 'Signed in. Review the request below.';
}
login.addEventListener('submit', async event => {
  event.preventDefault(); const button = login.querySelector('button'); button.disabled = true;
  try {
    const { error } = await stage('Signing in…',
      'Sign-in is taking too long. Check your connection and try again.',
      () => supabase.auth.signInWithPassword({ email: login.email.value, password: login.password.value }));
    login.password.value = '';
    // Only a provider 4xx answer means the credentials were refused; aborted or
    // unreachable requests are reported as connection problems, never echoed.
    if (error) throw new StageError(error.status >= 400 && error.status < 500
      ? 'Sign-in failed. Check your email and password, then try again.'
      : 'Sign-in could not reach the account service. Check your connection and try again.');
    await showConsent({ afterSignIn: true });
  } catch (error) {
    fail(error instanceof StageError ? error.message : 'Sign-in could not be completed. Check your connection and try again.');
  } finally { login.password.value = ''; button.disabled = false; }
});
for (const action of ['approve', 'deny']) document.getElementById(action).addEventListener('click', async () => {
  const buttons = consent.querySelectorAll('button'); buttons.forEach(button => button.disabled = true);
  try {
    const { data, error } = await stage(action === 'approve' ? 'Completing authorization…' : 'Cancelling…',
      'The authorization decision timed out. Try again or start again from Bliss Bot.',
      () => action === 'approve'
        ? supabase.auth.oauth.approveAuthorization(authorizationId) : supabase.auth.oauth.denyAuthorization(authorizationId));
    if (error || !data?.redirect_url) throw new StageError('The authorization decision could not be completed.');
    redirect(data.redirect_url);
  } catch (error) {
    fail(error instanceof StageError ? error.message : 'The authorization decision could not be completed.');
    buttons.forEach(button => button.disabled = false);
  }
});
(async () => {
  try {
    if (!authorizationId && !standalone) throw new StageError('Start sign in from Bliss Bot to continue.');
    config = await stage('Preparing secure sign in…',
      'Secure sign in could not load in time. Refresh this page or start again from Bliss Bot.',
      async () => {
        const response = await timedFetch('/api/auth/supabase-config', { cache: 'no-store' });
        if (!response.ok) throw new StageError('Test sign in is not available yet.');
        return response.json();
      });
    // Short-lived Supabase UI session stays in this tab. Bliss session cookies
    // are issued only by the backend after token verification and test-user checks.
    supabase = createClient(config.url, config.publishableKey, {
      auth: { storage: sessionStorage, detectSessionInUrl: false },
      global: { fetch: timedFetch }
    });
    if (standalone && !authorizationId) showLogin('Enter the email and password for your approved ALPHA account.');
    else await showConsent();
  } catch (error) {
    fail(error instanceof StageError ? error.message : 'Secure sign in could not load. Refresh this page or start again from Bliss Bot.');
  }
})();
