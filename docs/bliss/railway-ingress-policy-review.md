# Replacement ingress policy — review and activation approval required

PR #305's environment-wide trust is removed. PostgreSQL and other Railway services
are NOT trusted proxies. The retired Runtime:RailwayIngress:Enabled option refuses
startup rather than silently retaining broad trust.

One existing container/process runs two listeners using pinned Microsoft YARP 2.3.0:
- Public sanitizing proxy: 0.0.0.0:$PORT (8080 currently).
- Authenticated API: 127.0.0.1:8081 only. Never publish this port.
- API Forwarded Headers trusts exactly 127.0.0.1, with zero trusted networks,
  one hop and symmetric scheme/address headers.

The proxy removes incoming Forwarded, X-Real-IP, X-Forwarded-* and X-Original-*.
It sets the backend host from the approved canonical HTTPS origin, scheme=https
from the deployment's TLS contract, and X-Forwarded-For from the real socket peer.
The backend origin is fixed loopback, never caller-controlled. Unknown Host values
are rejected, except GET/HEAD /health/live for platform probes. Credentials, cookies,
request bodies and CSRF headers are passed through; authorization remains at the API.
Proxy request URL/header logging is suppressed to protect OIDC callback codes.

Public Railway HTTPS edge and internal private callers both enter the sanitizing
listener as untrusted clients. Neither can nominate a trusted proxy IP or user IP.
This does not cryptographically identify the Railway edge; the required TLS public
origin remains a provider guarantee. It removes reliance on an undocumented peer-IP
range or on trusting every private service. Local processes inside the same container
are trusted. No new Railway service, paid resource or separate orchestration is needed.

Tradeoff: the application sees the actual transport peer (often a shared Railway
edge), not an unprovable X-Real-IP. Existing IP rate limits may aggregate public users;
they remain enforced. Review rate-limit behavior before expanding beyond internal use.

Recommended configuration AFTER approval:
- Runtime__LoopbackIngress__Enabled=true
- Runtime__LoopbackIngress__PublicOrigin=https://bliss-bot-production-5eb8.up.railway.app
- Runtime__LoopbackIngress__PublicPort=8080 (must match PORT)
- Runtime__LoopbackIngress__BackendPort=8081
- Runtime__ForwardedForHeaderName=X-Forwarded-For (default)
- No Runtime__KnownProxies entries; no old Runtime__RailwayIngress activation
- Railway public domain still targets 8080; no TCP proxy or exposure of 8081

It stays disabled until approved. CI exercises real Kestrel/YARP listeners, forged
headers, incorrect hosts, unauthorized access, request-body/CSRF preservation and
nonloopback backend rejection. Hosted acceptance remains required after deployment.
Keep authentication, VerifyFull database TLS, backup/recovery declarations and
restricted-preview guards unchanged until their own acceptance requirements pass.

## Custom-domain alias (app.alphacreativecontent.com)

`Runtime:LoopbackIngress:AdditionalPublicHosts` is an optional array of at most three exact hostnames. At startup it refuses:
- wildcards, IP literals, `localhost`/`*.localhost`, ports, schemes and paths;
- uppercase, trailing dots and underscores;
- duplicates, including a duplicate of the deployment origin;
- any `*.up.railway.app` host.

The canonical origin is the explicit `Runtime:LoopbackIngress:PublicOrigin` setting. It must be an exact HTTPS DNS origin (no IP, `localhost`, port, path, query or credentials). When `RAILWAY_SERVICE_ID` is present it must also be the service's `*.up.railway.app` domain, so feeds and Gemini MCP keep the Railway host and custom domains can only be aliases.

`RAILWAY_PUBLIC_DOMAIN` is **not** a startup input. Railway reports "the public service or customer domain" there, so attaching a custom domain can change it without any deployment or variable edit. The former equality check therefore refused every new container after `app.alphacreativecontent.com` was attached (outage from 2026-12-10 05:17Z, deployment `b5e2c2b9`). Startup now prints only the value-free marker `LOOPBACK_INGRESS_PLATFORM_DOMAIN APPROVED|NOT_APPROVED|ABSENT`. Startup refusals use fixed category messages (origin, Railway service origin, alias list, listener/forwarding policy, ports) and never print values.

The gate accepts `{PublicOrigin host} ∪ aliases` on port null/443, compared case-insensitively. Everything else gets an empty 400, and the `/health/live` GET/HEAD exception is unchanged.

The backend Host is set to the configured value that matched, never to caller text. OIDC `redirect_uri` and the host-only `__Host-` cookies therefore stay on the requesting approved host. `X-Forwarded-Host` is still stripped and not trusted, and `KnownProxies` stays loopback-only.

Activation (owner-applied after separate merge and production approval; not done by an agent):
- Follow [the exact activation and rollback runbook](app-domain-activation-runbook.md). Add and read back both Supabase callbacks before applying the Railway alias variable; variable changes can trigger a deployment.
- `Runtime__LoopbackIngress__AdditionalPublicHosts__0=app.alphacreativecontent.com`
- Keep `Runtime__LoopbackIngress__PublicOrigin` on the Railway domain.
- Supabase OAuth client `0e7bd463-6778-4ac2-aa62-c8a2941b4451` (project `giujjtscdvtpyjpnceag`): add the redirect URLs `https://app.alphacreativecontent.com/signin-oidc` and `https://app.alphacreativecontent.com/signout-callback-oidc`. Keep the Railway callbacks for rollback. Change the Site URL only if the owner chooses. No secret changes.

Rollback (owner-authorized): remove only the alias variable. The app domain then returns 400 again; the Railway host keeps working. Preserve Railway callbacks. There is no data or schema change. **Redeploying `2729755b-2da3-4209-b247-4e6e012219b3` or any source before this fix is not a safe rollback while the custom domain is attached**: that code still compares `RAILWAY_PUBLIC_DOMAIN` and will refuse to start. Use it only after detaching the custom domain. Apex Vercel rollback `dpl_52YYBBiwwgJdiS2kzW7VDiKNvBvP` stays untouched.
