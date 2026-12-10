(() => {
  "use strict";
  const status = document.getElementById("launch-status");
  const refresh = document.getElementById("launch-refresh");
  if (!status || !refresh) return;
  const configured = document.querySelector('meta[name="alpha-application-origin"]');
  const corporate = !!configured || ["alphacreativecontent.com", "www.alphacreativecontent.com"].includes(location.hostname);
  async function load() {
    if (refresh.disabled) return;
    if (corporate) {
      status.textContent = "Open the application website for live account status. No application session is read on the corporate website.";
      return;
    }
    refresh.disabled = true;
    status.textContent = "Checking the current account release and your session…";
    try {
      const read = async (path, credentials) => {
        const response = await fetch(path, { method: "GET", credentials, cache: "no-store",
          signal: AbortSignal.timeout(5000), headers: { Accept: "application/json" } });
        if (path === "/preview-status" && response.status === 404) return {};
        if (!response.ok) throw Error("Unavailable");
        return response.json();
      };
      const [release, session] = await Promise.all([
        read("/preview-status", "omit"), read("/api/auth/session", "same-origin")
      ]);
      if (!release || !session || typeof session.authenticationEnabled !== "boolean"
          || typeof session.isAuthenticated !== "boolean") throw Error("Unverified");
      const lanes = [];
      if (release.advertiserRegistrationOpen === true) lanes.push("Advertiser registration is open.");
      if (release.creatorRegistrationOpen === true) lanes.push("Creator registration is open.");
      const account = !session.authenticationEnabled ? "Account sign-in is not enabled."
        : session.isAuthenticated ? "You are signed in. Open your account dashboard for your own recorded application, drafts and eligible orders."
        : "You are not signed in. Use secure login to check your own account.";
      status.textContent = (lanes.join(" ") || "Account registration availability is not confirmed.") + " " + account
        + " Other workspace and payment eligibility must be checked by their protected services; this readback does not grant access.";
    } catch {
      status.textContent = "Current account status is unavailable. No registration, workspace or payment eligibility has been confirmed. Refresh or use secure login.";
    } finally {
      refresh.disabled = false;
    }
  }
  refresh.addEventListener("click", load);
  load();
})();
