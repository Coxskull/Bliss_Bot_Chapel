// Visitor-facing indicator only. The server gate (PublicAdvertiserRegistrationGate or
// RestrictedPreviewGate) remains the authorization control for every API and protected page.
//
// Three states, from /preview-status:
//   operational            -> nothing to do.
//   released (registration) -> no blanket banner; links to pages the gate serves stay live, public
//                              forms that only the corporate site serves point there, and only links to
//                              pages that are genuinely closed in this release are labelled as such.
//   locked preview          -> the honest blanket banner and link/control lock (unchanged fallback).
(function () {
  const APEX = 'https://alphacreativecontent.com';
  // Public corporate pages served by the apex site, not by the application host.
  const APEX_PAGES = new Set(['/join-advertiser.html', '/join-creator.html', '/support.html', '/privacy-request.html',
    '/global-media.html', '/advertising-bucharest.html', '/advertising-medellin.html', '/creator-account.html']);
  const OFFICIAL_HOSTS = new Set(['alphacreativecontent.com', 'www.alphacreativecontent.com', 'app.alphacreativecontent.com']);

  function label(anchor, title) {
    anchor.removeAttribute('href');
    anchor.setAttribute('aria-disabled', 'true');
    anchor.setAttribute('tabindex', '-1');
    anchor.setAttribute('title', title);
    anchor.style.opacity = '0.55';
    anchor.style.cursor = 'not-allowed';
  }
  function resolve(href) {
    try { return new URL(href, window.location.href); } catch { return null; }
  }

  function applyReleased(status) {
    const open = new Set(status.openPages.map(path => String(path).toLowerCase()));
    const onAppHost = window.location.hostname === 'app.alphacreativecontent.com';
    document.querySelectorAll('a[href]').forEach(anchor => {
      const href = anchor.getAttribute('href');
      if (!href || href.startsWith('#') || /^(mailto|tel):/i.test(href)) return;
      const target = resolve(href);
      if (!target) return;
      if (target.origin !== window.location.origin) return; // corporate or external site: leave as authored
      const path = target.pathname.toLowerCase();
      if (open.has(path) || path === '/api/auth/login') return; // served now, or the sign-in flow
      if (APEX_PAGES.has(path) && onAppHost) { anchor.setAttribute('href', APEX + target.pathname + target.search + target.hash); return; }
      label(anchor, 'Not available in this release');
    });
    document.documentElement.dataset.blissRelease = status.releaseMode || 'registration';
  }

  function applyLocked() {
    const banner = document.createElement('aside');
    banner.setAttribute('role', 'status');
    banner.textContent = 'INTERFACE PREVIEW · Ask Alpha provides general guided information. Login, data, payments and commercial actions remain unavailable.';
    banner.style.cssText = 'position:sticky;top:0;z-index:99999;padding:14px 20px;background:#37204f;color:#fff;text-align:center;font:600 14px/1.5 system-ui;';
    document.body.prepend(banner);
    // Preserve in-page navigation and the public landing page, but avoid
    // sending visitors to protected HTML that intentionally responds 503.
    const publicPaths = new Set(['/', '/index.html']);
    document.querySelectorAll('a[href]').forEach(anchor => {
      const href = anchor.getAttribute('href');
      if (!href || href.startsWith('#')) return;
      const target = resolve(href);
      if (target && target.origin === window.location.origin && publicPaths.has(target.pathname)) return;
      label(anchor, 'Unavailable in interface preview');
    });
    // Leave the mobile navigation toggle functional; lock business actions.
    document.querySelectorAll('.suggestions button:not([data-ask-alpha-prompt]), form button, form input, form textarea, form select').forEach(control => {
      control.disabled = true;
      control.setAttribute('aria-disabled', 'true');
    });
  }

  fetch('/preview-status', { cache: 'no-store' }).then(async response => {
    if (!response.ok) return;
    const status = await response.json();
    if (status.restrictedPreview !== true || status.operational !== false) return;
    // Do not imply that an operator is online when only guided information is available.
    const onlineLabel = document.querySelector('.planner-profile .online');
    if (onlineLabel) onlineLabel.textContent = 'Guided information available · No live AI';
    if (status.advertiserRegistrationOpen === true && Array.isArray(status.openPages)) applyReleased(status);
    else applyLocked();
  }).catch(() => {});

  if (typeof module !== 'undefined') module.exports = { APEX_PAGES, OFFICIAL_HOSTS };
})();
