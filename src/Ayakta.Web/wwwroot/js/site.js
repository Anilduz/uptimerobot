'use strict';

// Forms: remember the browser's time zone, ask before deleting, show only the fields that fit the chosen type.
for (const input of document.querySelectorAll('[data-timezone]'))
  input.value = Intl.DateTimeFormat().resolvedOptions().timeZone || '';

document.addEventListener('submit', e => {
  const question = e.target.dataset.confirm;
  if (question && !confirm(question)) e.preventDefault();
});

function showFieldsFor(form, name) {
  const update = () => {
    const type = new FormData(form).get(name);
    for (const el of form.querySelectorAll('[data-for]')) el.hidden = !el.dataset.for.split(' ').includes(type);
  };
  form.addEventListener('change', update);
  update();
}
for (const form of document.querySelectorAll('[data-monitor-form]')) showFieldsFor(form, 'Input.Type');
for (const form of document.querySelectorAll('[data-contact-form]')) showFieldsFor(form, 'Type');

for (const box of document.querySelectorAll('[data-toggles]')) {
  const target = document.getElementById(box.dataset.toggles);
  const update = () => { target.hidden = box.checked; };
  box.addEventListener('change', update);
  update();
}

// Open menus close on a click elsewhere or Escape.
document.addEventListener('click', e => {
  for (const menu of document.querySelectorAll('.menu[open]')) if (!menu.contains(e.target)) menu.open = false;
});
document.addEventListener('keydown', e => {
  if (e.key === 'Escape') for (const menu of document.querySelectorAll('.menu[open]')) menu.open = false;
});

// Search in the monitor list. The text is kept when the list is refreshed.
function applyFilter() {
  const input = document.querySelector('[data-filter]');
  if (!input) return;
  const text = input.value.trim().toLocaleLowerCase(document.documentElement.lang);
  let shown = 0;
  for (const row of document.querySelectorAll('[data-text]')) {
    row.hidden = !row.dataset.text.includes(text);
    if (!row.hidden) shown++;
  }
  document.querySelector('[data-nomatch]').hidden = shown > 0;
}
document.addEventListener('input', e => { if (e.target.matches('[data-filter]')) applyFilter(); });

// Public pages show times in the visitor's own zone.
function localTimes() {
  const format = new Intl.DateTimeFormat(document.documentElement.lang, { dateStyle: 'medium', timeStyle: 'short' });
  for (const el of document.querySelectorAll('time[datetime]')) el.textContent = format.format(new Date(el.dateTime));
}
localTimes();

// Live updates: fetch this same page again and swap the parts marked data-live.
let refreshing = false, again = false;
async function refresh() {
  if (refreshing) { again = true; return; }
  refreshing = true;
  try {
    const response = await fetch(location.href, { headers: { Accept: 'text/html' } });
    if (response.ok && !response.redirected) {
      const page = new DOMParser().parseFromString(await response.text(), 'text/html');
      const fresh = page.querySelectorAll('[data-live]');
      document.querySelectorAll('[data-live]').forEach((old, i) => {
        if (!fresh[i] || old.innerHTML === fresh[i].innerHTML) return;
        const search = old.querySelector('[data-filter]');
        const [value, focused] = [search?.value, search && document.activeElement === search];
        hideTip();
        old.replaceWith(fresh[i]);
        const next = fresh[i].querySelector('[data-filter]');
        if (next && value) next.value = value;
        if (next && focused) next.focus();
      });
      applyFilter();
      localTimes();
    }
  } catch { /* Offline: the next event tries again. */ }
  refreshing = false;
  if (again) { again = false; setTimeout(refresh, 1000); }
}
if (document.querySelector('[data-live]')) {
  if (document.body.dataset.app) {
    let first = true;
    const events = new EventSource('/app/live');
    // "ready" also arrives after a reconnect, when something may have been missed.
    events.onmessage = e => { if (e.data === 'changed' || !first) refresh(); first = false; };
    addEventListener('pagehide', () => events.close());
    addEventListener('pageshow', e => { if (e.persisted) location.reload(); });
  }
  if (document.body.dataset.refresh)
    setInterval(() => { if (!document.hidden) refresh(); }, document.body.dataset.refresh * 1000);
}

// One tooltip for the day posts and the chart.
const tip = document.createElement('div');
tip.className = 'tip';
tip.hidden = true;
document.body.append(tip);
function showTip(text, x, y) {
  tip.textContent = text;
  tip.hidden = false;
  const half = tip.offsetWidth / 2;
  tip.style.left = Math.min(Math.max(x, half + 8), document.documentElement.clientWidth - half - 8) + 'px';
  tip.style.top = Math.max(y - tip.offsetHeight - 8, 4) + 'px';
}
function hideTip() { tip.hidden = true; }
document.addEventListener('pointerover', e => {
  const post = e.target.closest?.('[data-tip]');
  if (!post) { if (!e.target.closest?.('.plot')) hideTip(); return; }
  const box = post.getBoundingClientRect();
  showTip(post.dataset.tip, box.left + box.width / 2, box.top);
});
addEventListener('scroll', hideTip, { passive: true });

// Response time chart.
for (const chart of document.querySelectorAll('[data-chart]')) {
  const plot = chart.querySelector('.plot');
  const lang = document.documentElement.lang;
  const ms = n => chart.dataset.ms.replace('{0}', n.toLocaleString(lang));
  let points = [], range = '24h';

  const svg = (name, attributes, parent) => {
    const el = document.createElementNS('http://www.w3.org/2000/svg', name);
    for (const [k, v] of Object.entries(attributes)) el.setAttribute(k, v);
    parent?.append(el);
    return el;
  };
  const when = t => new Date(t).toLocaleString(lang, range === '90d' ? { dateStyle: 'medium', timeZone: 'UTC' } : { dateStyle: 'medium', timeStyle: 'short' });
  const axisLabel = t => new Date(t).toLocaleString(lang, range === '24h' ? { hour: '2-digit', minute: '2-digit' } : { day: 'numeric', month: 'short' });
  const niceTop = max => {
    const step = 10 ** Math.floor(Math.log10(max));
    return [1, 2, 4, 5, 10].map(n => n * step).find(n => n >= max);
  };

  function draw() {
    plot.replaceChildren();
    const measured = points.filter(p => p.avg !== null);
    if (measured.length === 0) {
      plot.textContent = chart.dataset.empty;
      return;
    }
    const width = plot.clientWidth, height = 220, left = 64, right = 12, top = 12, bottom = 26;
    const max = niceTop(Math.max(10, ...measured.map(p => p.avg)));
    const x = i => left + i / Math.max(1, points.length - 1) * (width - left - right);
    const y = v => top + (1 - v / max) * (height - top - bottom);
    const root = svg('svg', { viewBox: `0 0 ${width} ${height}`, height, role: 'img', 'aria-label': chart.querySelector('h2').textContent }, plot);

    for (const share of [0, 0.5, 1]) {
      svg('line', { x1: left, x2: width - right, y1: y(max * share), y2: y(max * share), class: 'grid' }, root);
      svg('text', { x: left - 8, y: y(max * share) + 4, 'text-anchor': 'end' }, root).textContent = ms(max * share);
    }
    const labels = width < 500 ? 3 : 6;
    for (let n = 0; n < labels; n++) {
      const i = Math.round(n * (points.length - 1) / (labels - 1));
      svg('text', { x: x(i), y: height - 6, 'text-anchor': n === 0 ? 'start' : n === labels - 1 ? 'end' : 'middle' }, root).textContent = axisLabel(points[i].t);
    }
    // A missing point breaks the line: we do not draw values that nobody measured.
    let path = '';
    points.forEach((p, i) => {
      if (p.avg === null) return;
      const joined = i > 0 && points[i - 1].avg !== null;
      path += `${joined ? 'L' : 'M'}${x(i).toFixed(1)} ${y(p.avg).toFixed(1)}`;
      if (!joined && points[i + 1]?.avg == null) svg('circle', { cx: x(i), cy: y(p.avg), r: 2, class: 'dot' }, root);
    });
    svg('path', { d: path, class: 'line' }, root);

    const cross = svg('line', { y1: top, y2: height - bottom, class: 'cross', visibility: 'hidden' }, root);
    const dot = svg('circle', { r: 4.5, class: 'dot ring', visibility: 'hidden' }, root);
    const leave = () => { hideTip(); for (const el of [cross, dot]) el.setAttribute('visibility', 'hidden'); };
    root.addEventListener('pointermove', e => {
      const box = root.getBoundingClientRect();
      const wanted = (e.clientX - box.left - left) / (width - left - right) * (points.length - 1);
      const p = measured.reduce((a, b) => Math.abs(points.indexOf(b) - wanted) < Math.abs(points.indexOf(a) - wanted) ? b : a);
      const px = x(points.indexOf(p));
      cross.setAttribute('x1', px); cross.setAttribute('x2', px);
      dot.setAttribute('cx', px); dot.setAttribute('cy', y(p.avg));
      for (const el of [cross, dot]) el.setAttribute('visibility', 'visible');
      showTip(`${when(p.t)}: ${chart.dataset.labelAvg} ${ms(p.avg)}, ${chart.dataset.labelMax} ${ms(p.max)}`, box.left + px, box.top + y(p.avg));
    });
    root.addEventListener('pointerleave', leave);
  }

  function fillTable() {
    chart.querySelector('tbody').replaceChildren(...points.filter(p => p.avg !== null).reverse().map(p => {
      const row = document.createElement('tr');
      for (const text of [when(p.t), ms(p.avg), ms(p.max)]) row.insertCell().textContent = text;
      return row;
    }));
  }

  async function load() {
    const wanted = range;
    const response = await fetch(`${chart.dataset.chart}?range=${wanted}`);
    if (!response.ok || wanted !== range) return;
    points = await response.json();
    draw();
    fillTable();
  }
  for (const button of chart.querySelectorAll('[data-range]'))
    button.addEventListener('click', () => {
      range = button.dataset.range;
      for (const b of chart.querySelectorAll('[data-range]')) b.setAttribute('aria-pressed', b === button);
      load();
    });
  let width = 0;
  new ResizeObserver(() => { if (plot.clientWidth !== width) { width = plot.clientWidth; if (points.length) draw(); } }).observe(plot);
  load();
}
