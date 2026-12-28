// Theme toggle from BRAND.md section 13. The inline head script has already
// set data-theme before the stylesheet loaded.
(() => {
  "use strict";

  const root = document.documentElement;
  const toggle = document.getElementById("theme-toggle");
  if (!toggle) {
    return;
  }

  const systemTheme = window.matchMedia("(prefers-color-scheme: dark)");

  let explicitTheme = null;

  try {
    const stored = localStorage.getItem("ie.theme");

    if (stored === "light" || stored === "dark") {
      explicitTheme = stored;
    }
  } catch {}

  function applyTheme(theme) {
    root.dataset.theme = theme;

    toggle.setAttribute("aria-pressed", String(theme === "dark"));

    const icon = toggle.querySelector("svg");

    if (icon) {
      icon.innerHTML = theme === "dark"
        ? `<circle cx="12" cy="12" r="4"/>
           <path d="M12 2V4M12 20V22M2 12H4M20 12H22
                    M5 5L6.5 6.5M17.5 17.5L19 19
                    M5 19L6.5 17.5M17.5 6.5L19 5"/>`
        : `<path d="M20.5 14.5A9 9 0 0 1 9.5 3.5
                    A9 9 0 1 0 20.5 14.5Z"/>`;
    }
  }

  applyTheme(root.dataset.theme === "dark" ? "dark" : "light");

  toggle.addEventListener("click", () => {
    explicitTheme = root.dataset.theme === "dark" ? "light" : "dark";

    applyTheme(explicitTheme);

    try {
      localStorage.setItem("ie.theme", explicitTheme);
    } catch {}
  });

  systemTheme.addEventListener("change", event => {
    if (!explicitTheme) {
      applyTheme(event.matches ? "dark" : "light");
    }
  });
})();
