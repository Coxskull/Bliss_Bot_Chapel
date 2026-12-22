// Shared shell for the authorized operator consoles (AGM-UI-360). Progressive enhancement only:
// it never changes existing IDs, controls or API calls, and it grants nothing. The server gate and
// controllers remain the authorization for every page and request.
//  - Console bar: the real session state and roles from /api/auth/session, operator sign-in, and a
//    working sign-out (same CSRF form POST as the dashboards).
//  - Console switcher: links between the operator consoles (each still enforced server-side).
//  - Section navigator: the panels currently shown on this console, kept in sync as panels unhide,
//    with the current panel highlighted while scrolling.
(function (root) {
  "use strict";
  const CONSOLES = [
    ["/commercial-desk.html", "Commercial Desk"],
    ["/staff-creative-preparation.html", "Campaign preparation & Commercial Desk"],
    ["/advertiser-operator-review.html", "Advertiser review"],
    ["/creator-operator-review.html", "Creator review"],
    ["/internal-academy-assessment.html", "Academy assessment"],
  ];
  const LANE = { "bliss.admin": "Administrator", "bliss.operator": "Operator", "bliss.reviewer": "Reviewer",
    "bliss.viewer": "Viewer", "bliss.advertiser": "Advertiser", "bliss.creator": "Creator" };

  // Pure helpers (unit-tested).
  function sessionLabel(session) {
    if (!session || typeof session.isAuthenticated !== "boolean") return { state: "unknown", text: "Session status unavailable" };
    if (session.authenticationEnabled === false) return { state: "disabled", text: "Sign-in is not enabled on this server" };
    if (!session.isAuthenticated) return { state: "anonymous", text: "Not signed in" };
    const roles = Array.isArray(session.roles) ? session.roles.map(r => LANE[r] || r) : [];
    return { state: "signed-in", text: "Signed in" + (roles.length ? " · " + roles.join(", ") : " · no console role"),
      staff: roles.some(r => ["Administrator", "Operator", "Reviewer"].includes(r)) };
  }
  function slug(text, used) {
    let base = String(text).toLowerCase().normalize("NFKD").replace(/[^a-z0-9]+/g, "-").replace(/^-|-$/g, "").slice(0, 48) || "section";
    let id = "console-" + base, n = 2;
    while (used.has(id)) id = "console-" + base + "-" + n++;
    used.add(id);
    return id;
  }
  function sectionTitle(section) {
    const heading = section.querySelector("h2, h3, summary");
    const label = section.getAttribute("aria-label");
    const text = (heading && heading.textContent || label || "").replace(/\s+/g, " ").trim();
    return text.length > 64 ? text.slice(0, 61) + "…" : text;
  }
  if (typeof module !== "undefined") module.exports = { sessionLabel, slug, sectionTitle, CONSOLES };
  if (!root || !root.document || !root.document.body || !root.document.body.classList.contains("bliss-console")) return;

  const doc = root.document;
  const main = doc.querySelector("main");
  if (!main) return;
  const here = root.location.pathname;
  const reduced = root.matchMedia && root.matchMedia("(prefers-reduced-motion: reduce)").matches;

  // Console bar.
  const bar = doc.createElement("div");
  bar.className = "op-bar"; bar.setAttribute("role", "region"); bar.setAttribute("aria-label", "Operator console");
  const status = doc.createElement("span"); status.className = "op-session"; status.setAttribute("role", "status");
  status.textContent = "Checking session…";
  const actions = doc.createElement("span"); actions.className = "op-actions";
  const switcher = doc.createElement("nav"); switcher.className = "op-switcher"; switcher.setAttribute("aria-label", "Operator consoles");
  for (const [path, label] of CONSOLES) {
    const a = doc.createElement("a"); a.href = path; a.textContent = label;
    if (path === here) a.setAttribute("aria-current", "page");
    switcher.appendChild(a);
  }
  bar.append(status, actions, switcher);
  main.parentNode.insertBefore(bar, main);

  function signIn() {
    const a = doc.createElement("a"); a.className = "op-button";
    a.href = "/api/auth/login?returnUrl=" + encodeURIComponent(here); a.textContent = "Operator sign-in";
    actions.replaceChildren(a);
  }
  function signOut(csrf) {
    const b = doc.createElement("button"); b.type = "button"; b.className = "op-button secondary"; b.textContent = "Sign out";
    b.addEventListener("click", () => {
      b.disabled = true; status.textContent = "Signing out securely…";
      const form = doc.createElement("form"); form.method = "POST"; form.action = "/api/auth/logout"; form.hidden = true;
      const token = doc.createElement("input"); token.type = "hidden"; token.name = "__RequestVerificationToken"; token.value = csrf;
      form.appendChild(token); doc.body.appendChild(form); form.submit();
    });
    actions.replaceChildren(b);
  }
  root.fetch("/api/auth/session", { credentials: "same-origin", cache: "no-store", headers: { Accept: "application/json" } })
    .then(r => r.ok ? r.json() : null)
    .then(session => {
      const label = sessionLabel(session);
      status.textContent = label.text; bar.dataset.session = label.state;
      if (label.state === "signed-in" && session.csrfToken) signOut(session.csrfToken);
      else if (label.state === "anonymous") signIn();
    })
    .catch(() => { status.textContent = sessionLabel(null).text; bar.dataset.session = "unknown"; });

  // Section navigator.
  const sections = [...main.querySelectorAll(":scope > section, :scope > details, :scope > section > section")]
    .filter(s => sectionTitle(s));
  if (sections.length < 2) return;
  const used = new Set([...doc.querySelectorAll("[id]")].map(e => e.id));
  const nav = doc.createElement("nav"); nav.className = "op-sections"; nav.setAttribute("aria-label", "Sections on this console");
  const toggle = doc.createElement("button"); toggle.type = "button"; toggle.className = "op-sections-toggle";
  toggle.setAttribute("aria-expanded", "false"); toggle.textContent = "Sections";
  const list = doc.createElement("ol");
  const entries = sections.map(section => {
    if (!section.id) section.id = slug(sectionTitle(section), used);
    const li = doc.createElement("li"); const a = doc.createElement("a");
    a.href = "#" + section.id; a.textContent = sectionTitle(section);
    a.addEventListener("click", event => {
      event.preventDefault();
      section.scrollIntoView({ behavior: reduced ? "auto" : "smooth", block: "start" });
      if (section.tagName === "DETAILS") section.open = true;
      root.history.replaceState(null, "", "#" + section.id);
      nav.classList.remove("open"); toggle.setAttribute("aria-expanded", "false");
    });
    li.appendChild(a); list.appendChild(li);
    return { section, li, a };
  });
  const empty = doc.createElement("p"); empty.className = "op-empty"; empty.textContent = "Panels appear here as they become available.";
  toggle.addEventListener("click", () => {
    const open = !nav.classList.contains("open");
    nav.classList.toggle("open", open); toggle.setAttribute("aria-expanded", String(open));
  });
  nav.append(toggle, list, empty);
  const layout = doc.createElement("div"); layout.className = "op-layout";
  main.parentNode.insertBefore(layout, main);
  layout.append(nav, main); // moving <main> keeps every id, listener and script reference intact

  function sync() {
    let shown = 0;
    for (const e of entries) {
      const visible = !e.section.hidden && !e.section.closest("[hidden]");
      e.li.hidden = !visible; if (visible) shown++;
    }
    empty.hidden = shown > 0;
    toggle.textContent = "Sections (" + shown + ")";
  }
  sync();
  new root.MutationObserver(sync).observe(main, { subtree: true, attributes: true, attributeFilter: ["hidden"] });
  if ("IntersectionObserver" in root) {
    const io = new root.IntersectionObserver(items => {
      for (const item of items) if (item.isIntersecting) {
        for (const e of entries) e.a.toggleAttribute("aria-current", e.section === item.target);
      }
    }, { rootMargin: "-20% 0px -70% 0px" });
    entries.forEach(e => io.observe(e.section));
  }
})(typeof window === "undefined" ? null : window);
