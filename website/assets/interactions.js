(() => {
  'use strict';
  const menu = document.querySelector('.menu-toggle');
  const nav = document.querySelector('#main-nav');
  const mobile = window.matchMedia('(max-width: 960px)');
  const setMenu = (open) => {
    menu.setAttribute('aria-expanded', String(open));
    nav.hidden = mobile.matches && !open;
  };
  menu.hidden = false;
  setMenu(false);
  mobile.addEventListener('change', () => setMenu(false));
  menu.addEventListener('click', () => setMenu(menu.getAttribute('aria-expanded') !== 'true'));
  nav.addEventListener('click', (event) => {
    if (event.target.closest('a')) setMenu(false);
  });
  document.addEventListener('keydown', (event) => {
    if (event.key === 'Escape' && mobile.matches && menu.getAttribute('aria-expanded') === 'true') {
      setMenu(false);
      menu.focus();
    }
  });

  // Unterseiten (Wiki) haben nur das Menü, keine Produktansicht.
  if (!document.querySelector('.view-switch')) return;

  const views = {
    hauptfenster: { caption: '01 / Deine Verbindungen, nach Kunden und Geräten geordnet.', alt: 'IT-Desk-Hauptfenster: Kunden und Server im Ordnerbaum, Verbindungen in der Übersicht' },
    terminal: { caption: '02 / Eine SSH-Sitzung, direkt im selben Arbeitsplatz.', alt: 'SSH-Terminal direkt als Tab in IT-Desk mit farbiger Befehlsausgabe' },
    hell: { caption: '03 / Dieselben Werkzeuge. Eine andere Ansicht.', alt: 'IT-Desk im hellen Design mit Ordnerbaum und Verbindungsübersicht' }
  };
  const switcher = document.querySelector('.view-switch');
  const product = document.querySelector('#product-image');
  const caption = document.querySelector('#product-caption');
  const frame = document.querySelector('.product-frame');
  let viewRequest = 0;
  switcher.hidden = false;
  switcher.addEventListener('click', async (event) => {
    const button = event.target.closest('button[data-view]');
    if (!button) return;
    if (button.getAttribute('aria-pressed') === 'true') {
      viewRequest++;
      frame.removeAttribute('aria-busy');
      caption.textContent = views[button.dataset.view].caption;
      return;
    }
    const view = views[button.dataset.view];
    if (!view) return;
    const request = ++viewRequest;
    const source = `assets/screenshots/${button.dataset.view}.webp`;
    const preload = new Image();
    preload.src = source;
    frame.setAttribute('aria-busy', 'true');
    try {
      await preload.decode();
      if (request !== viewRequest) return;
      product.src = source;
      product.alt = view.alt;
      caption.textContent = view.caption;
      switcher.querySelectorAll('button').forEach((item) => item.setAttribute('aria-pressed', String(item === button)));
      frame.classList.remove('changing');
      requestAnimationFrame(() => frame.classList.add('changing'));
    } catch {
      if (request === viewRequest) caption.textContent = 'Die Ansicht konnte nicht geladen werden. Bitte erneut versuchen.';
    } finally {
      if (request === viewRequest) frame.removeAttribute('aria-busy');
    }
  });
  frame.addEventListener('animationend', () => frame.classList.remove('changing'));

  // Full-resolution inspection keeps desktop screenshots useful on small screens.
  const dialog = document.querySelector('.image-dialog');
  const expand = document.querySelector('.expand-view');
  const enlarged = document.querySelector('#dialog-image');
  if (typeof dialog.showModal === 'function') {
    expand.hidden = false;
    expand.addEventListener('click', () => {
      enlarged.src = product.src;
      enlarged.alt = product.alt;
      dialog.showModal();
    });
    document.querySelector('.close-view').addEventListener('click', () => dialog.close());
    dialog.addEventListener('close', () => expand.focus());
  }

  // Every example field belongs to the same encrypted record. This is not a
  // crypto implementation: the illustration never asks visitors for real data.
  const fields = {
    name: { value: 'alpha-dc01', label: 'Name des Eintrags', text: 'Der Name steckt gemeinsam mit Host, Benutzer und Passwort im verschlüsselten Datensatz.' },
    host: { value: '10.20.0.11', label: 'Host-Adresse', text: 'Auch die Host-Adresse bleibt verschlüsselt. Sie steckt im selben Datensatz wie die übrigen Zugangsdaten.' },
    user: { value: 'ALPHA\\admin', label: 'Benutzer an der Gegenstelle', text: 'Der Benutzername der Verbindung wird mitverschlüsselt. Die Anmeldenamen der Team-Benutzer sieht der Datenbankbetreiber hingegen.' }
  };
  const fieldControls = document.querySelector('.vault-fields');
  const vault = document.querySelector('.vault-demo');
  fieldControls.hidden = false;
  fieldControls.addEventListener('click', (event) => {
    const button = event.target.closest('button[data-field]');
    if (!button || !fields[button.dataset.field]) return;
    const field = fields[button.dataset.field];
    document.querySelector('#vault-value').textContent = field.value;
    document.querySelector('#vault-field-label').textContent = field.label;
    document.querySelector('#vault-explanation').textContent = field.text;
    fieldControls.querySelectorAll('button').forEach((item) => item.setAttribute('aria-pressed', String(item === button)));
    vault.classList.remove('changing');
    requestAnimationFrame(() => vault.classList.add('changing'));
  });
  vault.addEventListener('animationend', (event) => {
    if (event.target.matches('.vault-destination code')) vault.classList.remove('changing');
  });

  if (!('IntersectionObserver' in window)) return;
  const motion = window.matchMedia('(prefers-reduced-motion: reduce)');
  const reveals = [...document.querySelectorAll('section:not(.workspace) h2, section .intro, .gallery figure, .features > div, .vault-demo, .modules, .road > div, .manifest, .faq, .security-principles > div')];
  const revealObserver = new IntersectionObserver((entries) => {
    entries.forEach((entry) => {
      if (!entry.isIntersecting) return;
      entry.target.classList.add('visible');
      revealObserver.unobserve(entry.target);
    });
  }, { threshold: 0.06 });
  if (!motion.matches) reveals.forEach((element) => {
    element.classList.add('reveal');
    revealObserver.observe(element);
  });
  motion.addEventListener('change', () => {
    if (motion.matches) {
      revealObserver.disconnect();
      reveals.forEach((element) => element.classList.add('visible'));
    }
  });
  // Keyboard navigation must never land on visually hidden content.
  document.addEventListener('focusin', (event) => {
    const reveal = event.target.closest('.reveal');
    if (reveal) reveal.classList.add('visible');
  });
  const links = [...nav.querySelectorAll('a[href^="#"]')];
  const sectionObserver = new IntersectionObserver((entries) => {
    entries.forEach((entry) => {
      if (!entry.isIntersecting) return;
      links.forEach((link) => {
        if (link.hash === '#' + entry.target.id) link.setAttribute('aria-current', 'location');
        else link.removeAttribute('aria-current');
      });
    });
  }, { rootMargin: '-15% 0px -65% 0px' });
  document.querySelectorAll('main section[id]').forEach((section) => sectionObserver.observe(section));
  const backTop = document.querySelector('.back-top');
  new IntersectionObserver(([entry]) => {
    backTop.hidden = entry.isIntersecting;
    if (entry.isIntersecting) links.forEach((link) => link.removeAttribute('aria-current'));
  }).observe(document.querySelector('.hero'));
})();
