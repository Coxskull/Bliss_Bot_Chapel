(function (root) {
  const corporateOrigin = "https://alphacreativecontent.com";
  const officialApplicationOrigin = "https://app.alphacreativecontent.com";
  const corporatePaths = new Set([
    "/join-advertiser.html", "/join-creator.html", "/privacy-request.html",
    "/support.html", "/alpha-privacy.html", "/alpha-terms.html",
    "/advertising-medellin.html", "/advertising-bucharest.html",
    "/real-estate-showcase.html"
  ]);
  const applicationPaths = new Set([
    "/source-media.html", "/acquisition.html", "/workspace-access.html",
    "/login.html", "/oauth-consent.html", "/account-setup.html",
    "/advertiser-login.html", "/creator-login.html",
    "/advertiser-registration.html", "/creator-registration.html",
    "/advertiser-dashboard.html", "/creator-dashboard.html",
    "/advertiser-operator-review.html", "/creator-operator-review.html",
    "/staff-creative-preparation.html", "/internal-academy-assessment.html",
    "/commercial-desk.html",
    "/api/auth/login", "/api/public/advertising-real-estate/catalog"
  ]);
  function applicationOrigin(value) {
    try {
      const url = new URL(value);
      if (url.protocol === "https:" && !url.username && !url.password
          && url.pathname === "/" && !url.search && !url.hash) return url.origin;
    } catch {}
    return officialApplicationOrigin;
  }
  function href(value, currentOrigin, appOrigin, corporatePage) {
    if (!value || value.startsWith("#")) return value;
    let url;
    try { url = new URL(value, currentOrigin); } catch { return value; }
    if (![currentOrigin, corporateOrigin, appOrigin].includes(url.origin)) return value;
    const suffix = url.pathname + url.search + url.hash;
    if (corporatePage && applicationPaths.has(url.pathname)) return appOrigin + suffix;
    if (!corporatePage && corporatePaths.has(url.pathname)) return corporateOrigin + suffix;
    return value;
  }
  if (typeof module !== "undefined") module.exports = { href, applicationOrigin, corporatePaths, applicationPaths };
  if (!root?.document) return;
  const configured = root.document.querySelector('meta[name="alpha-application-origin"]')?.getAttribute("content");
  const corporatePage = !!configured || ["alphacreativecontent.com", "www.alphacreativecontent.com"].includes(root.location.hostname);
  const appOrigin = corporatePage ? applicationOrigin(configured) : root.location.origin;
  root.alphaLaunchHref = value => href(value, root.location.origin, appOrigin, corporatePage);
  root.document.querySelectorAll("a[href]").forEach(link => {
    const value = link.getAttribute("href");
    const target = root.alphaLaunchHref(value);
    if (target !== value) link.setAttribute("href", target);
  });
  function applyAvailability(status) {
    if (status?.advertiserRegistrationOpen !== true || status.creatorRegistrationOpen !== false) return;
    const creatorPaths = new Set(["/creator-registration.html", "/creator-dashboard.html",
      "/creator-operator-review.html", "/creator-account-privacy.html", "/creator-account-terms.html"]);
    root.document.querySelectorAll("a[href]").forEach(link => {
      let target;
      try { target = new URL(link.getAttribute("href"), root.location.origin); } catch { return; }
      const returnPath = target.pathname === "/api/auth/login" ? target.searchParams.get("returnUrl")?.split("?")[0] : null;
      if (target.origin !== appOrigin || !creatorPaths.has(target.pathname) && !creatorPaths.has(returnPath)) return;
      link.setAttribute("href", "/workspace-access.html#creator");
      link.textContent += " (creator release required)";
      link.setAttribute("title", "Creator registration and dashboard require the separate creator release.");
    });
  }
  if (!corporatePage && typeof root.fetch === "function") {
    root.fetch("/preview-status", { credentials: "omit", cache: "no-store",
      signal: root.AbortSignal.timeout(5000) })
      .then(response => response.ok ? response.json() : null).then(applyAvailability).catch(() => {});
  }
  // Public intake rejects app-origin submissions; offer its real published form instead.
  const intake = !corporatePage && root.document.querySelector("form[data-endpoint]");
  if (intake) {
    const notice = root.document.createElement("p");
    notice.textContent = "Public inquiries are accepted on our corporate website, separately from application accounts. ";
    const link = root.document.createElement("a");
    const destination = new URL(root.location.pathname, corporateOrigin);
    const current = new URL(root.location.href);
    for (const key of ["service", "market"]) {
      const value = current.searchParams.get(key);
      if (value && /^[A-Za-z_]{1,40}$/.test(value)) destination.searchParams.set(key, value);
    }
    link.href = destination.href;
    link.textContent = "Open the public inquiry form";
    notice.append(link);
    intake.before(notice);
    intake.hidden = true;
  }
})(typeof window === "undefined" ? null : window);
