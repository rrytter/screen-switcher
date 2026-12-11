// Theme (dark / light / follow Windows), applied before the first paint.
// The setting lives in config.settings.theme; app.js mirrors it in localStorage for this script.
const Theme = (() => {
  const media = window.matchMedia('(prefers-color-scheme: dark)');
  let pref = 'system';
  try { pref = localStorage.getItem('theme') || 'system'; } catch { /* no storage: system */ }
  const resolved = () => (pref === 'dark' || pref === 'light' ? pref : media.matches ? 'dark' : 'light');
  function apply() {
    const r = resolved();
    document.documentElement.dataset.theme = r;
    if (window.api && window.api.windowTheme) window.api.windowTheme(r === 'dark', pref).catch(() => {});
  }
  media.addEventListener('change', () => { if (pref === 'system') apply(); });
  apply();
  return {
    get pref() { return pref; },
    set(p) {
      pref = ['dark', 'light'].includes(p) ? p : 'system';
      try { localStorage.setItem('theme', pref); } catch { /* ignored */ }
      apply();
    },
  };
})();
