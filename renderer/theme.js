// Theme (dark / light / follow Windows) and Windows accent color, applied before the first paint.
// The theme setting lives in config.settings.theme and the accent comes from the host (state.accent);
// app.js mirrors both in localStorage for this script.
const Theme = (() => {
  const media = window.matchMedia('(prefers-color-scheme: dark)');
  const read = (k) => { try { return localStorage.getItem(k); } catch { return null; } };
  const write = (k, v) => { try { if (v) localStorage.setItem(k, v); else localStorage.removeItem(k); } catch { /* ignored */ } };
  let pref = read('theme') || 'system';
  let accent = read('accent');
  const resolved = () => (pref === 'dark' || pref === 'light' ? pref : media.matches ? 'dark' : 'light');

  // --- color math on "#rrggbb"
  const rgb = (h) => [1, 3, 5].map((i) => parseInt(h.slice(i, i + 2), 16));
  const hex = (c) => '#' + c.map((v) => Math.round(Math.max(0, Math.min(255, v))).toString(16).padStart(2, '0')).join('');
  const mix = (a, b, t) => { const x = rgb(a), y = rgb(b); return hex(x.map((v, i) => v + (y[i] - v) * t)); };
  const lum = (h) => { const [r, g, b] = rgb(h).map((v) => { v /= 255; return v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; }); return 0.2126 * r + 0.7152 * g + 0.0722 * b; };
  const contrast = (a, b) => { const [x, y] = [lum(a), lum(b)].sort((p, q) => q - p); return (x + 0.05) / (y + 0.05); };
  /** Moves a color toward black or white until it reaches the contrast ratio with the background. */
  function readable(c, bg, ratio) {
    const to = lum(bg) > 0.4 ? '#000000' : '#ffffff';
    for (let t = 0; t <= 1; t += 0.05) { const m = mix(c, to, t); if (contrast(m, bg) >= ratio) return m; }
    return to;
  }

  // CSS variables derived from the accent (like Windows: lighter shades in dark mode, darker in light mode)
  const VARS = ['--accent', '--accent-hover', '--accent-text', '--accent-soft', '--on-accent', '--seg-primary', '--mon-primary'];
  function applyAccent(theme) {
    const st = document.documentElement.style;
    if (!/^#[0-9a-f]{6}$/i.test(accent || '')) { for (const v of VARS) st.removeProperty(v); return; }
    const dark = theme === 'dark';
    const bg = dark ? '#1c1c20' : '#ffffff';
    const fill = dark ? mix(accent, '#ffffff', 0.3) : readable(accent, '#ffffff', 3);
    const on = contrast(fill, '#ffffff') >= 3 ? '#ffffff' : '#111113';
    const [r, g, b] = rgb(accent);
    st.setProperty('--accent', fill);
    st.setProperty('--accent-hover', mix(fill, dark ? '#ffffff' : '#000000', 0.14));
    st.setProperty('--accent-text', readable(dark ? mix(accent, '#ffffff', 0.45) : accent, bg, 4.5));
    st.setProperty('--accent-soft', `rgba(${r}, ${g}, ${b}, ${dark ? 0.2 : 0.12})`);
    st.setProperty('--on-accent', on);
    st.setProperty('--seg-primary', fill);
    st.setProperty('--mon-primary', mix(dark ? '#24232b' : '#ffffff', accent, dark ? 0.22 : 0.12));
  }

  function apply() {
    const r = resolved();
    document.documentElement.dataset.theme = r;
    applyAccent(r);
    if (window.api && window.api.windowTheme) window.api.windowTheme(r === 'dark', pref).catch(() => {});
  }
  media.addEventListener('change', () => { if (pref === 'system') apply(); });
  apply();
  return {
    get pref() { return pref; },
    set(p) {
      pref = ['dark', 'light'].includes(p) ? p : 'system';
      write('theme', pref);
      apply();
    },
    /** Windows accent color "#rrggbb" (null = the app's violet). */
    setAccent(c) {
      c = c || null;
      if (c === accent) return;
      accent = c;
      write('accent', c);
      applyAccent(resolved());
    },
  };
})();
