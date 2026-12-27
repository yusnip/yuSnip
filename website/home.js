'use strict';

const collection = document.querySelector('#collection-filter');
const exhibits = [...document.querySelectorAll('.work[data-kind]')];
function filterCollection(kind) {
  collection.value = kind;
  exhibits.forEach(exhibit => { exhibit.hidden = kind !== 'all' && exhibit.dataset.kind !== kind; });
}
collection.addEventListener('change', () => filterCollection(collection.value));
document.querySelector('#open-editor').addEventListener('click', () => filterCollection('all'));
function revealAnchor() {
  const target = document.getElementById(location.hash.slice(1));
  if (target?.closest('.work')?.hidden) {
    filterCollection('all');
    target.scrollIntoView();
  }
}
window.addEventListener('hashchange', revealAnchor);

const slot = document.querySelector('.signature-slot');
const signature = document.querySelector('.signature-type');
const reducedMotion = matchMedia('(prefers-reduced-motion: reduce)');
const desktop = matchMedia('(min-width: 761px)');
let frame = 0;
let naturalWidth = 1;
let origin = 0;
let dockTop = 0;

function positionSignature() {
  frame = 0;
  if (reducedMotion.matches || !desktop.matches) {
    signature.classList.remove('docking');
    signature.style.removeProperty('transform');
    return;
  }
  const end = Math.max(1, origin - dockTop);
  const progress = Math.max(0, Math.min(1, window.scrollY / end));
  const eased = progress * progress * (3 - 2 * progress);
  const scale = 1 + (100 / naturalWidth - 1) * eased;
  const y = Math.max(dockTop, origin - window.scrollY);
  signature.classList.add('docking');
  signature.style.transform = 'translate(-50%, ' + y.toFixed(2) + 'px) scale(' + scale.toFixed(5) + ')';
}
function queueSignature() {
  if (!frame) frame = requestAnimationFrame(positionSignature);
}
function measureSignature() {
  naturalWidth = signature.offsetWidth;
  origin = slot.getBoundingClientRect().top + window.scrollY;
  dockTop = document.querySelector('.site-head').getBoundingClientRect().top + 5;
  queueSignature();
}
new ResizeObserver(measureSignature).observe(slot);
window.addEventListener('resize', measureSignature);
window.addEventListener('scroll', queueSignature, {passive:true});
reducedMotion.addEventListener('change', measureSignature);
document.fonts.ready.then(measureSignature);
measureSignature();

const reveal = new IntersectionObserver(entries => {
  entries.forEach(entry => {
    if (entry.isIntersecting) {
      entry.target.classList.add('reveal');
      reveal.unobserve(entry.target);
    }
  });
}, {threshold:.07});
exhibits.forEach(exhibit => reveal.observe(exhibit));

const revise = document.querySelector('#revise');
revise.addEventListener('click', () => {
  const edited = revise.getAttribute('aria-pressed') !== 'true';
  document.querySelector('.review-paper').dataset.edited = String(edited);
  revise.setAttribute('aria-pressed', String(edited));
  revise.textContent = edited ? '查看批注稿' : '查看修订稿';
});

const toolList = document.querySelector('#tool-list');
const earlier = document.querySelector('#earlier');
const later = document.querySelector('#later');
let currentTool = toolList.firstElementChild;

function showToolOrder() {
  for (const button of toolList.children) {
    button.setAttribute('aria-pressed', String(button === currentTool));
  }
  const number = [...toolList.children].indexOf(currentTool) + 1;
  earlier.disabled = !currentTool.previousElementSibling;
  later.disabled = !currentTool.nextElementSibling;
  document.querySelector('#tool-status').textContent = currentTool.textContent.trim() + ' · 第 ' + number + ' 位';
}
toolList.addEventListener('click', event => {
  const button = event.target.closest('button');
  if (button) {
    currentTool = button;
    showToolOrder();
  }
});
earlier.addEventListener('click', () => {
  currentTool.previousElementSibling.before(currentTool);
  showToolOrder();
});
later.addEventListener('click', () => {
  currentTool.nextElementSibling.after(currentTool);
  showToolOrder();
});

const flowMode = document.querySelector('#flow-mode');
const scriptMode = document.querySelector('#script-mode');
function showScript(visible) {
  flowMode.setAttribute('aria-pressed', String(!visible));
  scriptMode.setAttribute('aria-pressed', String(visible));
  document.querySelector('#action-flow').hidden = visible;
  document.querySelector('#action-script').hidden = !visible;
}
flowMode.addEventListener('click', () => showScript(false));
scriptMode.addEventListener('click', () => showScript(true));
