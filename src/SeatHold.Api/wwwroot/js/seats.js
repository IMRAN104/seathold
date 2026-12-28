// Seat map: select, hold, confirm, release. The server is authoritative; this
// file only remembers what the API told this tab.
(() => {
  "use strict";

  const i18n = window.SeatHoldI18n;
  const t = i18n.t;
  const $ = id => document.getElementById(id);
  const maxSeats = i18n.config.maxSeats;

  // ASP.NET decodes the path and matches routes case-insensitively, so /Events/x/Seats and
  // /%65vents/x/seats serve this page too. Read the event the way the server routed it, and
  // show the invalid-event state for anything else instead of booking the demo.
  function eventFromPath(pathname) {
    const parts = pathname.split("/");
    if (parts.length === 5 && parts[4] === "") parts.pop();
    if (parts.length !== 4 || parts[0] !== "") return null;
    let decoded;
    try {
      decoded = parts.map(part => decodeURIComponent(part));
    } catch {
      return null; // malformed percent escapes
    }
    const [, events, id, seats] = decoded;
    return events.toLowerCase() === "events" && seats.toLowerCase() === "seats" && id ? id : null;
  }
  const pathEvent = eventFromPath(window.location.pathname);
  const badEventPath = pathEvent === null;
  const eventId = badEventPath ? window.location.pathname : pathEvent;
  const base = `/events/${encodeURIComponent(eventId)}`;
  const HOLD_KEY = `seathold.hold.${eventId}`;
  const ORDER_KEY = `seathold.order.${eventId}`;
  const POLL_MS = 15000;
  const POLL_MAX_SEATS = 2000;
  const THRESHOLDS = [60, 30, 10];
  const MAX_RETRY_AFTER = 10;
  // Seat map expiry and hold expiry can differ by store rounding (DynamoDB keeps milliseconds).
  const EXPIRY_TOLERANCE_MS = 1000;

  const ICONS = {
    check: '<path d="M5 12.5L10 17.5L19 7"/>',
    clock: '<circle cx="12" cy="12" r="8"/><path d="M12 8V12L15 14"/>',
    lock: '<rect x="5" y="11" width="14" height="9" rx="2"/><path d="M8 11V8a4 4 0 0 1 8 0v3"/>',
    cross: '<path d="M7 7L17 17M17 7L7 17"/>'
  };
  const KIND_ICON = { available: "", selected: "check", held: "lock", mine: "clock", sold: "cross" };
  const KIND_LABEL = {
    available: "state.available", selected: "state.selected", held: "state.heldOthers",
    mine: "state.heldYou", sold: "state.sold"
  };

  const state = {
    inventory: null, status: new Map(), expiry: new Map(), selected: new Set(), hold: null, order: null,
    pending: null, expired: false, fatal: null, stale: false, lastUpdated: null,
    skewMs: 0, focusedId: null, conflict: new Set(), banner: null, refreshing: false, releaseFailed: false,
    // Seats of a hold request whose outcome is unknown. Hold stays off until a fresh map settles it.
    holdCheck: null,
    // Honors Retry-After from a 503: the write buttons wait until this time.
    retryUntil: 0
  };
  let seq = 0;
  let controller = null;
  let layoutKey = "";
  let rows = [];
  const seatEls = new Map();
  const position = new Map();
  let announced = new Set();

  // --- storage (sessionStorage can be missing or full; memory keeps working) ---
  const storage = {
    get(key) {
      try {
        const raw = sessionStorage.getItem(key);
        return raw ? JSON.parse(raw) : null;
      } catch {
        return null;
      }
    },
    set(key, value) {
      try {
        if (value == null) {
          sessionStorage.removeItem(key);
        } else {
          sessionStorage.setItem(key, JSON.stringify(value));
        }
      } catch {}
    }
  };
  const saveHold = () => storage.set(HOLD_KEY, state.hold);
  function clearHold() {
    state.hold = null;
    state.releaseFailed = false;
    saveHold();
  }

  function uuid() {
    if (window.crypto && typeof crypto.randomUUID === "function") {
      return crypto.randomUUID();
    }
    const b = crypto.getRandomValues(new Uint8Array(16));
    b[6] = (b[6] & 0x0f) | 0x40;
    b[8] = (b[8] & 0x3f) | 0x80;
    const h = Array.from(b, x => x.toString(16).padStart(2, "0")).join("");
    return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
  }

  // --- time: the response Date header corrects a badly skewed client clock ---
  function noteDate(response) {
    const date = Date.parse(response.headers.get("Date") || "");
    if (Number.isFinite(date)) {
      const skew = date - Date.now();
      state.skewMs = Math.abs(skew) > 1500 ? skew : 0;
    }
  }
  const serverNow = () => Date.now() + state.skewMs;
  const remainingSeconds = hold => Math.ceil(Math.max(0, Date.parse(hold.expiresAt) - serverNow()) / 1000);

  async function api(method, path, options = {}) {
    const headers = Object.assign({ Accept: "application/json" }, options.headers);
    const init = { method, headers, cache: "no-store" };
    if (options.body !== undefined) {
      headers["Content-Type"] = "application/json";
      init.body = JSON.stringify(options.body);
    }
    if (typeof AbortSignal.timeout === "function") {
      init.signal = AbortSignal.timeout(15000);
    }
    const response = await fetch(path, init);
    noteDate(response);
    let data = null;
    if (response.status !== 204) {
      data = await response.json().catch(() => null);
    }
    return { status: response.status, data, error: data && data.error, retryAfter: retryAfterSeconds(response) };
  }

  // Retry-After is either delta-seconds or an HTTP date. Capped so a hold never sits locked for long.
  function retryAfterSeconds(response) {
    const raw = (response.headers.get("Retry-After") || "").trim();
    if (!raw) return 0;
    let seconds = /^\d+$/.test(raw) ? Number(raw) : NaN;
    if (!Number.isFinite(seconds)) {
      const at = Date.parse(raw);
      seconds = Number.isFinite(at) ? Math.ceil((at - serverNow()) / 1000) : 0;
    }
    return Math.min(MAX_RETRY_AFTER, Math.max(0, seconds));
  }

  // Only the API's own 503 "busy" proves nothing was written; a gateway 503 may follow a write.
  const isBusy = res => res.status === 503 && res.error === "busy";

  // A 201 body that is missing or cut short can't be trusted as the hold.
  const validHold = data => Boolean(data) && typeof data.holdId === "string" && data.holdId !== ""
    && Array.isArray(data.seats) && data.seats.length > 0 && Number.isFinite(Date.parse(data.expiresAt));

  // A 503 "busy" wrote nothing. Keep the write buttons off for Retry-After, then re-enable them.
  function noteBusy(res) {
    const seconds = Math.max(1, res.retryAfter || 0);
    state.retryUntil = Date.now() + seconds * 1000;
    window.setTimeout(() => {
      if (Date.now() >= state.retryUntil) {
        state.retryUntil = 0;
        render();
      }
    }, seconds * 1000 + 50);
    return res.retryAfter
      ? { key: res.retryAfter === 1 ? "error.busyRetryOne" : "error.busyRetry", params: { seconds: res.retryAfter } }
      : { key: "error.busy" };
  }
  const retryBlocked = () => Date.now() < state.retryUntil;

  // --- banner, announcements ---
  // "page" banners sit above the map (background refresh news). "action" banners sit in the
  // summary next to the Hold, Confirm and Release buttons, so they stay in view on the mobile dock.
  function showBanner(kind, items, action, area = "page") {
    state.banner = { kind, items, action, area };
    renderBanner();
  }
  const showActionBanner = (kind, items, action) => showBanner(kind, items, action, "action");
  function clearBanner() {
    state.banner = null;
    renderBanner();
  }
  function renderBanner() {
    const b = state.banner;
    const area = $(b && b.area === "action" ? "action-banner" : "banner");
    $("banner").replaceChildren();
    $("action-banner").replaceChildren();
    if (!b) {
      return;
    }
    const box = document.createElement("div");
    box.className = `banner banner-${b.kind}`;
    box.tabIndex = -1;
    for (const item of b.items) {
      const p = document.createElement("p");
      if (item.seats) {
        p.className = "identifier";
        p.dir = "ltr";
        p.textContent = item.seats.join(", ");
      } else {
        p.textContent = t(item.key, item.params);
      }
      box.append(p);
    }
    if (b.action) {
      const button = document.createElement("button");
      button.type = "button";
      button.className = "btn btn-secondary";
      button.textContent = t(b.action.key);
      button.addEventListener("click", b.action.run);
      box.append(button);
    }
    area.append(box);
  }
  function announce(key, params) {
    const el = $("announcer");
    el.textContent = "";
    window.setTimeout(() => { el.textContent = t(key, params); }, 50);
  }
  const focusLater = id => window.requestAnimationFrame(() => { const el = $(id); if (el) el.focus(); });

  // --- seat map loading with request sequencing ---
  async function loadMap(options = {}) {
    if (controller) {
      controller.abort();
    }
    const mySeq = ++seq;
    controller = new AbortController();
    if (!options.quiet) {
      state.refreshing = true;
      renderRefresh();
    }
    try {
      const response = await fetch(`${base}/seats`, {
        headers: { Accept: "application/json" }, cache: "no-store", signal: controller.signal
      });
      noteDate(response);
      const data = await response.json().catch(() => null);
      if (mySeq !== seq || state.pending) {
        return;
      }
      if (response.ok && data && Array.isArray(data.seats)) {
        state.fatal = null;
        state.stale = false;
        state.lastUpdated = new Date();
        applyInventory(data);
      } else if (!state.inventory) {
        const code = data && data.error;
        const fatal = code === "event_not_found" ? "missing" : code === "bad_event_id" ? "invalid" : "load";
        // A restored hold or receipt must stay usable (confirm replay needs it) when the map can't load.
        if (fatal === "load" && keepsBookingOnFailure()) {
          state.stale = true;
        } else {
          state.fatal = fatal;
        }
      } else {
        state.stale = true;
      }
    } catch (error) {
      if (error.name === "AbortError" || mySeq !== seq) {
        return;
      }
      if (state.inventory || keepsBookingOnFailure()) {
        state.stale = true;
      } else {
        state.fatal = "load";
      }
    } finally {
      if (mySeq === seq) {
        state.refreshing = false;
        render();
      }
    }
  }

  function beginWrite(kind) {
    state.pending = kind;
    seq++;
    if (controller) {
      controller.abort();
    }
    render();
  }
  function endWrite() {
    state.pending = null;
  }
  const keepsBookingOnFailure = () => Boolean(state.hold || state.order);

  // Only the hold this tab placed counts as "mine". After an unresolved confirmation the
  // same seats can be re-held by someone else, which shows up as a different expiry.
  function heldByMe(id) {
    const hold = state.hold;
    if (!hold || state.status.get(id) !== "held" || !hold.seats.includes(id)) return false;
    const seatExpiry = Date.parse(state.expiry.get(id) || "");
    const holdExpiry = Date.parse(hold.expiresAt);
    return !Number.isFinite(seatExpiry) || Math.abs(seatExpiry - holdExpiry) <= EXPIRY_TOLERANCE_MS;
  }

  // A hold whose response was lost may or may not exist. Holds are all-or-nothing, so any of
  // its seats showing available proves it was not placed. Otherwise those seats are taken,
  // possibly by the lost hold, which runs out on its own.
  function settleHoldCheck() {
    const check = state.holdCheck;
    if (!check) return;
    state.holdCheck = null;
    if (check.seats.some(id => state.status.get(id) === "available")) {
      showActionBanner("info", [{ key: "error.holdNotPlaced" }]);
    } else {
      check.seats.forEach(id => state.selected.delete(id));
      showActionBanner("warning", [{ key: "error.holdMaybePlaced" }, { seats: sortSeats(check.seats) }]);
    }
  }

  function applyInventory(data) {
    state.inventory = data;
    state.status = new Map(data.seats.map(s => [s.seat, s.status]));
    state.expiry = new Map(data.seats.map(s => [s.seat, s.holdExpiresAt || null]));
    const key = data.seats.map(s => s.seat).join(",");
    if (key !== layoutKey) {
      layoutKey = key;
      buildGrid(data.seats);
    }
    settleHoldCheck();
    // Seats someone else took since we selected them leave the selection, visibly.
    const lost = [...state.selected].filter(id => state.status.get(id) !== "available");
    if (lost.length) {
      lost.forEach(id => state.selected.delete(id));
      flash(lost);
      showBanner("danger", [{ key: "conflict.taken" }, { seats: sortSeats(lost) },
        ...(state.selected.size ? [{ key: "conflict.othersKept" }] : [])]);
    }
    const hold = state.hold;
    // Our hold is gone when a seat is free again or now held by someone else.
    const gone = id => state.status.get(id) === "available" || (state.status.get(id) === "held" && !heldByMe(id));
    if (hold && !hold.confirmPending && state.pending === null && hold.seats.some(gone)) {
      if (remainingSeconds(hold) <= 2) {
        expire();
      } else {
        clearHold();
        showBanner("warning", [{ key: "error.holdGone" }]);
      }
    }
  }

  // --- grid ---
  function parseSeat(id) {
    const dash = id.indexOf("-");
    return { row: id.slice(0, dash), num: Number.parseInt(id.slice(dash + 1), 10) };
  }

  function buildGrid(seats) {
    const grid = $("seat-grid");
    rows = [];
    const byRow = new Map();
    let maxNum = 1;
    for (const s of seats) {
      const { row, num } = parseSeat(s.seat);
      if (!byRow.has(row)) {
        byRow.set(row, { name: row, seats: [] });
        rows.push(byRow.get(row));
      }
      byRow.get(row).seats.push({ id: s.seat, num });
      maxNum = Math.max(maxNum, num);
    }
    seatEls.clear();
    position.clear();
    const fragment = document.createDocumentFragment();
    rows.forEach((row, r) => {
      const rowEl = document.createElement("div");
      rowEl.className = "seat-row";
      rowEl.setAttribute("role", "group");
      rowEl.dataset.i18nAriaLabel = "map.row";
      rowEl.dataset.i18nArgs = JSON.stringify({ row: row.name });
      rowEl.setAttribute("aria-label", t("map.row", { row: row.name }));
      const label = document.createElement("span");
      label.className = "row-label";
      label.setAttribute("aria-hidden", "true");
      label.textContent = row.name;
      rowEl.append(label);
      row.seats.forEach((seat, i) => {
        const button = document.createElement("button");
        button.type = "button";
        button.className = "seat";
        button.tabIndex = -1;
        button.dataset.seat = seat.id;
        button.style.gridColumn = String(seat.num + 1);
        button.innerHTML = `<span class="seat-num">${seat.num}</span><span class="seat-icon" aria-hidden="true"></span>`;
        rowEl.append(button);
        seatEls.set(seat.id, button);
        position.set(seat.id, { r, i });
      });
      fragment.append(rowEl);
    });
    grid.style.setProperty("--cols", String(maxNum));
    grid.replaceChildren(fragment);
    grid.removeAttribute("aria-busy");
  }

  const locked = () => Boolean(state.hold || state.order || state.pending || state.expired || state.holdCheck);

  function kindOf(id) {
    const status = state.status.get(id);
    if (heldByMe(id)) return "mine";
    if (status === "sold") return "sold";
    if (status === "held") return "held";
    return state.selected.has(id) ? "selected" : "available";
  }

  function updateSeat(id, el) {
    const kind = kindOf(id);
    const selectable = (kind === "available" || kind === "selected") && !locked();
    el.className = `seat is-${kind}${state.conflict.has(id) ? " is-conflict" : ""}`;
    if (selectable) {
      el.setAttribute("aria-pressed", String(kind === "selected"));
      el.removeAttribute("aria-disabled");
    } else {
      el.removeAttribute("aria-pressed");
      el.setAttribute("aria-disabled", "true");
    }
    el.setAttribute("aria-label", t("seat.label", { id, state: t(KIND_LABEL[kind]) }));
    if (el.dataset.icon !== KIND_ICON[kind]) {
      el.dataset.icon = KIND_ICON[kind];
      el.lastElementChild.innerHTML = iconSvg(KIND_ICON[kind]);
    }
  }

  const iconSvg = name => name
    ? `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">${ICONS[name]}</svg>`
    : "";

  function renderSeats() {
    seatEls.forEach((el, id) => updateSeat(id, el));
    // Roving tabindex: one seat is the map's single Tab stop.
    if (!seatEls.has(state.focusedId)) {
      const firstFree = [...seatEls.keys()].find(id => kindOf(id) === "available");
      state.focusedId = firstFree || seatEls.keys().next().value || null;
    }
    seatEls.forEach((el, id) => { el.tabIndex = id === state.focusedId ? 0 : -1; });
    const scroller = $("seat-scroll");
    $("scroll-hint").hidden = scroller.scrollWidth <= scroller.clientWidth + 1;
  }

  function flash(ids) {
    ids.forEach(id => state.conflict.add(id));
    window.setTimeout(() => {
      ids.forEach(id => state.conflict.delete(id));
      renderSeats();
    }, 2500);
  }

  const order = id => {
    const p = position.get(id);
    return p ? p.r * 100000 + p.i : Number.MAX_SAFE_INTEGER;
  };
  const sortSeats = ids => [...ids].sort((a, b) => order(a) - order(b));

  function moveFocus(id) {
    const el = seatEls.get(id);
    if (!el) return;
    state.focusedId = id;
    seatEls.forEach((other, otherId) => { other.tabIndex = otherId === id ? 0 : -1; });
    el.focus({ preventScroll: true });
    el.scrollIntoView({ block: "nearest", inline: "nearest" });
  }

  function onGridKey(event) {
    const el = event.target.closest(".seat");
    if (!el) return;
    const { r, i } = position.get(el.dataset.seat);
    const row = rows[r].seats;
    let target = null;
    const nearest = (rowIndex) => {
      const other = rows[rowIndex];
      if (!other) return null;
      const num = row[i].num;
      return other.seats.reduce((best, s) => Math.abs(s.num - num) < Math.abs(best.num - num) ? s : best).id;
    };
    switch (event.key) {
      case "ArrowRight": target = row[i + 1] && row[i + 1].id; break;
      case "ArrowLeft": target = row[i - 1] && row[i - 1].id; break;
      case "ArrowUp": target = nearest(r - 1); break;
      case "ArrowDown": target = nearest(r + 1); break;
      case "Home": target = event.ctrlKey ? rows[0].seats[0].id : row[0].id; break;
      case "End": {
        const last = rows[rows.length - 1].seats;
        target = event.ctrlKey ? last[last.length - 1].id : row[row.length - 1].id;
        break;
      }
      default: return;
    }
    event.preventDefault();
    if (target) moveFocus(target);
  }

  function onGridClick(event) {
    const el = event.target.closest(".seat");
    if (!el) return;
    state.focusedId = el.dataset.seat;
    if (el.getAttribute("aria-disabled") === "true") {
      renderSeats();
      return;
    }
    toggle(el.dataset.seat);
  }

  function toggle(id) {
    if (state.selected.has(id)) {
      state.selected.delete(id);
      announce("summary.removed", { id });
    } else if (state.selected.size >= maxSeats) {
      showActionBanner("info", [{ key: "summary.limit", params: { max: maxSeats } }]);
      return;
    } else {
      state.selected.add(id);
      announce("summary.selected", { id });
    }
    if (state.banner && state.banner.kind === "info") clearBanner();
    render();
  }

  // --- reservation lifecycle ---
  async function placeHold() {
    if (state.pending || state.hold || state.holdCheck || retryBlocked() || state.selected.size === 0) return;
    const seats = sortSeats(state.selected);
    clearBanner();
    beginWrite("hold");
    let focus = null;
    try {
      const res = await api("POST", `${base}/holds`, { body: { seats } });
      if (res.status === 201 && validHold(res.data)) {
        state.hold = {
          holdId: res.data.holdId, eventId: res.data.eventId, seats: res.data.seats,
          expiresAt: res.data.expiresAt, key: null, confirmPending: false, skewMs: state.skewMs
        };
        saveHold();
        state.selected.clear();
        resetAnnouncements();
        focus = "hold-title";
        announce("hold.title");
      } else if (res.error === "seats_taken" || res.error === "unknown_seats") {
        const bad = ((res.data && res.data.seats) || []).filter(id => state.selected.has(id));
        bad.forEach(id => state.selected.delete(id));
        flash(bad);
        const items = res.error === "seats_taken"
          ? [{ key: "conflict.taken" }, { seats: sortSeats(bad) }, { key: "conflict.noneHeld" }]
          : [{ key: "error.unknownSeats" }, { seats: sortSeats(bad) }];
        if (state.selected.size) items.push({ key: "conflict.othersKept" });
        showActionBanner("danger", items);
        focus = "banner-box";
      } else if (isBusy(res)) {
        showActionBanner("warning", [noteBusy(res)]);
      } else if (res.status >= 500 || (res.status >= 200 && res.status < 300)) {
        // The hold may have been written: a 5xx without the API's busy code, or a success
        // whose body could not be read. POST is not idempotent, so a blind retry could
        // strand it: wait for a fresh map to settle the outcome.
        state.holdCheck = { seats };
        showActionBanner("warning", [{ key: "error.holdUncertain" }]);
      } else {
        showActionBanner("danger", [{ key: errorKey(res) }]);
      }
    } catch {
      state.holdCheck = { seats };
      showActionBanner("warning", [{ key: "error.holdUncertain" }]);
    } finally {
      endWrite();
      render();
      focusTarget(focus);
      loadMap({ quiet: true });
    }
  }

  async function confirmHold() {
    const hold = state.hold;
    if (!hold || state.pending || retryBlocked()) return;
    // True when an earlier attempt's outcome is unknown; a busy reply now can't undo that.
    const earlierUncertain = Boolean(hold.confirmPending);
    if (!hold.key) hold.key = uuid();
    hold.confirmPending = true;
    saveHold(); // the key is stored before the request leaves
    clearBanner();
    beginWrite("confirm");
    let focus = null;
    try {
      const res = await api("POST", `/holds/${encodeURIComponent(hold.holdId)}/confirm`, {
        headers: { "Idempotency-Key": hold.key }
      });
      if (res.status === 200 && res.data) {
        state.order = res.data;
        storage.set(ORDER_KEY, state.order);
        clearHold();
        focus = "receipt-title";
      } else if (res.error === "hold_expired") {
        clearHold();
        state.expired = true;
        focus = "expired-title";
      } else if (res.error === "hold_not_found" || res.error === "already_confirmed") {
        clearHold();
        showActionBanner("warning", [{ key: res.error === "already_confirmed" ? "error.alreadyConfirmed" : "error.holdGone" }]);
      } else if (res.error === "key_reused") {
        // A definitive rejection of this key, so the next attempt may use a new one.
        hold.key = null;
        hold.confirmPending = false;
        saveHold();
        showActionBanner("danger", [{ key: "error.keyReused" }]);
      } else if (isBusy(res)) {
        // The API's busy code means nothing was written by this attempt. A bare 503 from a
        // proxy proves nothing, so it falls through to the uncertain branch.
        hold.confirmPending = earlierUncertain;
        saveHold();
        showActionBanner("warning", [noteBusy(res)]);
      } else {
        showActionBanner("warning", [{ key: "error.confirmUncertain" }]);
      }
    } catch {
      showActionBanner("warning", [{ key: "error.confirmUncertain" }]);
    } finally {
      endWrite();
      render();
      focusTarget(focus);
      loadMap({ quiet: true });
    }
  }

  async function releaseHold() {
    const hold = state.hold;
    // While a confirmation is unresolved, releasing could throw away the receipt; the
    // button is off and this guard backs it up.
    if (!hold || state.pending || hold.confirmPending || retryBlocked()) return;
    clearBanner();
    beginWrite("release");
    let replay = false;
    try {
      const res = await api("DELETE", `/holds/${encodeURIComponent(hold.holdId)}`);
      if (res.status === 204) {
        clearHold();
        showActionBanner("success", [{ key: "hold.released" }]);
      } else if (res.error === "already_sold" && hold.key) {
        // Sold with a key this tab sent: replay that key to get the receipt back.
        replay = true;
      } else if (res.error === "hold_not_found" || res.error === "already_sold") {
        clearHold();
        showActionBanner("warning", [{ key: res.error === "already_sold" ? "error.alreadySold" : "error.holdGone" }]);
      } else if (isBusy(res)) {
        showActionBanner("warning", [noteBusy(res)]);
      } else {
        state.releaseFailed = true;
        showActionBanner("warning", [{ key: "error.releaseUncertain" }]);
      }
    } catch {
      state.releaseFailed = true;
      showActionBanner("warning", [{ key: "error.releaseUncertain" }]);
    } finally {
      endWrite();
      if (replay) {
        confirmHold();
      } else {
        render();
        if (!state.hold) focusSeat();
        loadMap({ quiet: true });
      }
    }
  }

  function expire() {
    clearHold();
    state.expired = true;
    render();
    announce("hold.expired");
    loadMap({ quiet: true });
  }

  function errorKey(res) {
    switch (res.error) {
      case "bad_seats": return "error.badSeats";
      case "event_not_found": return "empty.unavailable";
      default: return isBusy(res) ? "error.busy" : "error.generic";
    }
  }

  function focusTarget(id) {
    if (id === "banner-box") {
      window.requestAnimationFrame(() => {
        const box = $("action-banner").firstElementChild || $("banner").firstElementChild;
        if (box) box.focus();
      });
    } else if (id) {
      focusLater(id);
    }
  }
  function focusSeat() {
    window.requestAnimationFrame(() => { const el = seatEls.get(state.focusedId); if (el) el.focus(); });
  }

  // --- countdown: recomputed from the absolute deadline on every tick ---
  function resetAnnouncements() {
    const left = state.hold ? remainingSeconds(state.hold) : 0;
    announced = new Set(THRESHOLDS.filter(th => left <= th));
  }

  function tick() {
    const hold = state.hold;
    if (!hold) return;
    const left = remainingSeconds(hold);
    const minutes = Math.floor(left / 60);
    const pad = n => i18n.num(n, { minimumIntegerDigits: 2 });
    const countdown = $("countdown");
    countdown.textContent = `${pad(minutes)}:${pad(left % 60)}`;
    countdown.classList.toggle("is-warning", left <= 60);
    countdown.classList.toggle("is-urgent", left <= 30);
    const note = $("hold-note");
    if (left <= 30 && left > 0) {
      i18n.setText(note, "hold.secondsLeft", { seconds: left });
    } else {
      i18n.setText(note, "hold.confirmBefore");
    }
    note.classList.toggle("is-urgent", left <= 30);
    for (const th of THRESHOLDS) {
      if (left <= th && !announced.has(th)) {
        announced.add(th);
        if (left > 0) announce(th === 60 ? "hold.oneMinute" : "hold.secondsLeft", { seconds: th });
      }
    }
    // A confirmation in flight or with an unknown outcome is settled by the server, not the timer.
    if (left === 0 && state.pending === null && !hold.confirmPending) {
      expire();
      focusLater("expired-title");
    } else {
      $("confirm-button").disabled = Boolean(state.pending) || retryBlocked() || (left === 0 && !hold.confirmPending);
    }
  }

  // --- rendering ---
  function renderRefresh() {
    const button = $("refresh-button");
    button.setAttribute("aria-busy", String(state.refreshing));
    i18n.setText($("refresh-label"), state.refreshing ? "map.refreshing" : "map.refresh");
    const updated = $("updated-at");
    updated.classList.toggle("is-stale", state.stale);
    if (state.stale) {
      i18n.setText(updated, "error.refreshFailed");
    } else if (state.lastUpdated) {
      i18n.setText(updated, "map.updated", { time: i18n.time(state.lastUpdated) });
    }
  }

  function chip(id, removable) {
    const li = document.createElement("li");
    if (removable) {
      const button = document.createElement("button");
      button.type = "button";
      button.className = "chip chip-removable";
      button.dataset.remove = id;
      button.dataset.i18nAriaLabel = "summary.remove";
      button.dataset.i18nArgs = JSON.stringify({ id });
      button.setAttribute("aria-label", t("summary.remove", { id }));
      button.innerHTML = `<span class="identifier" dir="ltr"></span>${iconSvg("cross")}`;
      button.firstChild.textContent = id;
      li.append(button);
    } else {
      const span = document.createElement("span");
      span.className = "chip identifier";
      span.dir = "ltr";
      span.textContent = id;
      li.append(span);
    }
    return li;
  }

  // Rebuilds a chip list only when its seats change, so background refreshes keep keyboard
  // focus. When a focused chip is removed, focus moves to its neighbour or the fallback.
  function setChips(container, ids, removable, fallback) {
    const key = ids.join(",");
    if (container.dataset.ids === key && container.childElementCount === ids.length) return;
    const active = document.activeElement;
    const index = container.contains(active) ? [...container.children].findIndex(li => li.contains(active)) : -1;
    container.dataset.ids = key;
    container.replaceChildren(...ids.map(id => chip(id, removable)));
    if (index >= 0) {
      const next = container.children[Math.min(index, container.children.length - 1)];
      const target = next && next.querySelector("button");
      if (target) target.focus();
      else if (fallback) fallback();
    }
  }

  function renderEmpty() {
    const fatal = state.fatal;
    $("empty-state").hidden = !fatal;
    $("booking").hidden = Boolean(fatal);
    if (!fatal) return;
    const isDemo = eventId === "demo";
    const title = fatal === "load" ? "error.loadFailed" : "empty.unavailable";
    const body = fatal === "invalid" ? "empty.invalid"
      : fatal === "load" ? "error.generic"
      : isDemo ? "empty.demoUnavailable" : "empty.checkLink";
    i18n.setText($("empty-title"), title);
    i18n.setText($("empty-body"), body);
    $("empty-demo").hidden = isDemo && fatal !== "invalid";
    $("empty-retry").hidden = !(fatal === "load" || isDemo);
    $("seed-hint").hidden = fatal !== "missing";
    $("seed-command").textContent =
      `curl -X PUT "${window.location.origin}${base}" \\\n  -H "Content-Type: application/json" \\\n  -d '{"rows":8,"seatsPerRow":12}'`;
  }

  function renderSummary() {
    const inv = state.inventory;
    const allSold = inv && inv.available === 0 && inv.held === 0;
    const allHeld = inv && inv.available === 0 && inv.held > 0;
    const showHold = Boolean(state.hold);
    $("panel-receipt").hidden = !state.order;
    $("panel-hold").hidden = Boolean(state.order) || !showHold;
    $("panel-expired").hidden = Boolean(state.order || showHold) || !state.expired;
    $("panel-select").hidden = Boolean(state.order || showHold || state.expired) || (allSold && state.selected.size === 0);

    const notice = $("map-notice");
    const quiet = state.order || showHold;
    notice.hidden = quiet || !(allSold || allHeld);
    if (!notice.hidden) i18n.setText(notice, allSold ? "map.allSold" : "map.allHeld");

    // Selection panel.
    const ids = sortSeats(state.selected);
    i18n.setText($("selection-count"), "summary.count", { count: ids.length, max: maxSeats });
    $("selection-empty").hidden = ids.length > 0;
    $("clear-selection").hidden = ids.length === 0;
    // aria-disabled rather than disabled, so a focused control keeps focus while a hold is in flight.
    const selectionLocked = String(locked());
    $("clear-selection").setAttribute("aria-disabled", selectionLocked);
    setChips($("selection-chips"), ids, true, focusSeat);
    $("selection-chips").querySelectorAll("button").forEach(b => b.setAttribute("aria-disabled", selectionLocked));
    const holdButton = $("hold-button");
    holdButton.disabled = ids.length === 0 || locked() || retryBlocked();
    holdButton.setAttribute("aria-busy", String(state.pending === "hold"));
    i18n.setText($("hold-label"), state.pending === "hold" ? "hold.holding" : "hold.duration");

    // Active hold panel.
    if (state.hold) {
      setChips($("hold-chips"), sortSeats(state.hold.seats), false);
      const confirming = state.pending === "confirm";
      i18n.setText($("confirm-label"), confirming ? "hold.confirming"
        : state.hold.confirmPending ? "hold.retryConfirm" : "hold.confirm");
      $("confirm-button").setAttribute("aria-busy", String(confirming));
      const release = $("release-button");
      release.disabled = Boolean(state.pending) || Boolean(state.hold.confirmPending) || retryBlocked();
      release.setAttribute("aria-busy", String(state.pending === "release"));
      i18n.setText($("release-label"), state.pending === "release" ? "hold.releasing"
        : state.releaseFailed ? "hold.retryRelease" : "hold.release");
      tick();
    }

    // Receipt.
    if (state.order) {
      setChips($("receipt-chips"), sortSeats(state.order.seats), false);
      $("order-id").textContent = state.order.orderId;
      i18n.setText($("confirmed-at"), "receipt.confirmedAt", { time: i18n.time(new Date(state.order.confirmedAt)) });
    }
  }

  function renderCounts() {
    const inv = state.inventory;
    if (!inv) return;
    $("count-available").textContent = i18n.num(inv.available);
    $("count-held").textContent = i18n.num(inv.held);
    $("count-sold").textContent = i18n.num(inv.sold);
  }

  function renderList() {
    const details = $("seat-list");
    if (!details.open || !state.inventory) return;
    const body = $("seat-list-body");
    const items = rows.map(row => {
      const free = row.seats.filter(s => kindOf(s.id) === "available" || kindOf(s.id) === "selected").map(s => s.id);
      if (!free.length) return null;
      const li = document.createElement("li");
      const name = document.createElement("strong");
      name.textContent = t("map.row", { row: row.name });
      const list = document.createElement("span");
      list.className = "identifier";
      list.dir = "ltr";
      list.textContent = free.join(", ");
      li.append(name, " ", list);
      return li;
    }).filter(Boolean);
    if (items.length) {
      const ul = document.createElement("ul");
      ul.append(...items);
      body.replaceChildren(ul);
    } else {
      const p = document.createElement("p");
      const inv = state.inventory;
      i18n.setText(p, inv.available === 0 && inv.held === 0 ? "map.allSold" : "map.allHeld");
      body.replaceChildren(p);
    }
  }

  function render() {
    renderEmpty();
    renderRefresh();
    renderCounts();
    renderSummary();
    renderSeats();
    renderList();
  }

  // --- wiring ---
  function restore() {
    const hold = storage.get(HOLD_KEY);
    if (hold && typeof hold.holdId === "string" && Array.isArray(hold.seats) && Number.isFinite(Date.parse(hold.expiresAt))) {
      state.hold = hold;
      state.skewMs = Number(hold.skewMs) || 0;
      if (!hold.confirmPending && remainingSeconds(hold) === 0) {
        clearHold();
        state.expired = true;
      } else {
        resetAnnouncements();
        if (hold.confirmPending) showActionBanner("warning", [{ key: "error.confirmUncertain" }]);
      }
    }
    const savedOrder = storage.get(ORDER_KEY);
    if (savedOrder && typeof savedOrder.orderId === "string" && Array.isArray(savedOrder.seats)) {
      state.order = savedOrder;
    }
  }

  function init() {
    if (eventId !== "demo") {
      i18n.setText($("event-name"), "map.event", { id: eventId });
      document.querySelectorAll('.primary-nav a[aria-current="page"]').forEach(a => a.removeAttribute("aria-current"));
    }
    document.querySelectorAll(".seat-icon[data-icon]").forEach(el => { el.innerHTML = iconSvg(el.dataset.icon); });

    const grid = $("seat-grid");
    grid.addEventListener("click", onGridClick);
    grid.addEventListener("keydown", onGridKey);
    $("selection-chips").addEventListener("click", event => {
      const button = event.target.closest("[data-remove]");
      if (button && !locked()) toggle(button.dataset.remove);
    });
    $("clear-selection").addEventListener("click", () => {
      if (locked()) return;
      state.selected.clear();
      announce("summary.cleared");
      render();
    });
    $("hold-button").addEventListener("click", placeHold);
    $("confirm-button").addEventListener("click", confirmHold);
    $("release-button").addEventListener("click", releaseHold);
    $("refresh-button").addEventListener("click", () => loadMap());
    $("empty-retry").addEventListener("click", () => { state.fatal = null; render(); loadMap(); });
    $("expired-again").addEventListener("click", () => { state.expired = false; clearBanner(); render(); focusSeat(); });
    $("choose-more").addEventListener("click", () => {
      state.order = null;
      storage.set(ORDER_KEY, null);
      render();
      focusSeat();
    });
    $("copy-order").addEventListener("click", async () => {
      const button = $("copy-order");
      try {
        await navigator.clipboard.writeText(state.order ? state.order.orderId : "");
        button.textContent = t("landing.copied");
      } catch {
        button.textContent = t("landing.copyFailed");
      }
      window.setTimeout(() => i18n.setText(button, "receipt.copy"), 2000);
    });
    $("seat-list").addEventListener("toggle", renderList);

    const toggleButton = $("summary-toggle");
    const setExpanded = open => {
      toggleButton.setAttribute("aria-expanded", String(open));
      $("summary-body").dataset.expanded = String(open);
      i18n.setText(toggleButton, open ? "summary.hide" : "summary.view");
    };
    toggleButton.addEventListener("click", () => setExpanded(toggleButton.getAttribute("aria-expanded") !== "true"));
    document.addEventListener("keydown", event => {
      if (event.key === "Escape" && toggleButton.getAttribute("aria-expanded") === "true") {
        setExpanded(false);
        toggleButton.focus();
      }
    });

    document.addEventListener("seathold:locale", () => { render(); renderBanner(); });
    document.addEventListener("visibilitychange", () => {
      if (document.visibilityState === "visible") {
        tick();
        if (!state.pending && !state.fatal) loadMap({ quiet: true });
      }
    });
    window.addEventListener("resize", renderSeats);
    window.setInterval(tick, 500);
    window.setInterval(() => {
      const count = state.inventory ? state.inventory.seats.length : 0;
      if (document.visibilityState === "visible" && !state.pending && !state.fatal && count <= POLL_MAX_SEATS) {
        loadMap({ quiet: true });
      }
    }, POLL_MS);

    restore();
    if (badEventPath) {
      state.fatal = "invalid";
      render();
      return;
    }
    render();
    loadMap();
  }

  init();
})();
