const { test } = require('node:test');
const assert = require('node:assert/strict');
const vm = require('node:vm');
const fs = require('node:fs');
const path = require('node:path');
const source = fs.readFileSync(path.join(__dirname,'../tools/supabase-login/login.js'),'utf8')
  .replace(/^import .*;\n/, '');

const never=()=>new Promise(()=>{});
const fixtureUser={id:'00000000-0000-0000-0000-0000000000f1',email:'internal@example.invalid'};
const validDetails={authorization_id:'fixture',redirect_uri:'https://app.example/signin-oidc',
  client:{id:'client-fixture'},scope:'openid email profile'};
async function fixture({ pathname='/login.html', search='', available=true, signInError=null, throwOnSignIn=false,
  configFetch=null, signIn=null, getUser=null, details=null, approve=null }={}) {
  const handlers={}, redirects=[], calls=[], timers=new Map(), clicks={}, options=[];
  let timerId=0;
  const button={disabled:false}, consentButtons=[{disabled:false},{disabled:false}];
  const login={ hidden:true, email:{value:'internal@example.invalid'}, password:{value:'synthetic-password'},
    querySelector:()=>button, addEventListener:(name,fn)=>handlers[name]=fn };
  const elements={login,status:{textContent:''},consent:{hidden:true,querySelectorAll:()=>consentButtons},
    scope:{textContent:''},approve:{addEventListener:(n,fn)=>clicks.approve=fn},deny:{addEventListener:(n,fn)=>clicks.deny=fn}};
  const context={URL,URLSearchParams,AbortController,sessionStorage:{},
    setTimeout:(fn,ms)=>{timers.set(++timerId,{fn,ms});return timerId;},clearTimeout:id=>timers.delete(id),
    location:{pathname,search,origin:'https://app.example',assign:u=>redirects.push(u)},
    document:{getElementById:id=>elements[id]},
    fetch:configFetch||(async()=>({ok:available,json:async()=>({url:'https://provider.example',publishableKey:'sb_publishable_fixture',clientId:'client-fixture'})})),
    createClient:(url,key,opts)=>{calls.push('client');options.push(opts);return {auth:{
      signInWithPassword:async()=>{calls.push('password-login');if(throwOnSignIn) throw new Error('provider detail');
        return signIn?signIn():{error:signInError};},
      getUser:async()=>{calls.push('get-user');return getUser?getUser():{data:{user:null},error:null};},
      oauth:{getAuthorizationDetails:async()=>{calls.push('details');return details?details():{data:validDetails,error:null};},
        approveAuthorization:async()=>{calls.push('approve');return approve?approve():{data:{redirect_url:'https://app.example/signin-oidc?code=c&state=s'},error:null};},
        denyAuthorization:async()=>{calls.push('deny');return {data:{redirect_url:'https://app.example/signin-oidc?error=access_denied'},error:null};}}}};}};
  vm.runInNewContext(source,context);
  await settle();
  const fireTimers=async()=>{for(const [id,t] of [...timers]){timers.delete(id);t.fn();}await settle();};
  return {elements,handlers,redirects,calls,button,consentButtons,clicks,timers,options,fireTimers};
}
async function settle(){for(let i=0;i<20;i++) await new Promise(resolve=>setImmediate(resolve));}
test('standalone page shows credential form only after backend configuration succeeds',async()=>{
  const f=await fixture();assert.equal(f.elements.login.hidden,false);
  assert.equal(f.elements.consent.hidden,true);assert.deepEqual(f.redirects,[]);
});
test('unavailable backend does not expose an active credential form',async()=>{
  const f=await fixture({available:false});assert.equal(f.elements.login.hidden,true);
  assert.deepEqual(f.calls,[]);assert.match(f.elements.status.textContent,/not available/);
});
test('password login continues through backend OIDC instead of granting workspace access',async()=>{
  const f=await fixture({search:'?returnUrl=%2Fproduction.html'});
  await f.handlers.submit({preventDefault(){}});
  assert.deepEqual(f.redirects,['/api/auth/login?returnUrl=%2Fproduction.html']);
  assert.equal(f.elements.login.password.value,'');assert.equal(f.button.disabled,false);
});
test('return destination cannot be external or an arbitrary local endpoint',async()=>{
  for(const target of ['https://outside.example','//outside.example','/api/admin','/production.html?next=outside']){
    const f=await fixture({search:'?returnUrl='+encodeURIComponent(target)});
    await f.handlers.submit({preventDefault(){}});
    assert.deepEqual(f.redirects,['/api/auth/login?returnUrl=%2F']);
  }
});
test('failed and throwing password attempts clear credentials and never redirect',async()=>{
  for(const options of [{signInError:{message:'account does not exist'}},{throwOnSignIn:true}]){
    const f=await fixture(options);await f.handlers.submit({preventDefault(){}});
    assert.deepEqual(f.redirects,[]);assert.equal(f.elements.login.password.value,'');
    assert.equal(f.button.disabled,false);assert.doesNotMatch(f.elements.status.textContent,/account does not exist|provider detail/);
  }
});
test('OAuth consent still requires an authorization request outside standalone entry',async()=>{
  const f=await fixture({pathname:'/oauth-consent.html'});
  assert.equal(f.elements.login.hidden,true);assert.deepEqual(f.calls,[]);
  const valid=await fixture({pathname:'/oauth-consent.html',search:'?authorization_id=fixture'});
  assert.equal(valid.elements.login.hidden,false);assert.deepEqual(valid.redirects,[]);
});
test('login HTML uses password-manager fields and no credential GET action',()=>{
  const html=fs.readFileSync(path.join(__dirname,'../frontend/public/login.html'),'utf8');
  assert.match(html,/type="password" autocomplete="current-password" required/);
  assert.match(html,/type="email" autocomplete="username"/);
  assert.match(html,/<form id="login" hidden>/);assert.doesNotMatch(html,/<form[^>]*action=/);
});
const signedIn={getUser:()=>({data:{user:fixtureUser},error:null}),signIn:()=>({error:null})};
test('successful consent flow signs in, validates the request and returns only to the registered callback',async()=>{
  let user=null;
  const f=await fixture({pathname:'/oauth-consent.html',search:'?authorization_id=fixture',
    signIn:()=>{user=fixtureUser;return {error:null};},getUser:()=>({data:{user},error:null})});
  assert.equal(f.elements.login.hidden,false);
  await f.handlers.submit({preventDefault(){}});
  assert.deepEqual(f.calls,['client','get-user','password-login','get-user','details']);
  assert.equal(f.elements.consent.hidden,false);assert.equal(f.elements.login.hidden,true);
  assert.match(f.elements.status.textContent,/Review the request/);
  assert.equal(f.elements.scope.textContent,'Requested information: openid email profile');
  await f.clicks.approve();await settle();
  assert.deepEqual(f.redirects,['https://app.example/signin-oidc?code=c&state=s']);
  assert.equal(f.elements.status.textContent,'Returning to Bliss Bot…');
  assert.equal(f.timers.size,0,'no stage timers are left running');
});
test('every Supabase request is bounded by an abortable fetch timeout',async()=>{
  const f=await fixture({pathname:'/oauth-consent.html',search:'?authorization_id=fixture'});
  const timedFetch=f.options[0].global.fetch;assert.equal(typeof timedFetch,'function');
  assert.equal(f.options[0].auth.storage!==undefined,true);assert.equal(f.options[0].auth.detectSessionInUrl,false);
});
test('stalled stages surface a visible stage-specific error instead of a silent hang',async()=>{
  const cases=[
    {name:'password',opts:{signIn:never},progress:/Signing in/,message:/Sign-in is taking too long/},
    {name:'session',opts:{signIn:()=>({error:null}),getUser:(()=>{let n=0;return()=>n++?never():{data:{user:null},error:null};})()},progress:/Checking your session/,message:/session could not be confirmed in time/},
    {name:'details',opts:{...signedIn,details:never},progress:/Checking the Bliss Bot sign-in request/,message:/could not be checked in time/}];
  for(const c of cases){
    const f=await fixture({pathname:'/oauth-consent.html',search:'?authorization_id=fixture',...c.opts});
    if(!f.elements.login.hidden){
      const pending=f.handlers.submit({preventDefault(){}});await settle();
      assert.match(f.elements.status.textContent,c.progress,c.name+' progress');assert.equal(f.button.disabled,true);
      await f.fireTimers();await pending;
      assert.equal(f.button.disabled,false,c.name+' re-enables submit');
      assert.equal(f.elements.login.password.value,'',c.name+' clears password');
    } else {
      assert.match(f.elements.status.textContent,c.progress,c.name+' progress');await f.fireTimers();
    }
    assert.match(f.elements.status.textContent,c.message,c.name);
    assert.deepEqual(f.redirects,[]);assert.equal(f.timers.size,0,c.name+' leaves no timers');
  }
});
test('stalled configuration and authorization decision also time out visibly',async()=>{
  const f=await fixture({pathname:'/oauth-consent.html',search:'?authorization_id=fixture',configFetch:never});
  assert.match(f.elements.status.textContent,/Preparing secure sign in/);
  await f.fireTimers();assert.match(f.elements.status.textContent,/could not load in time/);assert.equal(f.elements.login.hidden,true);
  const g=await fixture({pathname:'/oauth-consent.html',search:'?authorization_id=fixture',...signedIn,approve:never});
  assert.equal(g.elements.consent.hidden,false);
  const pending=g.clicks.approve();await settle();
  assert.match(g.elements.status.textContent,/Completing authorization/);assert.equal(g.consentButtons[0].disabled,true);
  await g.fireTimers();await pending;
  assert.match(g.elements.status.textContent,/authorization decision timed out/);
  assert.equal(g.consentButtons[0].disabled,false);assert.deepEqual(g.redirects,[]);
});
test('sign-in without a confirmed session is reported instead of silently showing the form again',async()=>{
  const f=await fixture({pathname:'/oauth-consent.html',search:'?authorization_id=fixture',signIn:()=>({error:null})});
  await f.handlers.submit({preventDefault(){}});
  assert.match(f.elements.status.textContent,/Signed in, but the session could not be confirmed/);
  assert.equal(f.elements.consent.hidden,true);assert.deepEqual(f.redirects,[]);
});
test('refused credentials and unreachable service give distinct safe messages',async()=>{
  const refused=await fixture({pathname:'/oauth-consent.html',search:'?authorization_id=fixture',signIn:()=>({error:{status:400,message:'Invalid login credentials'}})});
  await refused.handlers.submit({preventDefault(){}});
  assert.match(refused.elements.status.textContent,/Check your email and password/);
  const offline=await fixture({pathname:'/oauth-consent.html',search:'?authorization_id=fixture',signIn:()=>({error:{status:0,name:'AuthRetryableFetchError',message:'aborted'}})});
  await offline.handlers.submit({preventDefault(){}});
  assert.match(offline.elements.status.textContent,/could not reach the account service/);
  for(const f of [refused,offline]) assert.doesNotMatch(f.elements.status.textContent,/Invalid login credentials|aborted/);
});
test('unapproved client or callback is still refused before consent is shown',async()=>{
  for(const bad of [{...validDetails,client:{id:'other'}},{...validDetails,redirect_uri:'https://outside.example/signin-oidc'},
      {...validDetails,redirect_uri:'https://app.example/other'}]){
    const f=await fixture({pathname:'/oauth-consent.html',search:'?authorization_id=fixture',...signedIn,details:()=>({data:bad,error:null})});
    assert.equal(f.elements.consent.hidden,true);assert.match(f.elements.status.textContent,/not approved/);assert.deepEqual(f.redirects,[]);
  }
  const g=await fixture({pathname:'/oauth-consent.html',search:'?authorization_id=fixture',...signedIn,
    approve:()=>({data:{redirect_url:'https://outside.example/signin-oidc?code=c'},error:null})});
  await g.clicks.approve();await settle();assert.deepEqual(g.redirects,[]);assert.match(g.elements.status.textContent,/Unexpected callback/);
});
test('request timeout aborts a stalled provider request',async()=>{
  let aborted=false, first=true;
  const configFetch=(url,init)=>{
    if(first){first=false;return Promise.resolve({ok:true,json:async()=>({url:'https://provider.example',publishableKey:'sb_publishable_fixture',clientId:'client-fixture'})});}
    return new Promise((_,reject)=>init.signal.addEventListener('abort',()=>{aborted=true;reject(new Error('aborted'));}));
  };
  const f=await fixture({pathname:'/oauth-consent.html',search:'?authorization_id=fixture',configFetch});
  const request=f.options[0].global.fetch('https://provider.example/auth/v1/token',{method:'POST'});
  const outcome=request.then(()=>'resolved',()=>'rejected');
  for(const [id,t] of [...f.timers]) if(t.ms===20000){f.timers.delete(id);t.fn();}
  assert.equal(await outcome,'rejected');assert.equal(aborted,true);
});
