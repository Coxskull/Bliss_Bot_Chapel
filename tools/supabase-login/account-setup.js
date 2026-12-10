import { createClient } from '@supabase/supabase-js';
const status = document.getElementById('status');
const form = document.getElementById('password-setup');
const parameters = new URLSearchParams(location.hash.slice(1));
// Consume only invitation/recovery sessions; never retain link secrets in history.
const linkType = parameters.get('type');
let accessToken = parameters.get('access_token');
let refreshToken = parameters.get('refresh_token');
history.replaceState(null, '', '/account-setup.html');
let supabase;
let verifiedUserId;
// Each failure stage gets its own bounded, non-sensitive message. Nothing here logs or
// displays link secrets; the issuer check only compares the token's public `iss` origin.
const messages = {
  link: 'This setup link is incomplete, expired or already used. Ask your ALPHA administrator for a new invitation.',
  network: 'The sign-in service could not be reached. Check your connection and reload this page.',
  issuer: 'This link was issued by a different ALPHA sign-in system than this workspace uses. Ask your administrator to send the invitation from the workspace sign-in system.',
  session: 'This setup link is unavailable or expired. Ask your ALPHA administrator for a new invitation.'
};
class SetupStage extends Error {}
const fail = stage => { throw new SetupStage(stage); };
const show = stage => { status.textContent = messages[stage] ?? messages.session; };
const bounded = (promise, ms = 15000) => {
  let timer;
  return Promise.race([promise, new Promise((_, reject) => { timer = setTimeout(() => reject(new SetupStage('network')), ms); })])
    .finally(() => clearTimeout(timer));
};
const issuerOrigin = token => {
  try {
    const part = token.split('.')[1].replace(/-/g, '+').replace(/_/g, '/');
    const iss = JSON.parse(atob(part + '='.repeat((4 - part.length % 4) % 4))).iss;
    return typeof iss === 'string' ? new URL(iss).origin : null;
  } catch { return null; }
};
form.addEventListener('submit', async event => {
  event.preventDefault();
  const button = form.querySelector('button');
  button.disabled = true;
  try {
    if (!verifiedUserId || !supabase) throw new Error('No verified invitation.');
    if (form.password.value.length < 12 || form.password.value !== form.confirmation.value) {
      status.textContent = 'Use at least 12 characters and enter the same password twice.';
      return;
    }
    // Revalidate the identity immediately before changing its credential.
    const { data, error } = await supabase.auth.getUser();
    if (error || data?.user?.id !== verifiedUserId) throw new Error('Session changed.');
    const result = await supabase.auth.updateUser({ password: form.password.value });
    if (result.error) throw new Error('Password update refused.');
    form.hidden = true;
    status.textContent = 'Password saved. Continue to sign in with your email and password.';
    document.getElementById('continue').hidden = false;
  } catch {
    status.textContent = 'Password setup could not be completed. Try again or request a new invitation.';
  } finally {
    form.password.value = ''; form.confirmation.value = ''; button.disabled = false;
  }
});
(async () => {
  try {
    if (!['invite', 'recovery'].includes(linkType) || !accessToken || !refreshToken) fail('link');
    let response;
    try { response = await bounded(fetch('/api/auth/supabase-config', { cache: 'no-store' })); } catch { fail('network'); }
    if (!response.ok) {
      status.textContent = 'Account setup is not available yet. Your administrator must finish the deployment first.';
      return;
    }
    const config = await response.json();
    const expected = new URL(config.url).origin;
    const issuer = issuerOrigin(accessToken);
    if (issuer === null) fail('link');
    if (issuer !== expected) fail('issuer');
    supabase = createClient(config.url, config.publishableKey, { auth: { storage: sessionStorage, detectSessionInUrl: false } });
    const { error } = await bounded(supabase.auth.setSession({ access_token: accessToken, refresh_token: refreshToken }));
    if (error) fail(error.status === 0 || error.name === 'AuthRetryableFetchError' ? 'network' : 'session');
    const verified = await bounded(supabase.auth.getUser());
    if (verified.error || !verified.data?.user?.id || !verified.data.user.email) fail('session');
    verifiedUserId = verified.data.user.id;
    status.textContent = 'Choose a password for ' + verified.data.user.email + '.';
    form.hidden = false;
  } catch (failure) { show(failure instanceof SetupStage ? failure.message : 'session'); }
  finally { accessToken = ''; refreshToken = ''; parameters.delete('access_token'); parameters.delete('refresh_token'); }
})();
