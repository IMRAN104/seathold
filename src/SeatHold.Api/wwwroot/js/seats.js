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
