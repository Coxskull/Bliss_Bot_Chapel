(function (root) {
  if (!root?.document) return;
  const doc = root.document;
  const panel = doc.querySelector("#public-placement-catalog");
  if (!panel) return;
  const status = doc.querySelector("#catalog-status");
  const list = doc.querySelector("#catalog-products");
  const search = doc.querySelector("#catalog-search");
  const tier = doc.querySelector("#catalog-tier");
  const sort = doc.querySelector("#catalog-sort");
  const refresh = doc.querySelector("#catalog-refresh");
  const observed = doc.querySelector("#catalog-observed");
  const controls = [search, tier, sort, refresh];
  const tiers = { PREMIUM: "Premium", ENTRY: "Entry", EXCLUSIVE: "Exclusive" };
  let catalog = null;
  let generation = 0;
  let pending = null;

  function element(tag, text, className) {
    const node = doc.createElement(tag);
    if (text !== undefined) node.textContent = text;
    if (className) node.className = className;
    return node;
  }
  function geometryPreview(product) {
    const svg = doc.createElementNS("http://www.w3.org/2000/svg", "svg");
    svg.setAttribute("viewBox", `0 0 ${product.canvasWidth} ${product.canvasHeight}`);
    svg.setAttribute("role", "img");
    svg.setAttribute("aria-label", `${product.productId}: exact ${product.canvasWidth} by ${product.canvasHeight} catalog layout`);
    svg.setAttribute("class", "agm-catalog-preview");
    for (const slot of product.slots) {
      const rectangle = doc.createElementNS("http://www.w3.org/2000/svg", "rect");
      for (const name of ["x", "y", "width", "height"]) rectangle.setAttribute(name, String(slot[name]));
      const title = doc.createElementNS("http://www.w3.org/2000/svg", "title");
      title.textContent = `${slot.slotId}: ${slot.width} × ${slot.height} at ${slot.x}, ${slot.y}`;
      rectangle.append(title);
      svg.append(rectangle);
    }
    return svg;
  }
  function productCard(product) {
    const card = element("article", undefined, "agm-card agm-card--featured");
    card.append(element("p", tiers[product.tier], "agm-kicker"));
    card.append(element("h3", product.productId));
    card.append(element("p", `${product.slots.length} configured ad areas · maximum ${product.maximumAdvertisers} advertiser positions in this catalog format`, "agm-muted"));
    if (product.geometryStatus === "GEOMETRY_VERIFIED") {
      card.append(geometryPreview(product));
      card.append(element("p", `Verified geometry · ${product.canvasWidth} × ${product.canvasHeight} frame · ${(product.coverageBasisPoints / 100).toFixed(2)}% advertising area`, "agm-catalog-detail"));
    } else {
      card.append(element("p", "Exact geometry is not verified. No layout is shown in its place.", "agm-status agm-status--warning"));
    }
    card.append(element("p", product.offeredForSale
      ? "Catalog lifecycle: active. Placement availability still requires review."
      : "Listed for review; not yet open for sale.", "agm-catalog-detail"));
    card.append(element("p", "No public price, creator availability or reservation is provided by this catalog.", "agm-muted"));
    return card;
  }
  function render() {
    list.replaceChildren();
    if (!catalog) return;
    const query = search.value.trim().toLowerCase();
    const products = catalog.products.filter(product =>
      (tier.value === "all" || product.tier === tier.value)
      && `${product.productId} ${tiers[product.tier]}`.toLowerCase().includes(query));
    products.sort((a, b) => (sort.value === "tier" ? a.tier.localeCompare(b.tier) : 0)
      || a.productId.localeCompare(b.productId));
    if (!products.length) {
      list.append(element("p", "No catalog formats match these filters. Clear the search or select all tiers.", "agm-status agm-status--info"));
    } else {
      for (const product of products) list.append(productCard(product));
    }
    status.textContent = `Showing ${products.length} of ${catalog.products.length} catalog formats. These are format records, not live inventory or campaign results.`;
  }
  async function load() {
    const current = ++generation;
    pending?.abort();
    const controller = new AbortController();
    pending = controller;
    const timer = setTimeout(() => controller.abort(), 8000);
    panel.setAttribute("aria-busy", "true");
    controls.forEach(control => { control.disabled = true; });
    status.textContent = catalog
      ? "Refreshing the catalog. Previously read formats remain visible until the request finishes."
      : "Reading the current public catalog…";
    try {
      if (typeof root.askAlphaValidCatalog !== "function" || typeof root.alphaLaunchHref !== "function") {
        throw Error("Shared public catalog client unavailable");
      }
      const response = await root.fetch(root.alphaLaunchHref("/api/public/advertising-real-estate/catalog"), {
        method: "GET", credentials: "omit", cache: "no-store", redirect: "error",
        headers: { Accept: "application/json" }, signal: controller.signal,
      });
      if (!response.ok || !/application\/json/i.test(response.headers.get("content-type") || "")) {
        throw Error("Public catalog unavailable");
      }
      const text = await response.text();
      if (text.length > 20000) throw Error("Public catalog response too large");
      const data = JSON.parse(text);
      if (!root.askAlphaValidCatalog(data)) throw Error("Public catalog contract invalid");
      if (current !== generation) return;
      catalog = data;
      const time = typeof data.observedAtUtc === "string" ? new Date(data.observedAtUtc) : null;
      observed.textContent = time && Number.isFinite(time.getTime())
        ? `Source observation: ${time.toISOString()}` : "Source observation timestamp unavailable.";
      render();
    } catch {
      if (current !== generation) return;
      catalog = null;
      list.replaceChildren();
      observed.textContent = "";
      status.textContent = "The current catalog could not be verified. No substitute formats, prices or availability are shown. Try Refresh catalog.";
    } finally {
      clearTimeout(timer);
      if (current === generation) {
        pending = null;
        panel.setAttribute("aria-busy", "false");
        refresh.disabled = false;
        [search, tier, sort].forEach(control => { control.disabled = !catalog; });
      }
    }
  }
  search.addEventListener("input", render);
  tier.addEventListener("change", render);
  sort.addEventListener("change", render);
  refresh.addEventListener("click", load);
  root.addEventListener("pagehide", () => { generation++; pending?.abort(); });
  load();
})(typeof window === "undefined" ? null : window);
