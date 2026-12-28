// Shared shell behavior: mobile menu, language select, footer year, copy buttons.
(() => {
  "use strict";

  const i18n = window.SeatHoldI18n;

  // Mobile menu: data-open plus aria-expanded; Escape closes and returns focus.
  const menuButton = document.querySelector(".menu-toggle");
  const nav = document.getElementById("primary-nav");
  if (menuButton && nav) {
    const setOpen = open => {
      nav.dataset.open = String(open);
      menuButton.setAttribute("aria-expanded", String(open));
    };
    menuButton.addEventListener("click", () => setOpen(nav.dataset.open !== "true"));
    document.addEventListener("keydown", event => {
      if (event.key === "Escape" && nav.dataset.open === "true") {
        setOpen(false);
        menuButton.focus();
      }
    });
    nav.addEventListener("click", event => {
      if (event.target.closest("a")) {
        setOpen(false);
      }
    });
  }

  // Language select.
  const language = document.getElementById("language");
  if (language && i18n) {
    language.value = i18n.locale;
    language.addEventListener("change", () => i18n.setLocale(language.value));
  }

  // Footer year from the runtime clock.
  const year = new Date().getFullYear();
  document.querySelectorAll("[data-year]").forEach(el => {
    el.textContent = String(year);
  });

  // Quickstart commands use the current origin.
  document.querySelectorAll("[data-origin]").forEach(el => {
    el.textContent = window.location.origin;
  });

  // Copy buttons: data-copy names the element whose text is copied.
  const copyStatus = document.getElementById("copy-status");
  document.querySelectorAll("[data-copy]").forEach(button => {
    button.addEventListener("click", async () => {
      const source = document.getElementById(button.dataset.copy);
      if (!source || !i18n) {
        return;
      }
      let message;
      try {
        await navigator.clipboard.writeText(source.textContent);
        message = i18n.t("landing.copied");
      } catch {
        message = i18n.t("landing.copyFailed");
      }
      button.textContent = message;
      if (copyStatus) {
        copyStatus.textContent = message;
      }
      window.setTimeout(() => {
        button.textContent = i18n.t(button.dataset.i18n || "landing.copy");
      }, 2000);
    });
  });
})();
