// Wiki: Suche über alle Seiten, „Auf dieser Seite“ mitlaufend, Kopieren-Knopf an Befehlen.
// Ohne Server lauffähig: Der Suchindex kommt als Skript (wiki/search-index.js), nicht per fetch.
(() => {
  'use strict';

  // ---------- Suche ----------
  const input = document.querySelector('#wiki-search-input');
  const list = document.querySelector('#wiki-search-results');
  const index = window.WIKI_INDEX || [];
  let hits = [];
  let active = -1;

  const norm = (s) => s.toLowerCase();
  const escapeHtml = (s) => s.replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
  const mark = (text, terms) => {
    let out = escapeHtml(text);
    for (const t of terms) {
      const re = new RegExp('(' + t.replace(/[.*+?^${}()|[\]\\]/g, '\\$&') + ')', 'gi');
      out = out.replace(re, '<mark>$1</mark>');
    }
    return out;
  };
  const snippet = (text, terms) => {
    const lower = norm(text);
    let at = -1;
    for (const t of terms) { at = lower.indexOf(t); if (at >= 0) break; }
    if (at < 0) return text.slice(0, 120) + (text.length > 120 ? ' …' : '');
    const start = Math.max(0, at - 50);
    return (start > 0 ? '… ' : '') + text.slice(start, start + 140) + (start + 140 < text.length ? ' …' : '');
  };

  const search = (query) => {
    const terms = norm(query).split(/\s+/).filter((t) => t.length > 1);
    if (!terms.length) return [];
    return index
      .map((s) => {
        const title = norm(s.title), heading = norm(s.heading), text = norm(s.text);
        let score = 0;
        for (const t of terms) {
          const inTitle = title.includes(t), inHeading = heading.includes(t), inText = text.includes(t);
          if (!inTitle && !inHeading && !inText) return null; // alle Wörter müssen vorkommen
          score += (inTitle ? 6 : 0) + (inHeading ? 4 : 0) + (inText ? 1 : 0);
        }
        return { s, score, terms };
      })
      .filter(Boolean)
      .sort((a, b) => b.score - a.score)
      .slice(0, 8);
  };

  const close = () => {
    list.hidden = true;
    input.setAttribute('aria-expanded', 'false');
    active = -1;
  };

  const render = () => {
    if (!input.value.trim()) { close(); return; }
    list.innerHTML = hits.length
      ? hits.map(({ s, terms }, n) =>
          `<li role="option" id="hit-${n}"><a href="${s.page}${s.anchor ? '#' + s.anchor : ''}">` +
          `<b>${mark(s.heading || s.title, terms)}</b>` +
          `<small>${escapeHtml(s.heading ? s.title : 'Seite')}</small>` +
          `<span>${mark(snippet(s.text, terms), terms)}</span></a></li>`).join('')
      : '<li class="none">Nichts gefunden. Versuch ein anderes Wort.</li>';
    list.hidden = false;
    input.setAttribute('aria-expanded', 'true');
  };

  const setActive = (n) => {
    const items = list.querySelectorAll('li[role="option"]');
    if (!items.length) return;
    active = (n + items.length) % items.length;
    items.forEach((li, k) => li.classList.toggle('active', k === active));
    input.setAttribute('aria-activedescendant', items[active].id);
    items[active].scrollIntoView({ block: 'nearest' });
  };

  if (input && list) {
    input.addEventListener('input', () => { hits = search(input.value); active = -1; render(); });
    input.addEventListener('focus', () => { if (input.value.trim()) render(); });
    input.addEventListener('keydown', (e) => {
      if (e.key === 'ArrowDown') { e.preventDefault(); setActive(active + 1); }
      else if (e.key === 'ArrowUp') { e.preventDefault(); setActive(active - 1); }
      else if (e.key === 'Enter') {
        const target = list.querySelectorAll('li[role="option"] a')[Math.max(active, 0)];
        if (target) { e.preventDefault(); window.location.href = target.href; close(); }
      } else if (e.key === 'Escape') { input.value = ''; close(); }
    });
    document.addEventListener('click', (e) => { if (!e.target.closest('.wiki-search')) close(); });
    document.addEventListener('keydown', (e) => {
      if (e.key === '/' && !/^(INPUT|TEXTAREA)$/.test(document.activeElement.tagName)) { e.preventDefault(); input.focus(); }
    });
  }

  // ---------- „Auf dieser Seite“: aktuellen Abschnitt markieren ----------
  const tocLinks = [...document.querySelectorAll('.wiki-toc a')];
  if (tocLinks.length && 'IntersectionObserver' in window) {
    const byId = new Map(tocLinks.map((a) => [decodeURIComponent(a.hash.slice(1)), a]));
    const visible = new Set();
    const update = () => {
      const first = [...byId.keys()].find((id) => visible.has(id));
      if (!first) return;
      tocLinks.forEach((a) => a.removeAttribute('aria-current'));
      byId.get(first).setAttribute('aria-current', 'true');
    };
    const observer = new IntersectionObserver((entries) => {
      entries.forEach((e) => (e.isIntersecting ? visible.add(e.target.id) : visible.delete(e.target.id)));
      update();
    }, { rootMargin: '-80px 0px -60% 0px' });
    byId.forEach((_, id) => { const el = document.getElementById(id); if (el) observer.observe(el); });
  }

  // ---------- Umschalter (Linux / Windows, PostgreSQL / SQL Server) ----------
  // Umschalter mit denselben Möglichkeiten schalten gemeinsam; die Wahl gilt auch auf den anderen Seiten.
  const tabsets = [...document.querySelectorAll('.os-tabs')];
  if (tabsets.length) {
    const kinds = (set) => [...set.querySelectorAll('.os-panel')].map((p) => p.dataset.os);
    const keyOf = (set) => 'itdesk-wiki-tab:' + kinds(set).sort().join('|');
    const load = (key) => { try { return localStorage.getItem(key); } catch { return null; } };
    const save = (key, v) => { try { localStorage.setItem(key, v); } catch { /* Datei direkt geöffnet oder Speicher gesperrt */ } };
    const platform = navigator.userAgentData?.platform || navigator.platform || '';
    const guess = /win/i.test(platform) ? 'windows' : /mac/i.test(platform) ? 'macos' : 'linux';
    const select = (set, os) => {
      set.querySelectorAll('[role="tab"]').forEach((b) => {
        const on = b.dataset.os === os;
        b.setAttribute('aria-selected', String(on));
        b.tabIndex = on ? 0 : -1;
      });
      set.querySelectorAll('.os-panel').forEach((p) => { p.hidden = p.dataset.os !== os; });
    };
    const choose = (key, os) => {
      tabsets.filter((s) => keyOf(s) === key).forEach((s) => select(s, os));
      save(key, os);
    };
    document.documentElement.classList.add('os-js');
    tabsets.forEach((set) => {
      const key = keyOf(set);
      const options = kinds(set);
      const stored = load(key);
      select(set, options.includes(stored) ? stored : options.includes(guess) ? guess : options[0]);
      const tabs = [...set.querySelectorAll('[role="tab"]')];
      tabs.forEach((b, n) => {
        b.addEventListener('click', () => {
          const top = b.getBoundingClientRect().top;
          choose(key, b.dataset.os);
          // Inhalt springt beim Umschalten nicht weg: Der Knopf bleibt an derselben Stelle.
          window.scrollBy(0, b.getBoundingClientRect().top - top);
        });
        b.addEventListener('keydown', (e) => {
          const step = e.key === 'ArrowRight' ? 1 : e.key === 'ArrowLeft' ? -1 : 0;
          if (!step) return;
          const next = tabs[(n + step + tabs.length) % tabs.length];
          choose(key, next.dataset.os);
          next.focus();
        });
      });
    });
  }

  // ---------- Versionswahl ----------
  // Ohne JavaScript bleibt alles auf der aktuellen Version. Die Wahl gilt nur für diese Seite.
  const versionSelect = document.querySelector('#wiki-version');
  if (versionSelect) {
    const linked = [...document.querySelectorAll('[data-version-href]')];
    versionSelect.addEventListener('change', () => {
      const v = versionSelect.value;
      if (!/^\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?$/.test(v)) return;
      document.querySelectorAll('.wiki-article .v').forEach((el) => { el.textContent = v; });
      linked.forEach((a) => { a.href = a.dataset.versionHref.replace(/<version>/g, v); });
      document.documentElement.classList.toggle('older-version', versionSelect.selectedIndex > 0);
    });
  }

  // ---------- Befehle kopieren ----------
  if (navigator.clipboard) {
    document.querySelectorAll('.wiki-article pre').forEach((pre) => {
      const button = document.createElement('button');
      button.type = 'button';
      button.className = 'copy';
      button.textContent = 'Kopieren';
      button.addEventListener('click', async () => {
        try {
          await navigator.clipboard.writeText(pre.querySelector('code').innerText);
          button.textContent = 'Kopiert';
        } catch { button.textContent = 'Nicht möglich'; }
        setTimeout(() => { button.textContent = 'Kopieren'; }, 1600);
      });
      pre.appendChild(button);
    });
  }
})();
