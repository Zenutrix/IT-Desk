'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');
const source = fs.readFileSync(path.join(__dirname, '../assets/motion.js'), 'utf8');

function node() {
  const classes = new Set();
  return {
    attrs: {}, events: {}, properties: {}, classes, children: [],
    setAttribute(key, value) { this.attrs[key] = value; },
    addEventListener(key, callback) { this.events[key] = callback; },
    classList: {
      add: value => classes.add(value),
      toggle: (value, enabled) => enabled ? classes.add(value) : classes.delete(value)
    },
    style: { setProperty(key, value) { this[key] = value; } }
  };
}
function setup(reduced = false, observerSupport = true) {
  const root = node(), control = node(), preference = node();
  preference.matches = reduced;
  const reveals = [node(), node()], panel = node(), group = node();
  group.children = [node(), node(), node()];
  const document = Object.assign(node(), {
    documentElement: root, hidden: false,
    querySelector: selector => { assert.equal(selector, '.motion-toggle'); return control; },
    querySelectorAll: selector => {
      if (selector === '.reveal') return reveals;
      if (selector === '.gallery, .features, .security-principles, .road') return [group];
      assert.equal(selector, '#workspace, .vault-demo'); return [panel];
    }
  });
  let observer;
  class Observer {
    constructor(callback) { this.callback = callback; observer = this; }
    observe(target) { assert.equal(target, panel); }
  }
  const window = { matchMedia: () => preference };
  if (observerSupport) window.IntersectionObserver = Observer;
  vm.runInNewContext(source, { document, window, IntersectionObserver: Observer });
  return { root, control, preference, reveals, panel, group, document, observer };
}

const h = setup();
assert.equal(h.root.attrs['data-motion'], 'running');
assert.equal(h.control.hidden, false);
assert.equal(h.control.attrs['aria-pressed'], 'false');
h.control.events.click();
assert.equal(h.root.attrs['data-motion'], 'paused');
assert.equal(h.control.attrs['aria-pressed'], 'true');
assert.ok(h.reveals.every(element => element.classes.has('visible')));
h.control.events.click();
assert.equal(h.root.attrs['data-motion'], 'running');
h.document.hidden = true; h.document.events.visibilitychange();
assert.equal(h.root.attrs['data-motion'], 'paused');
h.document.hidden = false; h.document.events.visibilitychange();
assert.equal(h.root.attrs['data-motion'], 'running');
h.preference.matches = true; h.preference.events.change();
assert.equal(h.root.attrs['data-motion'], 'paused');
assert.equal(h.control.disabled, true);
h.control.events.click(); // Even synthetic clicks cannot override reduced motion.
assert.equal(h.root.attrs['data-motion'], 'paused');
assert.deepEqual(h.group.children.map(element => element.style['--stagger']), ['0ms', '100ms', '200ms']);
h.observer.callback([{ target: h.panel, isIntersecting: true }]);
assert.ok(h.panel.classes.has('motion-in-view'));
h.observer.callback([{ target: h.panel, isIntersecting: false }]);
assert.ok(!h.panel.classes.has('motion-in-view'));
assert.equal(setup(true).root.attrs['data-motion'], 'paused');
assert.equal(setup(false, false).observer, undefined);
console.log('PASS: pause/resume, reduced-motion priority, tab visibility, stagger delays, viewport scope and observer fallback.');
console.log('Scope: mocked motion-control logic, not rendered animation quality.');
