/* Local, progressive motion controls. No timers or scroll-event animation loops. */
(() => {
  'use strict';
  const root = document.documentElement;
  const control = document.querySelector('.motion-toggle');
  const preference = window.matchMedia('(prefers-reduced-motion: reduce)');
  let userPaused = false;

  const update = () => {
    const paused = userPaused || preference.matches;
    root.setAttribute('data-motion', paused || document.hidden ? 'paused' : 'running');
    control.disabled = preference.matches;
    control.setAttribute('aria-pressed', String(paused));
    control.textContent = preference.matches ? 'Bewegung reduziert' : userPaused ? 'Animationen fortsetzen' : 'Animationen pausieren';
    // Pausing should expose all content, never freeze a heading halfway in.
    if (paused) document.querySelectorAll('.reveal').forEach(element => element.classList.add('visible'));
  };
  control.hidden = false;
  control.addEventListener('click', () => {
    userPaused = !userPaused;
    update();
  });
  preference.addEventListener('change', update);
  document.addEventListener('visibilitychange', update);
  update();

  document.querySelectorAll('.gallery, .features, .security-principles, .road').forEach(group => {
    [...group.children].forEach((element, index) => {
      element.classList.add('stagger-item');
      element.style.setProperty('--stagger', `${Math.min(index % 3, 2) * 100}ms`);
    });
  });

  // Continuous decorative motion runs only while its panel is on screen.
  if ('IntersectionObserver' in window) {
    const observer = new IntersectionObserver(entries => {
      entries.forEach(entry => entry.target.classList.toggle('motion-in-view', entry.isIntersecting));
    }, { threshold: 0.08 });
    document.querySelectorAll('#workspace, .vault-demo').forEach(element => observer.observe(element));
  }
})();
