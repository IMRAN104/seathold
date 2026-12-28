// English and Bengali interface strings plus the apply/format helpers.
// Product names, API paths, commands, seat ids and order ids stay unchanged.
(() => {
  "use strict";

  const en = {
    "title.landing": "SeatHold · One seat, one buyer",
    "title.seats": "Choose your seats · SeatHold",
    "nav.skip": "Skip to main content",
    "nav.label": "Main navigation",
    "nav.home": "Home",
    "nav.how": "How it works",
    "nav.api": "API",
    "nav.apiQuickstart": "API quickstart",
    "nav.seatMap": "Seat map",
    "nav.menu": "Menu",
    "nav.backHome": "Back to home",
    "brand.portfolioLabel": "Imran Emon portfolio",
    "lang.label": "Language",
    "theme.toggle": "Dark mode",
    "footer.label": "Footer",
    "footer.descriptor": "Senior .NET Engineer",
    "footer.portfolio": "Portfolio",
    "footer.about": "About",
    "landing.eyebrow": "Flash-sale reservations",
    "landing.title": "One seat. Two buyers. Who gets it?",
    "landing.lead": "Two people can see the same seat as available. SeatHold lets only one hold it, even when both click at once.",
    "landing.cta": "Try the demo",
    "landing.twoWindows": "Open the demo in two windows and try holding the same seat.",
    "landing.step1.title": "Choose seats",
    "landing.step1.body": "Select up to {max} seats. Other people can still choose them.",
    "landing.step2.body": "DynamoDB checks availability while saving the hold. Every selected seat must be available.",
    "landing.step3.title": "Confirm or release",
    "landing.step3.body": "Confirm before time runs out, or let the seats become available again.",
    "landing.idempotency": "Retrying confirmation with the same idempotency key returns the same order.",
    "landing.api.map": "Get the demo seat map as JSON.",
    "landing.api.choose": "Choose available seat IDs from the response.",
    "landing.api.create": "Create a hold",
    "landing.api.confirm": "Confirm a hold",
    "landing.api.confirmHint": "Use the returned hold ID. Keep the same key when retrying.",
    "landing.copy": "Copy command",
    "landing.copied": "Copied",
    "landing.copyFailed": "Copy failed. Select and copy the text.",
    "about.title": "About",
    "about.body1": "SeatHold is a seat reservation service built by Imran Emon to show how a flash sale stays fair under load. Each hold is one atomic conditional write, so two buyers can never hold the same seat.",
    "about.body2": "The API runs on .NET 10 with an in-memory store or DynamoDB. This page and the seat map use the same public endpoints shown above.",
    "about.conditional": "Conditional writes",
    "about.source": "Read the source on GitHub",
    "map.demoEvent": "Demo event",
    "map.event": "Event {id}",
    "map.title": "Choose your seats",
    "map.limit": "Select up to {max} seats.",
    "map.refresh": "Refresh",
    "map.refreshing": "Refreshing…",
    "map.updated": "Updated at {time}",
    "map.stage": "Stage",
    "map.row": "Row {row}",
    "map.availability": "Seat availability",
    "map.legend": "Legend",
    "map.loading": "Loading seats…",
    "map.swipe": "Swipe sideways to see more seats.",
    "map.keys": "Use arrow keys to move. Press Enter or Space to select or deselect.",
    "map.allSold": "All seats are sold.",
    "map.allHeld": "No seats are free right now. Refresh in a little while.",
    "list.summary": "Show available seats as a list",
    "state.available": "Available",
    "state.selected": "Selected",
    "state.held": "Held",
    "state.heldOthers": "Held by others",
    "state.heldYou": "Held by you",
    "state.sold": "Sold",
    "seat.label": "Seat {id}, {state}",
    "summary.title": "Your seats",
    "summary.empty": "No seats selected yet.",
    "summary.count": "{count} of {max} selected",
    "summary.view": "View seats",
    "summary.hide": "Hide seats",
    "summary.remove": "Remove {id}",
    "summary.clear": "Clear selection",
    "summary.notHeld": "Selecting a seat doesn’t hold it.",
    "summary.limit": "You’ve selected {max} seats. Remove one to choose another.",
    "summary.selected": "Seat {id} selected.",
    "summary.removed": "Seat {id} removed.",
    "summary.cleared": "Selection cleared.",
    "hold.forMinutes": "Hold for {minutes} minutes",
    "hold.forOneMinute": "Hold for 1 minute",
    "hold.forSeconds": "Hold for {seconds} seconds",
    "hold.holding": "Holding…",
    "hold.title": "Your seats are held",
    "hold.timeLeft": "Time left",
    "hold.confirmBefore": "Confirm before time runs out.",
    "hold.oneMinute": "1 minute left",
    "hold.secondsLeft": "{seconds} seconds left",
    "hold.confirm": "Confirm booking",
    "hold.confirming": "Confirming…",
    "hold.release": "Release seats",
    "hold.releasing": "Releasing…",
    "hold.released": "Seats released.",
    "hold.timesUp": "Time’s up",
    "hold.expired": "Your hold has expired. Choose seats again.",
    "hold.chooseAgain": "Choose seats again",
    "hold.retryConfirm": "Retry confirmation",
    "hold.retryRelease": "Retry release",
    "receipt.title": "Booking confirmed",
    "receipt.orderId": "Order ID",
    "receipt.copy": "Copy order ID",
    "receipt.confirmedAt": "Confirmed at {time}",
    "receipt.chooseMore": "Choose more seats",
    "empty.unavailable": "Event unavailable",
    "empty.checkLink": "Check the link or try the demo.",
    "empty.invalid": "This event link is invalid.",
    "empty.noSeats": "This event has no seats yet.",
    "empty.demoUnavailable": "The demo is unavailable right now.",
    "empty.seedHint": "To create this event, seed its seats with:",
    "empty.tryAgain": "Try again",
    "error.loadFailed": "Couldn’t load seats.",
    "error.refreshFailed": "Refresh failed. Availability may have changed.",
    "conflict.taken": "These seats are no longer available.",
    "conflict.othersKept": "Your other selections are still here.",
    "conflict.noneHeld": "No seats were held.",
    "error.unknownSeats": "Some seats no longer exist. Review your selection.",
    "error.badSeats": "Check your selected seats and try again.",
    "error.holdGone": "This hold is no longer available.",
    "error.busy": "Someone else is trying to book these seats. Try again shortly.",
    "error.busyRetry": "Someone else is trying to book these seats. Try again in {seconds} seconds.",
    "error.busyRetryOne": "Someone else is trying to book these seats. Try again in 1 second.",
    "error.holdNotPlaced": "Your seats weren’t held. You can try again.",
    "error.holdMaybePlaced": "These seats are held now, possibly by your earlier request. If so, they become available again when that hold runs out.",
    "error.holdUncertain": "We couldn’t tell whether your seats were held. Refresh before trying again.",
    "error.confirmUncertain": "We couldn’t tell whether your booking went through. Retry confirmation.",
    "error.releaseUncertain": "We couldn’t verify the release. Try again.",
    "error.alreadyConfirmed": "This booking was already confirmed.",
    "error.alreadySold": "These seats are already sold.",
    "error.keyReused": "This confirmation key was used for another booking.",
    "error.generic": "Something went wrong. Try again.",
    "error.noScript": "Turn on JavaScript to choose seats."
  };

  const bn = {
    "title.landing": "SeatHold · একটি আসন, একজন ক্রেতা",
    "title.seats": "আসন বেছে নিন · SeatHold",
    "nav.skip": "মূল অংশে যান",
    "nav.label": "প্রধান মেনু",
    "nav.home": "হোম",
    "nav.how": "যেভাবে কাজ করে",
    "nav.api": "API",
    "nav.apiQuickstart": "API দিয়ে শুরু করুন",
    "nav.seatMap": "আসনের মানচিত্র",
    "nav.menu": "মেনু",
    "nav.backHome": "হোমে ফিরুন",
    "brand.portfolioLabel": "ইমরান ইমনের পোর্টফোলিও",
    "lang.label": "ভাষা",
    "theme.toggle": "গাঢ় থিম",
    "footer.label": "ফুটার",
    "footer.descriptor": "সিনিয়র .NET ইঞ্জিনিয়ার",
    "footer.portfolio": "পোর্টফোলিও",
    "footer.about": "পরিচিতি",
    "landing.eyebrow": "ফ্ল্যাশ সেলে আসন বুকিং",
    "landing.title": "একই আসন দুজন চাইলে কে পাবেন?",
    "landing.lead": "দুজনের কাছেই একই আসন খালি দেখাতে পারে। একসঙ্গে ক্লিক করলেও SeatHold-এ একজনই আসনটা ধরে রাখতে পারবেন।",
    "landing.cta": "ডেমো চালিয়ে দেখুন",
    "landing.twoWindows": "দুটো উইন্ডোতে ডেমো খুলে একই আসন ধরে রাখার চেষ্টা করুন।",
    "landing.step1.title": "আসন বেছে নিন",
    "landing.step1.body": "সর্বোচ্চ {max}টি আসন বেছে নিন। তখনও অন্য কেউ সেগুলো বেছে নিতে পারবেন।",
    "landing.step2.body": "আসন ধরে রাখার সময় DynamoDB দেখে নেয় সবগুলো আসন এখনও খালি আছে কি না।",
    "landing.step3.title": "বুকিং নিশ্চিত করুন বা আসন ছেড়ে দিন",
    "landing.step3.body": "সময় শেষ হওয়ার আগেই বুকিং নিশ্চিত করুন। সময় পেরিয়ে গেলে আসনগুলো আবার খালি হয়ে যাবে।",
    "landing.idempotency": "একই idempotency key দিয়ে আবার নিশ্চিত করতে চাইলে আগের অর্ডারটাই পাবেন।",
    "landing.api.map": "ডেমোর আসনের তালিকা JSON আকারে দেখুন।",
    "landing.api.choose": "তালিকা থেকে খালি আসনের আইডি বেছে নিন।",
    "landing.api.create": "আসন ধরে রাখুন",
    "landing.api.confirm": "বুকিং নিশ্চিত করুন",
    "landing.api.confirmHint": "পাওয়া hold ID ব্যবহার করুন। আবার চেষ্টা করলে একই key ব্যবহার করুন।",
    "landing.copy": "কমান্ড কপি করুন",
    "landing.copied": "কপি হয়েছে",
    "landing.copyFailed": "কপি করা যায়নি। লেখাটা বেছে নিয়ে কপি করুন।",
    "about.title": "পরিচিতি",
    "about.body1": "ফ্ল্যাশ সেলে ভিড়ের মধ্যেও কীভাবে ন্যায্যভাবে আসন দেওয়া যায়, তা দেখাতে ইমরান ইমন SeatHold তৈরি করেছেন। প্রতিটি hold একটিমাত্র শর্তসাপেক্ষ লেখা, তাই একই আসন কখনও দুজন ধরে রাখতে পারেন না।",
    "about.body2": "API চলে .NET 10-এ, ডেটা থাকে মেমরিতে অথবা DynamoDB-তে। এই পেজ আর আসনের মানচিত্র ওপরে দেখানো একই পাবলিক endpoint ব্যবহার করে।",
    "about.conditional": "শর্ত মেনে ডেটা লেখা",
    "about.source": "GitHub-এ সোর্স কোড দেখুন",
    "map.demoEvent": "ডেমো ইভেন্ট",
    "map.event": "ইভেন্ট {id}",
    "map.title": "আসন বেছে নিন",
    "map.limit": "সর্বোচ্চ {max}টি আসন বেছে নিন।",
    "map.refresh": "রিফ্রেশ করুন",
    "map.refreshing": "রিফ্রেশ হচ্ছে…",
    "map.updated": "শেষ আপডেট {time}",
    "map.stage": "মঞ্চ",
    "map.row": "{row} সারি",
    "map.availability": "আসনের অবস্থা",
    "map.legend": "চিহ্নের অর্থ",
    "map.loading": "আসনের তালিকা আসছে…",
    "map.swipe": "আরও আসন দেখতে ডানে বা বাঁয়ে সোয়াইপ করুন।",
    "map.keys": "তীরচিহ্নের কী দিয়ে আসন বদলান। বেছে নিতে বা বাদ দিতে Enter বা Space চাপুন।",
    "map.allSold": "সব আসন বিক্রি হয়ে গেছে।",
    "map.allHeld": "এই মুহূর্তে কোনো আসন খালি নেই। একটু পর রিফ্রেশ করুন।",
    "list.summary": "খালি আসনগুলো তালিকা আকারে দেখুন",
    "state.available": "খালি",
    "state.selected": "বেছে নিয়েছেন",
    "state.held": "ধরে রাখা হয়েছে",
    "state.heldOthers": "অন্য কেউ ধরে রেখেছেন",
    "state.heldYou": "আপনি ধরে রেখেছেন",
    "state.sold": "বিক্রি হয়েছে",
    "seat.label": "আসন {id}, {state}",
    "summary.title": "আপনার আসন",
    "summary.empty": "এখনও কোনো আসন বেছে নেননি।",
    "summary.count": "{max}টির মধ্যে {count}টি বেছে নিয়েছেন",
    "summary.view": "আসন দেখুন",
    "summary.hide": "আসনের তালিকা লুকান",
    "summary.remove": "{id} বাদ দিন",
    "summary.clear": "সব বাদ দিন",
    "summary.notHeld": "শুধু বেছে নিলেই আসন ধরে রাখা হয় না।",
    "summary.limit": "{max}টি আসন বেছে নিয়েছেন। আরেকটি নিতে হলে আগে একটি বাদ দিন।",
    "summary.selected": "{id} আসন বেছে নিয়েছেন।",
    "summary.removed": "{id} আসন বাদ দিয়েছেন।",
    "summary.cleared": "সব আসন বাদ দেওয়া হয়েছে।",
    "hold.forMinutes": "{minutes} মিনিটের জন্য ধরে রাখুন",
    "hold.forOneMinute": "১ মিনিটের জন্য ধরে রাখুন",
    "hold.forSeconds": "{seconds} সেকেন্ডের জন্য ধরে রাখুন",
    "hold.holding": "আসন ধরে রাখা হচ্ছে…",
    "hold.title": "আপনার আসন ধরে রাখা হয়েছে",
    "hold.timeLeft": "বাকি সময়",
    "hold.confirmBefore": "সময় শেষ হওয়ার আগেই বুকিং নিশ্চিত করুন।",
    "hold.oneMinute": "আর ১ মিনিট বাকি",
    "hold.secondsLeft": "আর {seconds} সেকেন্ড বাকি",
    "hold.confirm": "বুকিং নিশ্চিত করুন",
    "hold.confirming": "বুকিং নিশ্চিত করা হচ্ছে…",
    "hold.release": "আসন ছেড়ে দিন",
    "hold.releasing": "আসন ছেড়ে দেওয়া হচ্ছে…",
    "hold.released": "আসনগুলো ছেড়ে দেওয়া হয়েছে।",
    "hold.timesUp": "সময় শেষ",
    "hold.expired": "আসন ধরে রাখার সময় শেষ হয়ে গেছে। আবার আসন বেছে নিন।",
    "hold.chooseAgain": "আবার আসন বেছে নিন",
    "hold.retryConfirm": "আবার বুকিং নিশ্চিত করার চেষ্টা করুন",
    "hold.retryRelease": "আবার আসন ছেড়ে দেওয়ার চেষ্টা করুন",
    "receipt.title": "বুকিং নিশ্চিত হয়েছে",
    "receipt.orderId": "অর্ডার আইডি",
    "receipt.copy": "অর্ডার আইডি কপি করুন",
    "receipt.confirmedAt": "বুকিং নিশ্চিত হয়েছে {time} সময়ে",
    "receipt.chooseMore": "আরও আসন বেছে নিন",
    "empty.unavailable": "ইভেন্টটি পাওয়া যাচ্ছে না",
    "empty.checkLink": "লিংকটি দেখে নিন অথবা ডেমো চালিয়ে দেখুন।",
    "empty.invalid": "ইভেন্টের লিংকটি ঠিক নেই।",
    "empty.noSeats": "এই ইভেন্টে এখনও কোনো আসন যোগ করা হয়নি।",
    "empty.demoUnavailable": "এই মুহূর্তে ডেমোটি চালানো যাচ্ছে না।",
    "empty.seedHint": "এই ইভেন্ট তৈরি করতে এভাবে আসন যোগ করুন:",
    "empty.tryAgain": "আবার চেষ্টা করুন",
    "error.loadFailed": "আসনের তালিকা আনা যায়নি।",
    "error.refreshFailed": "রিফ্রেশ করা যায়নি। এর মধ্যে কিছু আসনের অবস্থা বদলে যেতে পারে।",
    "conflict.taken": "এই আসনগুলো আর খালি নেই।",
    "conflict.othersKept": "আপনার বেছে নেওয়া বাকি আসনগুলো তালিকায় আছে।",
    "conflict.noneHeld": "কোনো আসন ধরে রাখা হয়নি।",
    "error.unknownSeats": "কয়েকটি আসন এখন আর তালিকায় নেই। আবার দেখে নিন।",
    "error.badSeats": "বেছে নেওয়া আসনগুলো দেখে আবার চেষ্টা করুন।",
    "error.holdGone": "আসনগুলো আর আপনার জন্য ধরে রাখা নেই।",
    "error.busy": "অন্য কেউ এই আসনগুলো বুক করার চেষ্টা করছেন। একটু পর আবার চেষ্টা করুন।",
    "error.busyRetry": "অন্য কেউ এই আসনগুলো বুক করার চেষ্টা করছেন। {seconds} সেকেন্ড পর আবার চেষ্টা করুন।",
    "error.busyRetryOne": "অন্য কেউ এই আসনগুলো বুক করার চেষ্টা করছেন। ১ সেকেন্ড পর আবার চেষ্টা করুন।",
    "error.holdNotPlaced": "আসনগুলো ধরে রাখা হয়নি। আবার চেষ্টা করতে পারেন।",
    "error.holdMaybePlaced": "এই আসনগুলো এখন ধরে রাখা আছে, হয়তো আপনার আগের অনুরোধেই। তা-ই হলে সেই সময় শেষ হলে আসনগুলো আবার খালি হবে।",
    "error.holdUncertain": "আসনগুলো ধরে রাখা হয়েছে কি না জানা যায়নি। আবার চেষ্টা করার আগে রিফ্রেশ করুন।",
    "error.confirmUncertain": "বুকিং হয়েছে কি না জানা যায়নি। আবার বুকিং নিশ্চিত করার চেষ্টা করুন।",
    "error.releaseUncertain": "আসনগুলো ছাড়া হয়েছে কি না জানা যায়নি। আবার চেষ্টা করুন।",
    "error.alreadyConfirmed": "এই বুকিং আগেই নিশ্চিত হয়েছে।",
    "error.alreadySold": "এই আসনগুলো আগেই বিক্রি হয়ে গেছে।",
    "error.keyReused": "এই key দিয়ে অন্য একটি বুকিং নিশ্চিত করা হয়েছে।",
    "error.generic": "কিছু একটা সমস্যা হয়েছে। আবার চেষ্টা করুন।",
    "error.noScript": "আসন বেছে নিতে JavaScript চালু করুন।"
  };

  const dictionaries = { en, bn };
  const STORAGE_KEY = "ie.locale";

  function readInt(value, fallback) {
    const n = Number.parseInt(value, 10);
    return Number.isFinite(n) && n > 0 ? n : fallback;
  }

  // The server fills these from SeatHoldOptions; the fallbacks are its defaults.
  const body = document.body;
  const config = {
    maxSeats: readInt(body && body.dataset.maxSeats, 10),
    holdSeconds: readInt(body && body.dataset.holdSeconds, 300)
  };

  let locale = "en";
  try {
    if (localStorage.getItem(STORAGE_KEY) === "bn") {
      locale = "bn";
    }
  } catch {}

  const intlLocale = () => (locale === "bn" ? "bn-BD" : "en");

  function num(value, options) {
    return new Intl.NumberFormat(intlLocale(), Object.assign({ useGrouping: false }, options)).format(value);
  }

  function time(date) {
    return new Intl.DateTimeFormat(intlLocale(), { hour: "2-digit", minute: "2-digit", second: "2-digit" }).format(date);
  }

  function holdDuration() {
    const s = config.holdSeconds;
    if (s % 60 !== 0) {
      return t("hold.forSeconds", { seconds: s });
    }
    return s === 60 ? t("hold.forOneMinute") : t("hold.forMinutes", { minutes: s / 60 });
  }

  function t(key, params) {
    if (key === "hold.duration") {
      return holdDuration();
    }
    const text = dictionaries[locale][key] ?? en[key] ?? key;
    const values = Object.assign({ max: config.maxSeats }, params);
    return text.replace(/\{(\w+)\}/g, (match, name) => {
      if (!(name in values)) {
        return match;
      }
      const value = values[name];
      return typeof value === "number" ? num(value) : String(value);
    });
  }

  function argsOf(el) {
    if (!el.dataset.i18nArgs) {
      return undefined;
    }
    try {
      return JSON.parse(el.dataset.i18nArgs);
    } catch {
      return undefined;
    }
  }

  function apply(root) {
    const scope = root || document;
    document.documentElement.lang = locale;
    scope.querySelectorAll("[data-i18n]").forEach(el => {
      el.textContent = t(el.dataset.i18n, argsOf(el));
    });
    scope.querySelectorAll("[data-i18n-aria-label]").forEach(el => {
      el.setAttribute("aria-label", t(el.dataset.i18nAriaLabel, argsOf(el)));
    });
  }

  // Sets translated text now and remembers the key so a language switch re-renders it.
  function setText(el, key, params) {
    el.dataset.i18n = key;
    if (params) {
      el.dataset.i18nArgs = JSON.stringify(params);
    } else {
      delete el.dataset.i18nArgs;
    }
    el.textContent = t(key, params);
  }

  function setLocale(next) {
    locale = next === "bn" ? "bn" : "en";
    try {
      localStorage.setItem(STORAGE_KEY, locale);
    } catch {}
    apply();
    document.dispatchEvent(new CustomEvent("seathold:locale", { detail: { locale } }));
  }

  window.SeatHoldI18n = {
    t,
    apply,
    setText,
    setLocale,
    num,
    time,
    config,
    get locale() {
      return locale;
    }
  };

  apply();
})();
