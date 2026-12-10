/* Dependency-free logic checks. This is a DOM mock, not a rendered-browser test. */
'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname, '../assets/interactions.js'), 'utf8');

class Element {
  constructor(tag = 'div', attrs = {}) {
    this.tag = tag;
    this.attrs = { ...attrs };
    this.dataset = {};
    this.hidden = false;
    this.textContent = '';
    this.children = [];
    this.events = new Map();
    this.classes = new Set();
    this.classList = {
      add: (...names) => names.forEach(name => this.classes.add(name)),
      remove: (...names) => names.forEach(name => this.classes.delete(name)),
      contains: name => this.classes.has(name)
    };
  }
  append(child) { child.parent = this; this.children.push(child); return child; }
  getAttribute(name) { return this.attrs[name] ?? null; }
  setAttribute(name, value) { this.attrs[name] = String(value); }
  removeAttribute(name) { delete this.attrs[name]; }
  addEventListener(name, callback) {
    if (!this.events.has(name)) this.events.set(name, []);
    this.events.get(name).push(callback);
  }
  async emit(name, event = {}) {
    for (const callback of this.events.get(name) ?? []) {
      await callback({ target: this, ...event });
    }
  }
  matches(selector) {
    if (selector === 'button') return this.tag === 'button';
    if (selector === 'a') return this.tag === 'a';
    if (selector === 'button[data-view]') return this.tag === 'button' && 'view' in this.dataset;
    if (selector === 'button[data-field]') return this.tag === 'button' && 'field' in this.dataset;
    if (selector === 'a[href^="#"]') return this.tag === 'a' && this.hash?.startsWith('#');
    if (selector === '.vault-destination code') return this.tag === 'code' && this.parent?.classes.has('vault-destination');
    if (/^\.[\w-]+$/.test(selector)) return this.classes.has(selector.slice(1));
    throw new Error(`Unsupported element selector: ${selector}`);
  }
  closest(selector) {
    for (let node = this; node; node = node.parent) if (node.matches(selector)) return node;
    return null;
  }
  querySelectorAll(selector) {
    return this.children.flatMap(child => [
      ...(child.matches(selector) ? [child] : []), ...child.querySelectorAll(selector)
    ]);
  }
  focus() { this.focused = true; }
}

function setup({ reducedMotion = false, observerSupport = true, dialogSupport = true } = {}) {
  const document = new Element();
  const names = [
    '.menu-toggle', '#main-nav', '.view-switch', '#product-image', '#product-caption',
    '.product-frame', '.image-dialog', '.expand-view', '#dialog-image', '.close-view',
    '.vault-fields', '.vault-demo', '#vault-value', '#vault-field-label', '#vault-explanation',
    '.back-top', '.hero'
  ];
  const elements = Object.fromEntries(names.map(name => [name, new Element()]));
  document.querySelector = selector => {
    assert.ok(elements[selector], `Known DOM selector: ${selector}`);
    return elements[selector];
  };
  const get = selector => elements[selector];
  for (const selector of ['.menu-toggle', '.view-switch', '.expand-view', '.vault-fields', '.back-top']) get(selector).hidden = true;
  get('#product-image').src = 'assets/screenshots/hauptfenster.webp';
  get('#product-image').alt = 'Initial overview';
  get('#product-caption').textContent = 'Initial overview caption';
  const buttons = ['hauptfenster', 'terminal', 'hell'].map((view, index) => {
    const button = new Element('button', { 'aria-pressed': index === 0 ? 'true' : 'false' });
    button.dataset.view = view;
    button.append(new Element('span'));
    return get('.view-switch').append(button);
  });
  const fields = ['name', 'host', 'user'].map((field, index) => {
    const button = new Element('button', { 'aria-pressed': index === 0 ? 'true' : 'false' });
    button.dataset.field = field;
    return get('.vault-fields').append(button);
  });
  const links = ['sicherheit', 'funktionen'].map(id => {
    const link = new Element('a'); link.hash = `#${id}`; return get('#main-nav').append(link);
  });
  const sections = links.map(link => { const section = new Element('section'); section.id = link.hash.slice(1); return section; });
  const reveals = [new Element(), new Element()];
  document.querySelectorAll = selector => {
    if (selector === 'main section[id]') return sections;
    assert.ok(selector.startsWith('section:not(.workspace) h2,'));
    return reveals;
  };
  const mobile = new Element(); mobile.matches = true;
  const motion = new Element(); motion.matches = reducedMotion;
  const matchMedia = query => {
    if (query === '(max-width: 960px)') return mobile;
    assert.equal(query, '(prefers-reduced-motion: reduce)'); return motion;
  };
  const images = [];
  class ImageMock {
    decode() { return new Promise((resolve, reject) => images.push({ resolve, reject, src: this.src })); }
  }
  const observers = [];
  class Observer {
    constructor(callback, options) { this.callback = callback; this.options = options; this.targets = new Set(); observers.push(this); }
    observe(target) { assert.ok(target); this.targets.add(target); }
    unobserve(target) { this.targets.delete(target); }
    disconnect() { this.targets.clear(); }
  }
  if (dialogSupport) {
    get('.image-dialog').showModal = () => { get('.image-dialog').open = true; };
    get('.image-dialog').close = () => {
      get('.image-dialog').open = false;
      return get('.image-dialog').emit('close');
    };
  }
  const window = { matchMedia };
  if (observerSupport) window.IntersectionObserver = Observer;
  vm.runInNewContext(source, {
    document, window, Image: ImageMock, IntersectionObserver: Observer,
    requestAnimationFrame: callback => callback()
  }, { filename: 'assets/interactions.js' });
  return { document, get, buttons, fields, links, sections, reveals, mobile, motion, images, observers };
}

async function checkNavigation() {
  const h = setup();
  assert.equal(h.get('.menu-toggle').hidden, false);
  assert.equal(h.get('#main-nav').hidden, true);
  await h.get('.menu-toggle').emit('click');
  assert.equal(h.get('#main-nav').hidden, false);
  assert.equal(h.get('.menu-toggle').getAttribute('aria-expanded'), 'true');
  await h.document.emit('keydown', { key: 'Escape' });
  assert.equal(h.get('#main-nav').hidden, true);
  assert.equal(h.get('.menu-toggle').focused, true);
  await h.get('.menu-toggle').emit('click');
  await h.get('#main-nav').emit('click', { target: h.links[0] });
  assert.equal(h.get('#main-nav').hidden, true);
  h.mobile.matches = false; await h.mobile.emit('change');
  assert.equal(h.get('#main-nav').hidden, false);
  h.mobile.matches = true; await h.mobile.emit('change');
  assert.equal(h.get('#main-nav').hidden, true);
}

async function checkViews() {
  const h = setup();
  const click = index => h.get('.view-switch').emit('click', { target: h.buttons[index].children[0] });
  const first = click(1);
  assert.equal(h.get('.product-frame').getAttribute('aria-busy'), 'true');
  assert.ok(h.get('#product-image').src.endsWith('hauptfenster.webp'), 'Keep current image while loading');
  h.images.shift().resolve(); await first;
  assert.ok(h.get('#product-image').src.endsWith('terminal.webp'));
  assert.match(h.get('#product-image').alt, /SSH/);
  assert.equal(h.buttons.filter(b => b.getAttribute('aria-pressed') === 'true').length, 1);
  assert.equal(h.buttons[1].getAttribute('aria-pressed'), 'true');
  assert.equal(h.get('.product-frame').getAttribute('aria-busy'), null);
  const older = click(0); const newer = click(2);
  const oldImage = h.images.shift(); const newImage = h.images.shift();
  newImage.resolve(); await newer; oldImage.resolve(); await older;
  assert.ok(h.get('#product-image').src.endsWith('hell.webp'), 'Latest selection wins out-of-order decode');
  const cancelled = click(0); await click(2); h.images.shift().resolve(); await cancelled;
  assert.ok(h.get('#product-image').src.endsWith('hell.webp'), 'Selecting current image cancels pending request');
  const failed = click(1); h.images.shift().reject(new Error('Network failed')); await failed;
  assert.match(h.get('#product-caption').textContent, /erneut versuchen/);
  assert.ok(h.get('#product-image').src.endsWith('hell.webp'), 'Failure preserves last good image');
  assert.equal(h.get('.product-frame').getAttribute('aria-busy'), null);
  await click(2); assert.doesNotMatch(h.get('#product-caption').textContent, /erneut versuchen/);
  const staleFailure = click(0); const success = click(1);
  const stale = h.images.shift(); h.images.shift().resolve(); await success;
  stale.reject(new Error('Old request failed')); await staleFailure;
  assert.match(h.get('#product-caption').textContent, /SSH/);
  await h.get('.product-frame').emit('animationend');
  assert.equal(h.get('.product-frame').classes.has('changing'), false);
  return h;
}

async function checkDialogAndFields() {
  const h = await checkViews();
  await h.get('.expand-view').emit('click');
  assert.equal(h.get('.image-dialog').open, true);
  assert.equal(h.get('#dialog-image').src, h.get('#product-image').src);
  assert.equal(h.get('#dialog-image').alt, h.get('#product-image').alt);
  await h.get('.close-view').emit('click');
  assert.equal(h.get('.image-dialog').open, false);
  assert.equal(h.get('.expand-view').focused, true);
  const expected = ['alpha-dc01', '10.20.0.11', 'ALPHA\\admin'];
  for (let index = 0; index < h.fields.length; index++) {
    await h.get('.vault-fields').emit('click', { target: h.fields[index] });
    assert.equal(h.get('#vault-value').textContent, expected[index]);
    assert.equal(h.fields.filter(b => b.getAttribute('aria-pressed') === 'true').length, 1);
    assert.equal(h.fields[index].getAttribute('aria-pressed'), 'true');
    assert.ok(h.get('#vault-field-label').textContent.length > 0);
    if (index === 2) assert.match(h.get('#vault-explanation').textContent, /Team-Benutzer sieht/);
    if (index === 0) assert.doesNotMatch(h.get('#vault-explanation').textContent, /Ordnernamen/);
  }
  assert.equal(setup({ dialogSupport: false }).get('.expand-view').hidden, true);
}

async function checkMotionAndObservers() {
  const h = setup();
  assert.ok(h.reveals.every(element => element.classes.has('reveal')));
  h.observers[0].callback([{ target: h.reveals[0], isIntersecting: true }]);
  assert.ok(h.reveals[0].classes.has('visible'));
  assert.equal(h.observers[0].targets.has(h.reveals[0]), false);
  const focusable = h.reveals[1].append(new Element('button'));
  await h.document.emit('focusin', { target: focusable });
  assert.ok(h.reveals[1].classes.has('visible'));
  h.motion.matches = true; await h.motion.emit('change');
  assert.equal(h.observers[0].targets.size, 0);
  assert.ok(h.reveals.every(element => element.classes.has('visible')));
  h.observers[1].callback([{ target: h.sections[1], isIntersecting: true }]);
  assert.equal(h.links[1].getAttribute('aria-current'), 'location');
  assert.equal(h.links[0].getAttribute('aria-current'), null);
  h.observers[2].callback([{ isIntersecting: false }]); assert.equal(h.get('.back-top').hidden, false);
  h.observers[2].callback([{ isIntersecting: true }]); assert.equal(h.get('.back-top').hidden, true);
  assert.ok(h.links.every(link => link.getAttribute('aria-current') === null));
  const reduced = setup({ reducedMotion: true });
  assert.ok(reduced.reveals.every(element => !element.classes.has('reveal')));
  const fallback = setup({ observerSupport: false });
  assert.ok(fallback.reveals.every(element => !element.classes.has('reveal')));
  assert.equal(fallback.get('.vault-fields').hidden, false);
  await fallback.get('.menu-toggle').emit('click'); assert.equal(fallback.get('#main-nav').hidden, false);
}

(async () => {
  await checkNavigation();
  await checkDialogAndFields();
  await checkMotionAndObservers();
  console.log('PASS: navigation, async image success/error/races/cancellation, caption recovery,');
  console.log('      dialog wiring/focus, field explanations/metadata limits, reduced motion,');
  console.log('      focus reveal, active links, back-to-top and capability fallbacks.');
  console.log('Scope: mocked DOM logic only; no rendering, native focus trap or browser validation.');
})().catch(error => { console.error(error); process.exitCode = 1; });
