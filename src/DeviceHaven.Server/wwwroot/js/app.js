// DeviceHaven Console. Plain JavaScript, no outside libraries or network calls.
// Everything shown comes from this server's admin API. Text from the server is
// always inserted with textContent, never as HTML.
(() => {
  'use strict';

  const $ = (id) => document.getElementById(id);
  const state = { devices: [], settings: null, server: null, updates: [], groups: [] };

  // ---------- Helpers ----------

  async function api(path, options = {}) {
    const res = await fetch(`/api/admin/${path}`, {
      ...options,
      headers: { 'Content-Type': 'application/json', 'X-DeviceHaven': '1', ...(options.headers || {}) },
    });
    if (res.status === 401) {
      startAuth();
      throw new Error('signin_required');
    }
    if (!res.ok && res.status !== 204) {
      let message = `Request failed (${res.status})`;
      try { message = (await res.json()).message || message; } catch { /* not JSON */ }
      toast(message, 'error');
      throw new Error(message);
    }
    const text = res.status === 204 ? '' : await res.text();
    const body = text ? JSON.parse(text) : null;   // some calls answer 200 with nothing
    // A PC's custom name, where one is set, is shown everywhere in place of its computer name.
    if (path === 'devices' && Array.isArray(body)) body.forEach(named);
    else if (/^devices\/[0-9a-f-]{36}$/i.test(path) && body?.device) named(body.device);
    return body;
  }

  function named(d) {
    if (!d || d.computerName !== undefined) return d;
    d.computerName = d.hostname;
    if (d.displayName) d.hostname = d.displayName;
    return d;
  }

  /** windows, linux or macos: what the agent said, or worked out from the system's name for older agents. */
  function platformOf(d) {
    if (d?.platform) return d.platform;
    const os = d?.osName ?? '';
    return /windows/i.test(os) || !os ? 'windows' : /mac ?os|os x|darwin/i.test(os) ? 'macos' : 'linux';
  }
  const kindNames2 = { laptop: 'Laptop', desktop: 'Desktop', server: 'Server', vm: 'Virtual machine', container: 'Container', proxmox: 'Proxmox host', 'raspberry-pi': 'Raspberry Pi' };
  /** "Linux server", "Linux container", "Raspberry Pi"; Windows PCs just "Windows". */
  function platformText(d) {
    const p = platformOf(d);
    const name = p === 'linux' ? 'Linux' : p === 'macos' ? 'Mac' : 'Windows';
    if (!d?.kind || p === 'windows') return name;
    if (d.kind === 'raspberry-pi' || d.kind === 'proxmox') return kindNames2[d.kind];
    return `${name} ${kindNames2[d.kind]?.toLowerCase() ?? d.kind}`;
  }

  const isWindowsPc = (d) => platformOf(d) === 'windows';
  const isMacApp = (id) => /^cask\./i.test(id ?? '');   // apps for Macs come from Homebrew's list, the others from winget
  const platformIcon = (d) => (platformOf(d) === 'linux' ? 'server' : platformOf(d) === 'macos' && d?.kind !== 'desktop' && d?.kind !== 'vm' ? 'laptop' : 'monitor');

  function el(tag, props = {}, ...children) {
    const node = document.createElement(tag);
    for (const [k, v] of Object.entries(props)) {
      if (v == null || v === false) continue;
      if (k === 'class') node.className = v;
      else if (k.startsWith('on')) node.addEventListener(k.slice(2), v);
      else node.setAttribute(k, v);
    }
    for (const child of children.flat(Infinity)) {
      if (child == null) continue;
      node.append(child instanceof Node ? child : document.createTextNode(String(child)));
    }
    return node;
  }

  const SVGNS = 'http://www.w3.org/2000/svg';
  /** An icon from the sprite in index.html. */
  function icon(name, cls = '') {
    const s = document.createElementNS(SVGNS, 'svg');
    s.setAttribute('class', `i ${cls}`.trim());
    s.setAttribute('aria-hidden', 'true');
    const u = document.createElementNS(SVGNS, 'use');
    u.setAttribute('href', `#i-${name}`);
    s.append(u);
    return s;
  }

  // ---------- Toasts ----------

  function toast(text, kind = 'info', sticky = false) {
    const close = el('button', { type: 'button', 'aria-label': 'Dismiss' }, '×');
    const t = el('div', { class: `toast ${kind}`, role: kind === 'error' ? 'alert' : 'status' },
      icon(kind === 'error' ? 'circle-alert' : kind === 'ok' ? 'circle-check' : 'info'), el('p', {}, text), close);
    const remove = () => t.remove();
    close.addEventListener('click', remove);
    $('toasts').append(t);
    while ($('toasts').children.length > 4) $('toasts').firstElementChild.remove();
    if (!sticky) setTimeout(remove, kind === 'error' ? 10000 : 6000);
  }
  function showNotice(text, sticky = false) { toast(text, 'info', sticky); }

  // ---------- Confirm box ----------

  /** Asks before doing something. Resolves true when the person chooses the action. */
  function ask(title, text = '', { ok = 'Continue', danger = false } = {}) {
    const d = $('confirm-dialog');
    $('cf-title').textContent = title;
    $('cf-text').textContent = text;
    $('cf-text').hidden = !text;
    $('cf-ok').textContent = ok;
    $('cf-ok').className = `btn ${danger ? 'danger solid' : 'primary'}`;
    d.returnValue = '';
    d.showModal();
    (danger ? $('cf-cancel') : $('cf-ok')).focus();
    return new Promise((resolve) => d.addEventListener('close', () => resolve(d.returnValue === 'ok'), { once: true }));
  }

  /** ask(), with a small form in it. */
  function askWith(title, node, opts) {
    const answer = ask(title, '', opts);
    const enter = (e) => { if (e.key === 'Enter' && e.target.tagName === 'INPUT') { e.preventDefault(); $('cf-ok').click(); } };
    node.addEventListener('keydown', enter);
    $('cf-text').after(node);
    (node.querySelector('input:not([readonly]), select') ?? $('cf-ok')).focus();
    return answer.finally(() => node.remove());
  }

  // ---------- Side panel (drawer) ----------
  // Forms live in the page, hidden. Opening one moves it into a panel on the right; closing moves it back.

  let drawer = null;
  function openDrawer(node, title, { wide = false, onClose = null } = {}) {
    closeDrawer();
    closeMenu();
    const home = { parent: node.parentNode, next: node.nextSibling };
    const titleEl = el('h2', {}, title);
    const body = el('div', { class: 'drawer-body' });
    const panel = el('aside', { class: `drawer${wide ? ' wide' : ''}`, role: 'dialog', 'aria-modal': 'true', 'aria-label': title },
      el('div', { class: 'drawer-head' }, titleEl,
        el('button', { type: 'button', class: 'btn icon ghost', 'aria-label': 'Close', onclick: () => closeDrawer() }, icon('x'))),
      body);
    const scrim = el('div', { class: 'scrim', onclick: () => closeDrawer() });
    node.hidden = false;
    body.append(node);
    document.body.append(scrim, panel);
    drawer = { node, home, panel, scrim, titleEl, onClose, opener: document.activeElement };
    const first = node.querySelector('input:not([type=hidden]):not([type=checkbox]):not([type=radio]):not([disabled]), select:not([disabled]), textarea:not([disabled])');
    setTimeout(() => (first ?? panel.querySelector('.drawer-head button'))?.focus({ preventScroll: true }), 60);
    return body;
  }
  function closeDrawer() {
    if (!drawer) return;
    const { node, home, panel, scrim, onClose, opener } = drawer;
    drawer = null;
    node.hidden = true;
    if (home.parent) home.parent.insertBefore(node, home.next && home.next.parentNode === home.parent ? home.next : null);
    else node.remove();
    panel.remove();
    scrim.remove();
    onClose?.();
    if (opener?.isConnected) opener.focus({ preventScroll: true });
  }
  function drawerTitle(text) { if (drawer) drawer.titleEl.textContent = text; }
  const inDrawer = (node) => drawer?.node === node;

  // ---------- Menus ----------

  let menuOpen = null;
  function closeMenu() {
    if (!menuOpen) return;
    menuOpen.pop.remove();
    menuOpen.anchor.setAttribute('aria-expanded', 'false');
    menuOpen = null;
  }
  /** A small menu under a button. Items: { label, icon, onclick | href, danger, disabled, sub }, '-' for a line, { label } alone for a heading. */
  function openMenu(anchor, items) {
    if (menuOpen?.anchor === anchor) { closeMenu(); return; }
    closeMenu();
    const pop = el('div', { class: 'popover menu', role: 'menu' }, ...items.filter(Boolean).map((it) => {
      if (it === '-') return el('div', { class: 'pop-sep' });
      if (!it.onclick && !it.href) return el('div', { class: 'pop-label' }, it.label);
      return el(it.href ? 'a' : 'button', {
        type: it.href ? null : 'button', href: it.href ?? null, class: `pop-item${it.danger ? ' danger' : ''}`, role: 'menuitem',
        disabled: it.disabled ? '' : null, download: it.download ?? null, target: it.target ?? null,
        onclick: (e) => { closeMenu(); if (it.onclick) { e.preventDefault(); it.onclick(); } },
      }, it.icon ? icon(it.icon) : null, it.label, it.sub ? el('span', { class: 'sub' }, it.sub) : null);
    }));
    pop.addEventListener('keydown', (e) => {
      const list = [...pop.querySelectorAll('.pop-item:not([disabled])')];
      const at = list.indexOf(document.activeElement);
      if (e.key === 'ArrowDown') { e.preventDefault(); list[(at + 1) % list.length]?.focus(); }
      if (e.key === 'ArrowUp') { e.preventDefault(); list[(at - 1 + list.length) % list.length]?.focus(); }
      if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); closeMenu(); anchor.focus(); }
    });
    document.body.append(pop);
    const r = anchor.getBoundingClientRect();
    const w = pop.offsetWidth, h = pop.offsetHeight;
    let left = r.right - w;
    if (left < 8) left = Math.min(r.left, innerWidth - w - 8);
    let top = r.bottom + 4;
    if (top + h > innerHeight - 8) top = Math.max(8, r.top - h - 4);
    pop.style.left = `${left}px`;
    pop.style.top = `${top}px`;
    anchor.setAttribute('aria-expanded', 'true');
    menuOpen = { pop, anchor };
    pop.querySelector('.pop-item:not([disabled])')?.focus({ preventScroll: true });
  }
  document.addEventListener('click', (e) => {
    if (menuOpen && !menuOpen.pop.contains(e.target) && !menuOpen.anchor.contains(e.target)) closeMenu();
  }, true);
  window.addEventListener('resize', closeMenu);
  document.addEventListener('scroll', (e) => { if (menuOpen && !menuOpen.pop.contains(e.target)) closeMenu(); }, true);

  /** The "…" button at the end of a row. */
  function moreMenu(items, label = 'More actions') {
    const b = el('button', { type: 'button', class: 'btn more', 'aria-label': label, title: label, 'aria-haspopup': 'menu', 'aria-expanded': 'false' }, icon('ellipsis'));
    b.addEventListener('click', (e) => { e.stopPropagation(); openMenu(b, typeof items === 'function' ? items(b) : items); });
    return b;
  }

  document.addEventListener('keydown', (e) => {
    if (e.key !== 'Escape' || document.querySelector('dialog[open]')) return;
    if (menuOpen) { closeMenu(); return; }
    if (drawer) closeDrawer();
  });

  /** A table row that opens something when clicked (but not when a button, link or box in it is used). */
  function clickableRow(row, open) {
    row.classList.add('clickable');
    row.addEventListener('click', (e) => { if (!e.target.closest('button, a, input, select, label')) open(); });
    return row;
  }

  function ago(iso) {
    if (!iso) return 'Never';
    const secs = Math.max(0, (Date.now() - new Date(iso).getTime()) / 1000);
    if (secs < 60) return 'Just now';
    if (secs < 3600) return `${Math.floor(secs / 60)} min ago`;
    if (secs < 86400) return `${Math.floor(secs / 3600)} h ago`;
    return new Date(iso).toLocaleDateString();
  }

  function bytes(n) {
    if (!n) return '–';
    const gb = n / 1073741824;
    return gb >= 1 ? `${gb.toFixed(gb >= 100 ? 0 : 1)} GB` : `${Math.round(n / 1048576)} MB`;
  }

  function isOnline(device) {
    if (!device.lastSeen || device.revoked) return false;
    const limit = ((state.settings?.checkInSeconds ?? 300) * 2 + 60) * 1000;
    return Date.now() - new Date(device.lastSeen).getTime() < limit;
  }

  /** Polls a job until the PC reports back (or gives up after a few minutes). */
  async function waitForCommand(id, onUpdate, maxMs = 5 * 60 * 1000) {
    const started = Date.now();
    for (;;) {
      const c = await api(`commands/${id}`);
      if (onUpdate) onUpdate(c);
      if (c.status === 'done' || c.status === 'failed') return c;
      if (Date.now() - started > maxMs) return c;
      await new Promise((r) => setTimeout(r, Date.now() - started < 20000 ? 1500 : 5000));
    }
  }

  /** Choose PCs: every PC, or a searchable list with a shortcut to add a whole group. */
  async function pcCheckboxes(containerId, preselect = null) {
    if (state.devices.length === 0) {
      try { state.devices = await api('devices'); } catch { /* shown when signed in */ }
    }
    const box = $(containerId);
    const active = state.devices.filter((d) => !d.revoked).sort((a, b) => a.hostname.localeCompare(b.hostname));
    const chosen = new Set(preselect ?? []);
    const count = el('span', { class: 'picker-note' });
    const update = () => {
      const n = list.querySelectorAll('input:checked').length;
      count.textContent = n ? `${n} of ${active.length} selected` : 'None selected yet';
    };
    const list = el('div', { class: 'picker-list' }, ...active.map((d) => {
      const cb = el('input', { type: 'checkbox', value: d.id });
      cb.checked = chosen.has(d.id);
      cb.addEventListener('change', update);
      const on = isOnline(d);
      return el('label', { 'data-text': `${d.hostname} ${d.groupName ?? ''} ${d.primaryIp ?? ''}`.toLowerCase(), 'data-group': d.groupId }, cb, d.hostname,
        el('span', { class: 'sub' }, el('span', { class: `status ${on ? 'ok' : 'off'}` }, on ? 'Online' : 'Offline')));
    }));
    const search = el('input', { type: 'search', placeholder: 'Search PCs', 'aria-label': 'Search PCs' });
    search.addEventListener('input', () => {
      const t = search.value.trim().toLowerCase();
      list.querySelectorAll('label').forEach((l) => { l.hidden = !!t && !l.dataset.text.includes(t); });
    });
    const groupPick = el('select', { 'aria-label': 'Add a whole group', class: 'group-select' },
      el('option', { value: '' }, 'Add a group…'), ...state.groups.map((g) => el('option', { value: g.id }, g.name)));
    groupPick.addEventListener('change', () => {
      list.querySelectorAll(`label[data-group="${groupPick.value}"] input`).forEach((b) => { b.checked = true; });
      groupPick.value = '';
      update();
    });
    const pickPane = el('div', { class: 'picker' }, el('div', { class: 'picker-tools' }, search, state.groups.length > 1 ? groupPick : null), list, count);
    const tabs = el('div', { class: 'tabs', role: 'tablist' });
    const setMode = (mode) => {
      box.dataset.mode = mode;
      tabs.querySelectorAll('button').forEach((b) => b.setAttribute('aria-selected', String(b.dataset.mode === mode)));
      pickPane.hidden = mode !== 'pick';
    };
    tabs.append(
      el('button', { type: 'button', role: 'tab', 'data-mode': 'all', onclick: () => setMode('all') }, `All PCs (${active.length})`),
      el('button', { type: 'button', role: 'tab', 'data-mode': 'pick', onclick: () => setMode('pick') }, 'Choose PCs'));
    box.replaceChildren(el('div', { class: 'picker' }, tabs, pickPane));
    setMode(chosen.size ? 'pick' : 'all');
    update();
  }

  /** The PCs chosen in a picker, or null for every PC. */
  function chosenDevices(containerId) {
    const box = $(containerId);
    if (box.dataset.mode !== 'pick') return null;
    return [...box.querySelectorAll('.picker-list input:checked')].map((b) => b.value);
  }

  // ---------- Views ----------

  const titles = {
    overview: 'Overview', devices: 'Devices', device: 'Device', alerts: 'Alerts', discovery: 'Network discovery', updates: 'Updates waiting', patching: 'Updates overview', quality: 'Quality updates', featureupdates: 'Feature updates', driverupdates: 'Drivers and firmware', behind: 'PCs behind and why', restarts: 'Restarts', updatehistory: 'Update history', rings: 'Update rings', ring: 'Update ring', apps: 'Apps', app: 'App', library: 'App library',
    packages: 'Packages', security: 'Security score', groups: 'Groups', scripts: 'Scripts', schedules: 'Schedules', automations: 'Automations', rollouts: 'Staged rollouts', configurations: 'Configurations', policies: 'Group Policy', gpo: 'Group Policy editor',
    imaging: 'Imaging overview', images: 'Images', image: 'Image', install: 'Install', netboot: 'Network boot', usbdrives: 'USB drives', prestaged: 'Pre-staged PCs', installs: 'Installs', netstarts: 'Network starts',
    isos: 'Windows ISOs', drivers: 'Drivers', winupdates: 'Windows updates', imagefiles: 'Files for images', refpcs: 'Reference PCs', add: 'Add devices', reports: 'Reports', settings: 'Agent settings', windowsapp: 'Windows app', people: 'Technicians',
    audit: 'Audit log', backup: 'Backup and restore', serverupdates: 'Server updates', defender: 'Defender', vulnerabilities: 'Vulnerabilities', approvals: 'Approvals', baselines: 'Security baselines',
  };
  const oldViews = { console: 'overview', messages: 'devices' };

  // Each page belongs to one area of the left menu; an area with more than one page has its own menu beside the page.
  const areaOf = {
    overview: 'home', reports: 'reports', groups: 'groups',
    devices: 'devices', alerts: 'devices', discovery: 'devices', policies: 'devices', configurations: 'devices', scripts: 'devices', updates: 'updates', patching: 'updates', quality: 'updates', featureupdates: 'updates', driverupdates: 'updates', behind: 'updates', restarts: 'updates', updatehistory: 'updates', rings: 'updates',
    schedules: 'devices', automations: 'devices', rollouts: 'devices', add: 'devices',
    imaging: 'imaging', images: 'imaging', install: 'imaging', netboot: 'imaging', usbdrives: 'imaging', prestaged: 'imaging', installs: 'imaging', netstarts: 'imaging',
    isos: 'imaging', drivers: 'imaging', winupdates: 'imaging', imagefiles: 'imaging', refpcs: 'imaging', image: 'imaging',
    apps: 'apps', app: 'apps', library: 'apps', packages: 'apps',
    security: 'security', defender: 'security', vulnerabilities: 'security', baselines: 'security',
    approvals: 'admin', settings: 'admin', windowsapp: 'admin', people: 'admin', audit: 'admin', backup: 'admin', serverupdates: 'admin',
  };
  const areaNames = { home: 'Home', devices: 'Devices', apps: 'Apps', updates: 'Updates', imaging: 'Imaging', security: 'Endpoint security', reports: 'Reports', groups: 'Groups', admin: 'Administration' };

  function showArea(navView) {
    const area = areaOf[navView] ?? 'home';
    document.querySelectorAll('.nav.portal a').forEach((a) => {
      const on = a.dataset.area === area;
      a.classList.toggle('active', on);
      if (on) a.setAttribute('aria-current', 'true'); else a.removeAttribute('aria-current');
    });
    let group = null;
    document.querySelectorAll('.area-group').forEach((g) => { g.hidden = g.dataset.area !== area; if (!g.hidden) group = g; });
    $('area-menu').hidden = !group;
    $('blade').classList.toggle('no-menu', !group);
    let here = null;
    document.querySelectorAll('.area-menu a').forEach((a) => {
      const on = a.dataset.view === navView;
      a.classList.toggle('active', on);
      if (on) { a.setAttribute('aria-current', 'page'); here = a.querySelector('span').textContent.trim(); } else a.removeAttribute('aria-current');
    });
    const crumbs = [el('a', { href: '#overview' }, 'Home')];
    if (area !== 'home') {
      const top = document.querySelector(`.nav.portal a[data-area="${area}"]`);
      crumbs.push(el('a', { href: top ? top.getAttribute('href') : `#${navView}` }, areaNames[area]));
      if (here && here !== areaNames[area]) crumbs.push(el('span', {}, here));
    }
    $('crumbs').replaceChildren(...crumbs.flatMap((c, i) => (i ? [el('span', { class: 'sep', 'aria-hidden': 'true' }, '›'), c] : [c])));
  }

  function show(hash) {
    let [view, arg] = hash.split(/[/?]/);
    view = oldViews[view] ?? view;
    if (!titles[view]) view = 'overview';
    closeDrawer();
    closeMenu();
    if (view !== 'device') { closeLive(); pageDevice = null; }
    // Imaging's pages are parts of one page, so its timers and forms keep working as you move between them.
    const section = IMAGING_PAGES[view] ? 'imaging' : view;
    document.querySelectorAll('.view').forEach((v) => { v.hidden = v.id !== `view-${section}`; });
    if (IMAGING_PAGES[view]) showImagingPage(view);
    if (view !== 'gpo') gpo = null;
    if (view !== 'image') leaveImagePage();
    if (view !== 'install') leaveInstallPage();
    showArea(view === 'device' ? 'devices' : view === 'gpo' ? 'policies' : view === 'app' ? 'apps' : view === 'ring' ? 'rings' : view === 'image' ? 'images' : view === 'install' ? 'installs' : view);
    // The GPO editor takes the whole width, as a resource page does in an admin center.
    if (view === 'gpo') { $('area-menu').hidden = true; $('blade').classList.add('no-menu'); }
    document.title = `${titles[view]} | DeviceHaven`;
    $('shell').classList.remove('nav-open');
    window.scrollTo(0, 0);
    if (view === 'overview') loadOverview();
    if (view === 'devices') { if (arg) setDeviceFilter(arg); renderDevices(); }
    if (view === 'device') renderDevicePage(arg);
    if (view === 'audit') loadAudit();
    if (view === 'settings') { fillSettings(); loadAgentUpdates().catch(() => {}); }
    if (view === 'updates') loadUpdates();
    if (view === 'rings') loadRings();
    if (view === 'rollouts') loadRollouts();
    if (view === 'patching') loadPatching();
    if (view === 'quality') loadQuality(hash.includes('/') ? hash.slice(hash.indexOf('/') + 1) : '');
    if (view === 'featureupdates') loadFeatureUpdates(arg);
    if (view === 'driverupdates') loadDriverUpdates(arg);
    if (view === 'behind') loadBehind(arg);
    if (view === 'restarts') loadRestarts();
    if (view === 'updatehistory') loadUpdateHistory(arg);
    if (view !== 'ring') ringPage = null;
    if (view === 'ring') renderRingPage(arg);
    if (view === 'add') loadCodes();
    if (view === 'people') loadPeople();
    if (view === 'groups') loadGroups();
    if (view === 'alerts') loadAlerts();
    if (view === 'discovery') loadDiscovery();
    if (view !== 'discovery') clearTimeout(discTimer);
    if (view !== 'app') { clearTimeout(appTimer); appPage = null; }
    if (view === 'apps') loadCatalog();
    if (view === 'app') renderAppRoute();
    if (view === 'library') loadLibraryBrowse();
    if (view === 'packages') loadPackages();
    if (view === 'schedules') loadSchedules();
    if (view === 'automations') loadAutomations();
    if (view === 'configurations') loadConfigurations();
    if (view === 'policies') loadPolicies();
    if (view === 'gpo') renderGpoPage(arg || 'new');
    if (IMAGING_PAGES[view]) loadImaging();
    if (view === 'image') renderImagePage(arg);
    if (view === 'install') renderInstallPage(arg);
    if (view === 'scripts') loadScripts();
    if (view === 'reports') loadReport(currentReport);
    if (view === 'security') loadSecurity();
    if (view === 'defender') loadDefender();
    if (view === 'vulnerabilities') loadVulnerabilities();
    if (view === 'baselines') loadBaselines();
    if (view === 'approvals') loadApprovals();
    if (view === 'backup') loadBackup();
    if (view === 'serverupdates') loadServerUpdates();
    if (view === 'windowsapp') loadWindowsApp();
  }

  window.addEventListener('hashchange', async (e) => {
    if (gpoSkipHash) { gpoSkipHash = false; return; }
    if (gpoLeaving(location.hash)) {
      const back = new URL(e.oldURL).hash;
      const n = gpo.changes().length;
      if (!await ask('Leave without saving?', `${plural(n, 'change')} to ${gpo.name()} ${n === 1 ? 'isn\'t' : 'aren\'t'} saved. Nothing has reached any PC; if you leave, ${n === 1 ? 'it\'s' : 'they\'re'} lost.`, { ok: 'Leave', danger: true })) {
        gpoSkipHash = true;
        location.hash = back;
        return;
      }
      gpo = null;
    }
    if (ringLeaving(location.hash)) {
      const back = new URL(e.oldURL).hash;
      if (!await ask('Leave without saving?', `Your changes to ${ringPage.draft.name} aren't saved. Nothing has reached any PC; if you leave, they're lost.`, { ok: 'Leave', danger: true })) {
        gpoSkipHash = true;
        location.hash = back;
        return;
      }
      ringPage = null;
    }
    if (imagePage?.dirty && location.hash !== `#image/${imagePage.id}`) {
      const back = new URL(e.oldURL).hash;
      if (!await ask('Leave without saving?', 'Your changes to this image aren\'t saved. If you leave, they\'re lost.', { ok: 'Leave', danger: true })) {
        gpoSkipHash = true;
        location.hash = back;
        return;
      }
      imagePage.dirty = false;
    }
    show(location.hash.slice(1));
  });
  $('menu-toggle').addEventListener('click', () => $('shell').classList.toggle('nav-open'));

  // ---------- Search (top bar) ----------

  const gs = $('gsearch-input');
  function searchResults() {
    const t = gs.value.trim().toLowerCase();
    const box = $('gsearch-results');
    if (!t) { box.hidden = true; return; }
    const devices = state.devices.filter((d) => !d.revoked &&
      `${d.hostname} ${d.computerName ?? ''} ${d.primaryIp ?? ''} ${d.lastIp ?? ''} ${d.osName} ${assetText(d.id)}`.toLowerCase().includes(t)).slice(0, 8);
    const pages = Object.entries(titles).filter(([k, v]) => k !== 'device' && k !== 'gpo' && k !== 'app' && k !== 'ring' && v.toLowerCase().includes(t)).slice(0, 4);
    box.replaceChildren(
      ...(devices.length ? [el('div', { class: 'pop-label' }, 'Devices'), ...devices.map((d) => el('a', { class: 'pop-item', href: `#device/${d.id}`, role: 'option' },
        icon(platformIcon(d)), d.hostname, el('span', { class: 'sub' }, isOnline(d) ? 'Online' : `Seen ${ago(d.lastSeen).toLowerCase()}`)))] : []),
      ...(pages.length ? [el('div', { class: 'pop-label' }, 'Pages'), ...pages.map(([k, v]) => el('a', { class: 'pop-item', href: `#${k}`, role: 'option' }, icon('chevron-right'), v))] : []),
      ...(devices.length || pages.length ? [] : [el('div', { class: 'pop-label' }, `Nothing matches "${gs.value.trim()}"`)]));
    box.hidden = false;
  }
  function closeSearch() { gs.value = ''; $('gsearch-results').hidden = true; }
  gs.addEventListener('input', searchResults);
  gs.addEventListener('focus', searchResults);
  gs.addEventListener('keydown', (e) => {
    const items = [...$('gsearch-results').querySelectorAll('.pop-item')];
    if (e.key === 'Enter' && items[0]) { e.preventDefault(); location.hash = items[0].getAttribute('href').slice(1); closeSearch(); gs.blur(); }
    if (e.key === 'ArrowDown' && items[0]) { e.preventDefault(); items[0].focus(); }
    if (e.key === 'Escape') { closeSearch(); gs.blur(); }
  });
  $('gsearch-results').addEventListener('keydown', (e) => {
    const items = [...$('gsearch-results').querySelectorAll('.pop-item')];
    const at = items.indexOf(document.activeElement);
    if (e.key === 'ArrowDown') { e.preventDefault(); items[Math.min(at + 1, items.length - 1)]?.focus(); }
    if (e.key === 'ArrowUp') { e.preventDefault(); if (at <= 0) gs.focus(); else items[at - 1].focus(); }
    if (e.key === 'Escape') { closeSearch(); gs.focus(); }
  });
  $('gsearch-results').addEventListener('click', (e) => { if (e.target.closest('.pop-item')) closeSearch(); });
  document.addEventListener('click', (e) => {
    if (!e.target.closest('#gsearch')) $('gsearch-results').hidden = true;
    if (!e.target.closest('.user-menu')) { $('me-menu').hidden = true; $('me-avatar').setAttribute('aria-expanded', 'false'); }
  });
  document.addEventListener('keydown', (e) => {
    if (e.key === '/' && !e.target.closest('input, textarea, select') && !document.querySelector('dialog[open]') && !$('shell').hidden && !drawer) {
      e.preventDefault();
      gs.focus();
    }
  });

  // Account menu
  $('me-avatar').addEventListener('click', () => {
    const m = $('me-menu');
    m.hidden = !m.hidden;
    $('me-avatar').setAttribute('aria-expanded', String(!m.hidden));
    if (!m.hidden) m.querySelector('.pop-item')?.focus();
  });
  $('me-menu').addEventListener('click', (e) => { if (e.target.closest('.pop-item')) $('me-menu').hidden = true; });
  $('me-menu').addEventListener('keydown', (e) => { if (e.key === 'Escape') { $('me-menu').hidden = true; $('me-avatar').focus(); } });
  $('me-security').addEventListener('click', () => openSecurity());

  // ---------- Data shared by every page ----------

  // Settled after the first load: a link straight to a device can be quicker than the settings its page needs.
  let sharedReady;
  const sharedData = new Promise((resolve) => { sharedReady = resolve; });

  async function loadDevices() {
    try {
      [state.devices, state.settings, state.server, state.updates] =
        await Promise.all([api('devices'), api('settings/agent'), api('server'), api('updates')]);
      let assets, facts;
      [state.groups, state.alerts, state.agentUpdates, state.security, assets, facts] =
        await Promise.all([api('groups'), api('alerts'), api('agent-updates'), api('security').catch(() => null), api('assets').catch(() => []),
          api('devices/facts').catch(() => [])]);
      state.assets = new Map(assets.map((a) => [a.deviceId, a]));
      state.facts = new Map(facts.map((f) => [f.id, f]));
      sharedReady();
    } catch (e) {
      if (e?.message !== 'signin_required') { $('conn').textContent = 'Can\'t reach the server'; $('conn').classList.add('down'); }
      return;
    }
    $('conn').textContent = 'Connected';
    $('conn').classList.remove('down');
    $('version').textContent = `v${state.server.version}`;
    renderStats();
    renderDevices();
    if (!$('view-overview').hidden) renderOverview();
  }

  /** Is a newer agent available for this PC? */
  function outdated(d) {
    const v = state.agentUpdates?.available?.version;
    if (!v || !d.agentVersion) return false;
    const a = v.split('.').map(Number), b = d.agentVersion.split('.').map(Number);
    for (let i = 0; i < 3; i++) { if ((a[i] || 0) !== (b[i] || 0)) return (a[i] || 0) > (b[i] || 0); }
    return false;
  }

  const plural = (n, one, many = `${one}s`) => `${n} ${n === 1 ? one : many}`;
  const problemsFor = (id) => state.alerts?.active?.filter((p) => p.deviceId === id) ?? [];
  const scoreOf = (id) => state.security?.devices?.find((x) => x.id === id)?.score ?? null;
  const scoreClass = (n) => (n == null ? 'muted' : n >= 80 ? 'ok' : n >= 60 ? 'warn' : 'bad');
  const hostOf = (id) => state.devices.find((d) => d.id === id)?.hostname ?? 'a removed PC';
  function scoreBadge(score, title) {
    return el('span', { class: `score ${scoreClass(score)}`, title: title ?? (score == null ? 'Not reported yet' : `Security score ${score} out of 100`) }, score == null ? '–' : String(score));
  }

  function renderStats() {
    const active = state.devices.filter((d) => !d.revoked);
    const online = active.filter(isOnline).length;
    $('s-total').textContent = active.length;
    $('s-total-note').textContent = active.length ? `In ${plural(state.groups.length, 'group')}` : 'None enrolled yet';
    $('s-online').textContent = online;
    $('s-online-note').textContent = active.length ? `${Math.round((online / active.length) * 100)}% of devices` : '';
    const problems = state.alerts?.active ?? [];
    const pcs = new Set(problems.map((p) => p.deviceId)).size;
    $('s-attention').textContent = pcs;
    $('s-attention').className = `value ${pcs ? 'warn' : ''}`;
    $('s-attention-note').textContent = pcs ? plural(problems.length, 'problem') : 'All clear';
    $('s-attention-note').className = `note ${pcs ? '' : 'ok'}`;
    const waiting = state.updates.length;
    const updPcs = new Set(state.updates.flatMap((u) => u.devices.map((d) => d.id))).size;
    $('s-updates').textContent = waiting;
    $('s-updates-note').textContent = waiting ? `On ${plural(updPcs, 'PC')}` : 'All up to date';
    const avg = state.security?.average ?? null;
    $('s-score').textContent = avg ?? '–';
    $('s-score').className = `value ${avg == null ? '' : scoreClass(avg)}`;
    $('s-score-note').textContent = avg == null ? 'Not reported yet' : 'Average, out of 100';
    $('nav-updates').textContent = waiting;
    $('nav-updates').hidden = waiting === 0;
    const threats = problems.filter((p) => p.kind === 'threat_found').length;
    $('nav-threats').textContent = threats;
    $('nav-threats').hidden = threats === 0;
    $('nav-alerts').textContent = problems.length;
    $('nav-alerts').hidden = problems.length === 0;
    $('top-alerts').textContent = problems.length;
    $('top-alerts').hidden = problems.length === 0;
  }

  /** Admins and technicians can work on PCs; only admins change groups, configurations and settings. */
  const canAct = () => state.me?.role === 'admin' || state.me?.role === 'technician';
  const isFullAdmin = () => state.me?.role === 'admin';

  // ---------- Overview ----------

  // One-time question: who installs Windows updates? Admins only, until answered.
  async function loadServerSetup() {
    const form = $('server-setup');
    if (!isFullAdmin()) { form.hidden = true; return false; }
    const r = await api('setup/server').catch(() => null);
    form.hidden = !r || r.done;
    if (form.hidden) return false;
    const n = await api('server/network').catch(() => null);
    if (!$('ss-home').value) $('ss-home').value = n?.homeUrl ?? n?.effectiveHomeUrl ?? '';
    if (!$('ss-proxies').value && n?.proxiesSeen?.length) $('ss-proxies').value = n.proxiesSeen.join(', ');
    return true;
  }
  $('server-setup').addEventListener('submit', async (e) => {
    e.preventDefault();
    const anywhere = $('ss-console').value === 'any';
    if (anywhere && !await ask('Open the console from anywhere?',
      'Anyone who can reach this server can then see the sign-in page. They still need a password and two-step code.', { ok: 'Open from anywhere' })) return;
    await api('server/network', { method: 'PUT', body: JSON.stringify({
      homeUrl: $('ss-home').value.trim() || null, consoleNetworks: anywhere ? 'any' : null, trustedProxies: $('ss-proxies').value.trim() || null }) });
    await api('server/internet-address', { method: 'PUT', body: JSON.stringify({ url: $('ss-internet').value.trim() || null }) });
    await api('setup/server', { method: 'PUT' });
    state.server = await api('server');
    $('server-setup').hidden = true;
    toast('Saved. Next: how Windows updates should be handled.', 'ok');
    loadUpdatesChoice();
  });
  $('ss-skip').addEventListener('click', async () => {
    await api('setup/server', { method: 'PUT' });
    $('server-setup').hidden = true;
    toast('You can set addresses any time under Agent settings.', 'ok');
    loadUpdatesChoice();
  });

  async function loadUpdatesChoice() {
    const box = $('updates-choice');
    if (!isFullAdmin() || !$('server-setup').hidden) { box.hidden = true; return; }
    const r = await api('setup/updates-choice').catch(() => null);
    box.hidden = !r || r.choice != null;
  }
  for (const b of document.querySelectorAll('#updates-choice [data-choice]')) {
    b.addEventListener('click', async () => {
      const r = await api('setup/updates-choice', { method: 'PUT', body: JSON.stringify({ choice: b.dataset.choice }) });
      $('updates-choice').hidden = true;
      toast(b.dataset.choice === 'devicehaven'
        ? `Only DeviceHaven installs Windows updates now${r.devices ? ` (${plural(r.devices, 'PC')} pick it up at their next check-in)` : ''}.`
        : 'Windows keeps installing updates by itself.', 'ok');
    });
  }

  async function loadOverview() {
    loadServerSetup().then(() => loadUpdatesChoice());
    renderOverview();
    if (!isFullAdmin()) return;
    try { renderActivity(await api('audit?take=7')); } catch { /* shown elsewhere */ }
  }

  function emptyRow(text, name = 'circle-check') {
    return el('div', { class: 'list-empty' }, icon(name), text);
  }

  function renderOverview() {
    if (!state.server) return;
    const active = state.devices.filter((d) => !d.revoked);
    const problems = [...(state.alerts?.active ?? [])].sort((a, b) => new Date(b.since) - new Date(a.since));
    $('ov-attention').replaceChildren(...(problems.length ? problems.slice(0, 6).map((p) => el('a', { class: 'list-row', href: `#device/${p.deviceId}` },
      el('span', { class: `dot ${p.kind === 'offline' || p.kind === 'restart_overdue' ? 'warn' : 'bad'}` }),
      el('div', { class: 'grow' }, el('strong', {}, p.hostname), el('span', { class: 'sub-line' }, `${kindNames[p.kind] ?? p.title}: ${p.message}`)),
      el('span', { class: 'meta' }, ago(p.since)))) : [emptyRow('No problems on any PC.')]));

    const recent = [...active].sort((a, b) => (isOnline(b) - isOnline(a)) || new Date(b.lastSeen ?? 0) - new Date(a.lastSeen ?? 0)).slice(0, 6);
    $('ov-devices').replaceChildren(...(recent.length ? recent.map((d) => el('a', { class: 'list-row', href: `#device/${d.id}` },
      el('span', { class: `dot ${isOnline(d) ? 'ok' : ''}`, title: isOnline(d) ? 'Online' : 'Offline' }),
      el('div', { class: 'grow' }, el('strong', {}, d.hostname), el('span', { class: 'sub-line' }, [d.osName, d.groupName].filter(Boolean).join(', '))),
      scoreBadge(scoreOf(d.id)),
      el('span', { class: 'meta' }, isOnline(d) ? 'Online' : ago(d.lastSeen)))) : [emptyRow('No devices yet. Add your first PC to get started.', 'monitor')]));

    const sec = state.security;
    const scored = sec?.devices ?? [];
    const buckets = [
      ['Good (80 and up)', scored.filter((d) => d.score != null && d.score >= 80).length, ''],
      ['Fair (60 to 79)', scored.filter((d) => d.score != null && d.score >= 60 && d.score < 80).length, 'warn'],
      ['At risk (under 60)', scored.filter((d) => d.score != null && d.score < 60).length, 'bad'],
      ['Not reported', scored.filter((d) => d.score == null).length, 'muted'],
    ];
    const total = Math.max(1, scored.length);
    const worst = [...(sec?.checks ?? [])].filter((c) => c.failed > 0).sort((a, b) => b.failed - a.failed)[0];
    $('ov-security').replaceChildren(...buckets.map(([label, n, cls]) => {
      const fill = el('i', { class: cls });
      fill.style.width = `${(n / total) * 100}%`;
      return el('div', { class: 'bar-row' }, el('span', {}, label), el('strong', {}, String(n)), el('span', { class: 'track' }, fill));
    }), ...(worst ? [el('p', { class: 'muted small' }, `Most common problem: ${worst.title} (${plural(worst.failed, 'PC')}).`)] : []));

    const apps = state.updates.filter((u) => u.kind === 'app');
    const wins = state.updates.filter((u) => u.kind === 'windows');
    const pkgs = state.updates.filter((u) => u.kind === 'linux');
    const macs = state.updates.filter((u) => u.kind === 'macos');
    const security = [...wins, ...pkgs, ...macs].filter((u) => /critical|important|security/i.test(`${u.severity ?? ''} ${u.title}`));
    const waiting = state.updates.filter((u) => u.devices.some((d) => d.approvalStatus !== 'approved'));
    const failed = state.updates.filter((u) => u.devices.some((d) => d.approvalStatus === 'failed'));
    const row = (name, label, n, cls = '') => el('a', { class: 'list-row', href: '#updates' }, icon(name, cls), el('span', { class: 'grow' }, label), el('strong', {}, String(n)));
    $('ov-updates').replaceChildren(
      row('app-window', 'App updates', apps.length),
      row('refresh-cw', 'Windows updates', wins.length),
      ...(pkgs.length ? [row('server', 'Linux packages', pkgs.length)] : []),
      ...(macs.length ? [row('laptop', 'macOS updates', macs.length)] : []),
      row('shield-check', 'Security and critical', security.length, security.length ? 'ico-warn' : ''),
      row('clock', 'Waiting for your approval', waiting.length),
      ...(failed.length ? [row('circle-alert', 'Failed to install', failed.length, 'ico-bad')] : []));
  }

  function renderActivity(entries) {
    $('ov-activity').replaceChildren(...(entries.length ? entries.map((a) => {
      const t = auditText(a);
      return el('div', { class: 'list-row' }, icon(t.icon),
        el('div', { class: 'grow' }, el('span', {}, t.text), el('span', { class: 'sub-line' }, [a.actor, t.target].filter(Boolean).join(', '))),
        el('span', { class: 'meta' }, ago(a.at)));
    }) : [emptyRow('Nothing yet.', 'scroll-text')]));
  }

  // ---------- Devices ----------

  let deviceFilter = 'all';
  const selected = new Set();
  function setDeviceFilter(f) { deviceFilter = ['all', 'online', 'offline', 'attention'].includes(f) ? f : 'all'; }
  $('dv-filter').addEventListener('click', (e) => {
    const b = e.target.closest('button[data-filter]');
    if (!b) return;
    deviceFilter = b.dataset.filter;
    renderDevices();
  });
  $('dv-group').addEventListener('change', renderDevices);
  $('dv-tag').addEventListener('change', renderDevices);
  const assetText = (id) => { const a = assetOf(id); return a ? [a.assetTag, a.assignedTo, a.location, a.supplier, ...(a.tags ?? [])].filter(Boolean).join(' ') : ''; };
  $('search').addEventListener('input', renderDevices);

  function deviceMenu(d, anchor) {
    const admin = canAct();
    return [
      { label: 'Open', icon: 'chevron-right', href: `#device/${d.id}` },
      admin && platformOf(d) !== 'linux' ? { label: 'Remote screen', icon: 'screen-share', onclick: () => openRemote(d, false) } : null,
      admin ? { label: 'Send message', icon: 'message-square', onclick: () => openMessage([d.id]) } : null,
      admin ? { label: 'Request restart', icon: 'rotate-ccw', onclick: () => openRestart([d.id]) } : null,
      admin ? { label: 'Scan now', icon: 'scan-search', onclick: () => scanDevices([d.id]) } : null,
      admin && isWindowsPc(d) ? { label: 'Driver and BIOS updates', icon: 'cpu', onclick: () => driverUpdates([d.id]) } : null,
      admin && !isOnline(d) ? { label: 'Wake up', icon: 'power', onclick: () => wakeDevices([d.id]) } : null,
      admin ? { label: 'Move to group', icon: 'layers', onclick: () => groupMenu(anchor, [d.id]) } : null,
      admin ? '-' : null,
      admin ? { label: 'Remove device', icon: 'trash-2', danger: true, onclick: () => removeDevice(d) } : null,
    ];
  }

  // The device list's columns. text() is what export writes and what sorting falls back to;
  // sort() gives a number or string to order by; cell() draws it when it needs more than text.
  const factsOf = (id) => state.facts?.get(id) ?? null;
  const gbText = (n) => (n == null ? '' : `${Number.isInteger(n) ? n : n.toFixed(1)} GB`);
  const onOff = (v) => (v == null ? '' : v ? 'On' : 'Off');
  const shortDate = (iso) => (iso ? new Date(iso).toLocaleDateString([], { dateStyle: 'medium' }) : '');
  const ipNumber = (ip) => (ip && /^\d+\.\d+\.\d+\.\d+$/.test(ip) ? ip.split('.').reduce((n, x) => n * 256 + Number(x), 0) : null);
  let scoreMap = new Map();

  const deviceColumns = [
    { key: 'name', label: 'Name', fixed: true, text: (d) => d.hostname, sort: (d) => d.hostname,
      cell: (d) => el('div', { class: 'dev-name' }, el('span', { class: 'os', title: platformText(d) }, icon(platformIcon(d))),
        el('div', {}, el('a', { class: 'name', href: `#device/${d.id}` }, d.hostname),
          ...(assetOf(d.id)?.tags ?? []).slice(0, 3).map((t) => el('span', { class: 'pill tag' }, t)),
          el('span', { class: 'sub-line' }, [d.osName, assetOf(d.id)?.assignedTo].filter(Boolean).join(', ')))) },
    { key: 'status', label: 'Status', text: (d) => [isOnline(d) ? 'Online' : 'Offline', problemsFor(d.id).length ? plural(problemsFor(d.id).length, 'problem') : ''].filter(Boolean).join(', '),
      sort: (d) => (isOnline(d) ? 0 : 1000) - problemsFor(d.id).length,
      cell: (d) => {
        const on = isOnline(d), probs = problemsFor(d.id);
        return [el('span', { class: `status ${on ? 'ok' : 'off'}` }, on ? 'Online' : 'Offline'),
          d.live ? el('span', { class: 'pill live', title: 'Live connection: jobs start within seconds' }, 'Live') : null,
          probs.length ? el('span', { class: 'pill warn', title: probs.map((p) => kindNames[p.kind] ?? p.title).join('\n') }, plural(probs.length, 'problem')) : null];
      } },
    { key: 'group', label: 'Group', text: (d) => d.groupName ?? 'Everyone' },
    { key: 'security', label: 'Security score', short: 'Security', text: (d) => (scoreMap.get(d.id) ?? '') + '', sort: (d) => scoreMap.get(d.id) ?? null,
      cell: (d) => scoreBadge(scoreMap.get(d.id) ?? null) },
    { key: 'user', label: 'Signed-in user', text: (d) => factsOf(d.id)?.loggedOnUser ?? '' },
    { key: 'assigned', label: 'Assigned to', text: (d) => assetOf(d.id)?.assignedTo ?? '' },
    { key: 'maker', label: 'Manufacturer', text: (d) => factsOf(d.id)?.manufacturer ?? '' },
    { key: 'model', label: 'Model', text: (d) => factsOf(d.id)?.model ?? '' },
    { key: 'serial', label: 'Serial number', text: (d) => factsOf(d.id)?.serial ?? '' },
    { key: 'os', label: 'Operating system', short: 'System', text: (d) => d.osName ?? '' },
    { key: 'platform', label: 'Kind of computer', short: 'Kind', text: (d) => platformText(d) },
    { key: 'build', label: 'System version', short: 'Version', text: (d) => factsOf(d.id)?.osBuild ?? d.osVersion ?? '' },
    { key: 'cpu', label: 'Processor', text: (d) => factsOf(d.id)?.cpu ?? '' },
    { key: 'memory', label: 'Memory', text: (d) => gbText(factsOf(d.id)?.memoryGb), sort: (d) => factsOf(d.id)?.memoryGb ?? null },
    { key: 'disk', label: 'System disk free', short: 'Disk free',
      text: (d) => { const f = factsOf(d.id); return f?.diskFreeGb == null ? '' : `${gbText(f.diskFreeGb)} (${f.diskFreePercent}%)`; },
      sort: (d) => factsOf(d.id)?.diskFreePercent ?? null, warn: (d) => (factsOf(d.id)?.diskFreePercent ?? 100) < 10 },
    { key: 'bitlocker', label: 'BitLocker', text: (d) => onOff(factsOf(d.id)?.bitLocker), bad: (d) => factsOf(d.id)?.bitLocker === false },
    { key: 'defender', label: 'Defender real-time protection', short: 'Defender', text: (d) => onOff(factsOf(d.id)?.defender), bad: (d) => factsOf(d.id)?.defender === false },
    { key: 'tpm', label: 'TPM', text: (d) => onOff(factsOf(d.id)?.tpm), bad: (d) => factsOf(d.id)?.tpm === false },
    { key: 'updates', label: 'Updates waiting', short: 'Updates',
      text: (d) => { const f = factsOf(d.id); if (!f) return ''; const n = f.windowsUpdates + f.appUpdates; return n ? `${n}${f.securityUpdates ? ` (${f.securityUpdates} security)` : ''}` : 'None'; },
      sort: (d) => { const f = factsOf(d.id); return f ? f.securityUpdates * 10000 + f.windowsUpdates + f.appUpdates : null; },
      bad: (d) => (factsOf(d.id)?.securityUpdates ?? 0) > 0 },
    { key: 'failed', label: 'Failed updates', text: (d) => (factsOf(d.id) ? String(factsOf(d.id).failedUpdates) : ''), sort: (d) => factsOf(d.id)?.failedUpdates ?? null,
      bad: (d) => (factsOf(d.id)?.failedUpdates ?? 0) > 0 },
    { key: 'vulns', label: 'Known vulnerabilities', short: 'Vulnerabilities',
      text: (d) => { const f = factsOf(d.id); if (f?.vulnerabilities == null) return ''; return f.vulnerabilities ? `${f.vulnerabilities}${f.exploitedVulnerabilities ? ` (${f.exploitedVulnerabilities} exploited)` : ''}` : 'None'; },
      sort: (d) => { const f = factsOf(d.id); return f?.vulnerabilities == null ? null : f.exploitedVulnerabilities * 100000 + f.vulnerabilities; },
      bad: (d) => (factsOf(d.id)?.exploitedVulnerabilities ?? 0) > 0, warn: (d) => (factsOf(d.id)?.vulnerabilities ?? 0) > 0 },
    { key: 'reboot', label: 'Restart needed', text: (d) => (factsOf(d.id) ? (factsOf(d.id).rebootPending ? 'Yes' : 'No') : ''), warn: (d) => factsOf(d.id)?.rebootPending === true },
    { key: 'lastScan', label: 'Last update scan', text: (d) => (factsOf(d.id)?.updatesAt ? ago(factsOf(d.id).updatesAt) : ''), sort: (d) => (factsOf(d.id)?.updatesAt ? -new Date(factsOf(d.id).updatesAt) : null) },
    { key: 'agent', label: 'Agent version', short: 'Agent', text: (d) => d.agentVersion ?? '',
      cell: (d) => [d.agentVersion, outdated(d) ? el('span', { class: 'pill', title: `Agent ${state.agentUpdates.available.version} is available` }, 'Update') : null] },
    { key: 'lastSeen', label: 'Last seen', text: (d) => (isOnline(d) ? 'Now' : ago(d.lastSeen)), sort: (d) => (d.lastSeen ? -new Date(d.lastSeen) : null) },
    { key: 'ip', label: 'IP address', text: (d) => d.primaryIp ?? d.lastIp ?? '', sort: (d) => ipNumber(d.primaryIp ?? d.lastIp) ?? (d.primaryIp ?? d.lastIp ?? null) },
    { key: 'location', label: 'Location', text: (d) => assetOf(d.id)?.location ?? '' },
    { key: 'assetTag', label: 'Asset tag', text: (d) => assetOf(d.id)?.assetTag ?? '' },
    { key: 'tags', label: 'Tags', text: (d) => (assetOf(d.id)?.tags ?? []).join(', ') },
    { key: 'enrolled', label: 'Added', text: (d) => shortDate(d.enrolledAt), sort: (d) => (d.enrolledAt ? new Date(d.enrolledAt).getTime() : null) },
  ];
  const columnByKey = new Map(deviceColumns.map((c) => [c.key, c]));
  const standardLayout = () => ({ columns: ['name', 'status', 'group', 'security', 'user', 'updates', 'agent', 'lastSeen', 'ip'], sort: { key: 'name', dir: 'asc' } });

  function cleanLayout(x) {
    const base = standardLayout();
    const columns = Array.isArray(x?.columns) ? x.columns.filter((k) => columnByKey.has(k)) : base.columns;
    if (!columns.includes('name')) columns.unshift('name');
    const sort = x?.sort && columnByKey.has(x.sort.key) ? { key: x.sort.key, dir: x.sort.dir === 'desc' ? 'desc' : 'asc' } : base.sort;
    return { columns: [...new Set(columns)], sort };
  }
  let deviceLayout = standardLayout();
  try { deviceLayout = cleanLayout(JSON.parse(localStorage.getItem('dh-devices-layout') ?? 'null')); } catch { /* storage unavailable */ }
  function keepLayout() { try { localStorage.setItem('dh-devices-layout', JSON.stringify(deviceLayout)); } catch { /* ignore */ } }

  function compareBy(col, dir) {
    const value = col.sort ?? col.text;
    const m = dir === 'desc' ? -1 : 1;
    return (a, b) => {
      const x = value(a), y = value(b);
      const xe = x == null || x === '', ye = y == null || y === '';
      if (xe || ye) return xe && ye ? a.hostname.localeCompare(b.hostname) : xe ? 1 : -1;
      const r = typeof x === 'number' && typeof y === 'number' ? x - y : String(x).localeCompare(String(y), undefined, { numeric: true, sensitivity: 'base' });
      return r * m || a.hostname.localeCompare(b.hostname);
    };
  }

  function renderDeviceHead(rows) {
    const admin = canAct();
    const all = el('input', { type: 'checkbox', id: 'dv-all', 'aria-label': 'Select every PC in the list' });
    all.checked = rows.length > 0 && rows.every((d) => selected.has(d.id));
    all.indeterminate = !all.checked && rows.some((d) => selected.has(d.id));
    all.addEventListener('change', () => {
      for (const d of rows) { if (all.checked) selected.add(d.id); else selected.delete(d.id); }
      renderDevices();
    });
    $('dv-head').replaceChildren(
      el('th', { class: 'check' }, admin ? all : null),
      ...deviceLayout.columns.map((k) => {
        const c = columnByKey.get(k);
        const on = deviceLayout.sort.key === k;
        return el('th', { 'aria-sort': on ? (deviceLayout.sort.dir === 'asc' ? 'ascending' : 'descending') : 'none' },
          el('button', { type: 'button', class: 'th-sort', title: `Sort by ${c.label.toLowerCase()}`, onclick: () => {
            deviceLayout.sort = { key: k, dir: on && deviceLayout.sort.dir === 'asc' ? 'desc' : 'asc' };
            keepLayout();
            renderDevices();
          } }, c.short ?? c.label));
      }),
      el('th', {}, el('span', { class: 'sr' }, 'Actions')));
  }

  function deviceRows() {
    const active = state.devices.filter((d) => !d.revoked);
    const attention = (d) => problemsFor(d.id).length > 0;
    const g = $('dv-group').value, tag = $('dv-tag').value;
    const term = $('search').value.trim().toLowerCase();
    const shown = deviceLayout.columns.map((k) => columnByKey.get(k));
    const rows = active.filter((d) =>
      (deviceFilter === 'all' || (deviceFilter === 'online' && isOnline(d)) || (deviceFilter === 'offline' && !isOnline(d)) || (deviceFilter === 'attention' && attention(d))) &&
      (!g || String(d.groupId) === g) &&
      (!tag || (assetOf(d.id)?.tags ?? []).includes(tag)) &&
      (!term || `${d.hostname} ${d.computerName ?? ''} ${d.osName} ${d.groupName ?? ''} ${d.primaryIp ?? ''} ${d.lastIp ?? ''} ${assetText(d.id)} ${shown.map((c) => c.text(d)).join(' ')}`.toLowerCase().includes(term)));
    const col = columnByKey.get(deviceLayout.sort.key) ?? columnByKey.get('name');
    return { active, rows: rows.sort(compareBy(col, deviceLayout.sort.dir)) };
  }

  function renderDevices() {
    const active = state.devices.filter((d) => !d.revoked);
    scoreMap = new Map((state.security?.devices ?? []).map((x) => [x.id, x.score]));
    $('dvc-all').textContent = active.length;
    $('dvc-online').textContent = active.filter(isOnline).length;
    $('dvc-offline').textContent = active.filter((d) => !isOnline(d)).length;
    $('dvc-attention').textContent = active.filter((d) => problemsFor(d.id).length > 0).length;
    $('dv-filter').querySelectorAll('button').forEach((b) => b.setAttribute('aria-selected', String(b.dataset.filter === deviceFilter)));
    const g = $('dv-group');
    const gv = pendingGroup ?? g.value;
    g.replaceChildren(el('option', { value: '' }, 'All groups'), ...state.groups.map((x) => el('option', { value: x.id }, x.name)));
    g.value = state.groups.some((x) => String(x.id) === String(gv)) ? String(gv) : '';
    const tagBox = $('dv-tag');
    const tags = [...new Set([...(state.assets?.values() ?? [])].flatMap((a) => a.tags ?? []))].sort((a, b) => a.localeCompare(b));
    const tv = pendingTag ?? tagBox.value;
    tagBox.replaceChildren(el('option', { value: '' }, 'All tags'), ...tags.map((t) => el('option', { value: t }, t)));
    tagBox.value = tags.includes(tv) ? tv : '';
    tagBox.hidden = tags.length === 0;
    pendingGroup = pendingTag = null;

    const { rows } = deviceRows();
    for (const id of [...selected]) if (!active.some((d) => d.id === id)) selected.delete(id);
    const admin = canAct();
    const shown = deviceLayout.columns.map((k) => columnByKey.get(k));
    renderDeviceHead(rows);
    $('devices').replaceChildren(...rows.map((d) => {
      const box = el('input', { type: 'checkbox', 'aria-label': `Select ${d.hostname}` });
      box.checked = selected.has(d.id);
      box.addEventListener('change', () => {
        if (box.checked) selected.add(d.id); else selected.delete(d.id);
        tr.classList.toggle('selected', box.checked);
        const all = $('dv-all');
        if (all) { all.checked = rows.every((x) => selected.has(x.id)); all.indeterminate = !all.checked && rows.some((x) => selected.has(x.id)); }
        syncBulk();
      });
      const tr = el('tr', { class: selected.has(d.id) ? 'selected' : '' },
        el('td', { class: 'check' }, admin ? box : null),
        ...shown.map((c) => {
          const v = c.cell ? c.cell(d) : c.text(d);
          return el('td', { class: [c.key === 'name' ? '' : 'nowrap', c.bad?.(d) ? 'bad-cell' : c.warn?.(d) ? 'warn-cell' : ''].join(' ').trim() }, ...(Array.isArray(v) ? v : [v === '' ? el('span', { class: 'muted' }, '–') : v]));
        }),
        el('td', { class: 'actions-cell' }, moreMenu((b) => deviceMenu(d, b), `Actions for ${d.hostname}`)));
      return clickableRow(tr, () => openDevice(d.id));
    }));
    $('empty').hidden = active.length > 0;
    $('dv-none').hidden = !(active.length && rows.length === 0);
    $('dv-showing').textContent = active.length ? (rows.length === active.length ? `${plural(active.length, 'device')}` : `Showing ${rows.length} of ${plural(active.length, 'device')}`) : '';
    $('dv-view-name').textContent = currentView ? `${currentView.name}${viewChanged() ? ' (changed)' : ''}` : 'Standard view';
    syncBulk();
  }

  // ---------- Saved views ----------

  let savedViews = [];
  let currentView = null;
  let pendingGroup = null, pendingTag = null;

  function viewState() {
    return { filter: deviceFilter, group: $('dv-group').value || null, tag: $('dv-tag').value || null, search: $('search').value.trim() || null,
      columns: deviceLayout.columns, sort: deviceLayout.sort };
  }

  function viewChanged() {
    if (!currentView) return false;
    const a = viewState(), b = currentView.state ?? {};
    return (a.filter ?? 'all') !== (b.filter ?? 'all') || (a.group ?? '') !== String(b.group ?? '') || (a.tag ?? '') !== (b.tag ?? '')
      || (a.search ?? '') !== (b.search ?? '') || JSON.stringify(a.columns) !== JSON.stringify(cleanLayout(b).columns)
      || JSON.stringify(a.sort) !== JSON.stringify(cleanLayout(b).sort);
  }

  function applyView(v) {
    currentView = v;
    const s = v?.state ?? {};
    setDeviceFilter(s.filter ?? 'all');
    pendingGroup = s.group ?? '';
    pendingTag = s.tag ?? '';
    $('search').value = s.search ?? '';
    deviceLayout = v ? cleanLayout(s) : standardLayout();
    keepLayout();
    renderDevices();
  }

  async function loadViews() {
    savedViews = await api('views/devices').catch(() => savedViews);
    if (currentView) currentView = savedViews.find((v) => v.id === currentView.id) ?? null;
    return savedViews;
  }

  async function openViewsMenu(anchor) {
    await loadViews();
    const me = state.me?.name?.toLowerCase();
    const admin = canAct();
    const canDelete = currentView && (currentView.owner.toLowerCase() === me || (currentView.shared && admin));
    openMenu(anchor, [
      { label: 'Views' },
      { label: 'Standard view', icon: currentView ? 'list' : 'check', sub: 'Every device, standard columns', onclick: () => applyView(null) },
      ...savedViews.map((v) => ({ label: v.name, icon: currentView?.id === v.id ? 'check' : 'list',
        sub: v.shared ? (v.owner.toLowerCase() === me ? 'Shared by you' : `Shared by ${v.owner}`) : 'Only you', onclick: () => applyView(v) })),
      '-',
      { label: currentView && currentView.owner.toLowerCase() === me ? `Save changes to ${currentView.name}` : 'Save as a view…', icon: 'plus', onclick: () => openSaveView() },
      currentView && currentView.owner.toLowerCase() === me ? { label: 'Save as a new view…', icon: 'plus', onclick: () => openSaveView(true) } : null,
      canDelete ? { label: `Delete ${currentView.name}`, icon: 'trash-2', danger: true, onclick: () => deleteView(currentView) } : null,
    ]);
  }

  let savingNew = false;
  async function openSaveView(asNew = false) {
    const me = state.me?.name?.toLowerCase();
    const mine = currentView && currentView.owner.toLowerCase() === me;
    if (mine && !asNew) { await saveView(currentView.name, currentView.shared); return; }
    savingNew = true;
    $('vf-name').value = '';
    $('vf-shared').checked = false;
    openDrawer($('view-form'), 'Save this view', { onClose: () => { savingNew = false; } });
    $('vf-name').focus();
  }

  async function saveView(name, shared) {
    const v = await api('views/devices', { method: 'POST', body: JSON.stringify({ name, shared, state: viewState() }) });
    currentView = v;
    await loadViews();
    toast(`Saved the view ${v.name}.${v.shared ? ' Every technician can use it.' : ''}`, 'ok');
    renderDevices();
  }

  $('view-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const name = $('vf-name').value.trim();
    if (!name) return;
    await saveView(name, isFullAdmin() && $('vf-shared').checked);
    closeDrawer();
  });
  $('vf-cancel').addEventListener('click', () => closeDrawer());

  async function deleteView(v) {
    if (!(await ask(`Delete the view ${v.name}?`, v.shared ? 'It\'s shared, so it goes for every technician. The devices themselves aren\'t changed.' : 'The devices themselves aren\'t changed.', { ok: 'Delete view', danger: true }))) return;
    await api(`views/${v.id}`, { method: 'DELETE' });
    if (currentView?.id === v.id) currentView = null;
    await loadViews();
    toast(`Deleted the view ${v.name}.`, 'ok');
    renderDevices();
  }

  $('dv-views').addEventListener('click', (e) => openViewsMenu(e.currentTarget));

  // ---------- Choosing columns ----------

  function renderColumnList() {
    const order = [...deviceLayout.columns, ...deviceColumns.map((c) => c.key).filter((k) => !deviceLayout.columns.includes(k))];
    $('dvcol-list').replaceChildren(...order.map((k) => {
      const c = columnByKey.get(k);
      const on = deviceLayout.columns.includes(k);
      const at = deviceLayout.columns.indexOf(k);
      const box = el('input', { type: 'checkbox', id: `dvcol-${k}` });
      box.checked = on;
      box.disabled = !!c.fixed;
      box.addEventListener('change', () => {
        deviceLayout.columns = box.checked ? [...deviceLayout.columns, k] : deviceLayout.columns.filter((x) => x !== k);
        changed();
      });
      const move = (by) => {
        const list = [...deviceLayout.columns];
        const to = at + by;
        if (to < 1 || to >= list.length) return;
        [list[at], list[to]] = [list[to], list[at]];
        deviceLayout.columns = list;
        changed();
        $(`dvcol-${k}`)?.closest('li')?.querySelector(by < 0 ? '.up' : '.down')?.focus();
      };
      return el('li', { class: on ? 'on' : '' },
        el('label', { for: `dvcol-${k}` }, box, c.label),
        on && !c.fixed ? el('span', { class: 'move' },
          el('button', { type: 'button', class: 'btn icon ghost small up', 'aria-label': `Move ${c.label} left`, disabled: at <= 1 ? '' : null, onclick: () => move(-1) }, icon('chevron-up', 'sm')),
          el('button', { type: 'button', class: 'btn icon ghost small down', 'aria-label': `Move ${c.label} right`, disabled: at >= deviceLayout.columns.length - 1 ? '' : null, onclick: () => move(1) }, icon('chevron-down', 'sm'))) : null);
    }));
    function changed() {
      if (!deviceLayout.columns.includes(deviceLayout.sort.key)) deviceLayout.sort = { key: 'name', dir: 'asc' };
      keepLayout();
      renderColumnList();
      renderDevices();
    }
  }
  $('dv-columns').addEventListener('click', () => { renderColumnList(); openDrawer($('dv-columns-form'), 'Columns'); });
  $('dvcol-done').addEventListener('click', () => closeDrawer());
  $('dvcol-reset').addEventListener('click', () => { deviceLayout = standardLayout(); keepLayout(); renderColumnList(); renderDevices(); });

  // ---------- Export ----------

  $('dv-export').addEventListener('click', () => {
    const { rows } = deviceRows();
    const cols = deviceLayout.columns.map((k) => columnByKey.get(k));
    const q = (s) => (/[",\r\n]/.test(s) || /^[=+\-@]/.test(s) ? `"${(/^[=+\-@]/.test(s) ? `'${s}` : s).replace(/"/g, '""')}"` : s);
    const lines = [cols.map((c) => q(c.label)).join(','), ...rows.map((d) => cols.map((c) => q(String(c.text(d) ?? ''))).join(','))];
    const blob = new Blob(['﻿' + lines.join('\r\n')], { type: 'text/csv;charset=utf-8' });
    const name = (currentView?.name ?? 'devices').toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '') || 'devices';
    const a = el('a', { href: URL.createObjectURL(blob), download: `devicehaven-${name}-${new Date().toISOString().slice(0, 10)}.csv` });
    document.body.append(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(a.href), 10000);
    toast(`Exported ${plural(rows.length, 'device')} with the columns you're showing.`, 'ok');
  });

  // ---------- Compact lists ----------

  function applyCompact(on) {
    document.documentElement.classList.toggle('compact-lists', on);
    $('me-compact').setAttribute('aria-checked', String(on));
  }
  let compactLists = false;
  try { compactLists = localStorage.getItem('dh-compact') === '1'; } catch { /* storage unavailable */ }
  applyCompact(compactLists);
  $('me-compact').addEventListener('click', () => {
    compactLists = !compactLists;
    applyCompact(compactLists);
    try { localStorage.setItem('dh-compact', compactLists ? '1' : '0'); } catch { /* ignore */ }
  });

  // ---------- Deploying configurations to picked PCs ----------

  async function bulkConfigMenu(anchor, ids) {
    const list = state.configurations = await api('configurations').catch(() => state.configurations ?? []);
    if (!list.length) { toast('There are no configurations yet. Build one on the Configurations page first.'); return; }
    const many = ids.length === 1 ? hostOf(ids[0]) : plural(ids.length, 'PC');
    openMenu(anchor, [
      { label: `Deploy to ${many}` },
      ...list.map((c) => ({ label: c.name, icon: configTypes[c.type]?.icon ?? 'sliders', sub: `${c.typeName}${c.paused ? ', paused' : ''}`,
        onclick: () => deployToPicked(c, ids, false) })),
      '-',
      { label: `Leave ${many} out of…`, icon: 'x', onclick: () => openMenu(anchor, [
        { label: `Leave ${many} out of` },
        ...list.map((c) => ({ label: c.name, icon: configTypes[c.type]?.icon ?? 'sliders', sub: c.typeName, onclick: () => deployToPicked(c, ids, true) })),
      ]) },
    ]);
  }

  async function deployToPicked(c, ids, exclude) {
    const r = await api(`configurations/${c.id}/devices`, { method: 'POST', body: JSON.stringify({ deviceIds: ids, exclude }) });
    toast(exclude
      ? `${plural(r.devices, 'PC')} left out of ${c.name}. Its settings come off at the next check-in.`
      : `${c.name} deployed to ${plural(r.devices, 'more PC')}. ${c.paused ? 'It\'s paused, so nothing changes until you resume it.' : 'They apply it at the next check-in.'}`, 'ok');
  }

  function syncBulk() {
    $('bulkbar').hidden = selected.size === 0;
    $('bulk-count').textContent = `${selected.size} selected`;
  }

  async function scanDevices(ids) {
    const body = (kind) => JSON.stringify({ kind, deviceIds: ids });
    const r = await api('commands/broadcast', { method: 'POST', body: body('updates.scan') });
    await api('commands/broadcast', { method: 'POST', body: body('inventory.scan') });
    toast(`Asked ${plural(r.devices, 'PC')} to scan. Results appear within a few minutes.`, 'ok');
  }

  /** Driver, BIOS and firmware updates with the PC maker's own tool. */
  async function driverUpdates(ids) {
    const n = ids.length;
    if (!(await ask(n === 1 ? `Update drivers and BIOS on ${hostOf(ids[0])}?` : `Update drivers and BIOS on ${plural(n, 'PC')}?`,
      'Uses the maker\'s own tool (Dell Command | Update, HP Image Assistant or Lenovo System Update), installing it with winget the first time. '
      + 'BIOS updates finish at the next restart; DeviceHaven doesn\'t restart the PC for you. Other makers get their drivers through Windows Update.',
      { ok: 'Update drivers' }))) return;
    const r = await api('commands/broadcast', { method: 'POST', body: JSON.stringify({ kind: 'drivers.vendor', deviceIds: ids }) });
    toast(`Sent driver and BIOS updates to ${plural(r.devices, 'PC')}. Results show in each PC's Activity.`, 'ok');
  }

  async function wakeDevices(ids) {
    const asleep = ids.filter((id) => { const d = state.devices.find((x) => x.id === id); return d && !isOnline(d); });
    if (!asleep.length) { toast(ids.length === 1 ? 'That PC is already on.' : 'Those PCs are already on.'); return; }
    let last = '';
    for (const id of asleep) { try { last = (await api(`devices/${id}/wake`, { method: 'POST' })).message; } catch { /* shown */ } }
    toast(asleep.length === 1 ? last : `Sent a wake-up to ${plural(asleep.length, 'PC')}.`, 'ok');
  }

  function groupMenu(anchor, ids) {
    openMenu(anchor, [{ label: ids.length === 1 ? `Move ${hostOf(ids[0])} to` : `Move ${ids.length} PCs to` },
      ...state.groups.map((g) => ({ label: g.name, icon: 'layers', sub: plural(g.deviceCount, 'PC'), onclick: () => moveToGroup(ids, g) }))]);
  }

  async function moveToGroup(ids, g) {
    for (const id of ids) await api(`devices/${id}/group`, { method: 'PUT', body: JSON.stringify({ groupId: g.id }) });
    toast(`${ids.length === 1 ? hostOf(ids[0]) : plural(ids.length, 'PC')} moved to ${g.name}. Its rules apply from the next check-in.`, 'ok');
    await loadDevices();
    if (!$('view-device').hidden) openDevice(ids[0]);
  }

  $('bulkbar').addEventListener('click', (e) => {
    const b = e.target.closest('button[data-bulk]');
    if (!b) return;
    const ids = [...selected];
    switch (b.dataset.bulk) {
      case 'clear': selected.clear(); renderDevices(); break;
      case 'message': openMessage(ids); break;
      case 'restart': openRestart(ids); break;
      case 'scan': scanDevices(ids); break;
      case 'drivers': driverUpdates(ids); break;
      case 'app': openAppJob(ids); break;
      case 'script': openScript(null, ids); break;
      case 'wake': wakeDevices(ids); break;
      case 'group': groupMenu(b, ids); break;
      case 'config': bulkConfigMenu(b, ids); break;
      default: break;
    }
  });
  $('dv-message').addEventListener('click', () => openMessage(selected.size ? [...selected] : null));
  $('dv-restart').addEventListener('click', () => openRestart(selected.size ? [...selected] : null));

  // ---------- Updates ----------

  function statusPill(devices) {
    const approved = devices.filter((d) => d.approvalStatus === 'approved').length;
    const failed = devices.filter((d) => d.approvalStatus === 'failed');
    if (failed.length) return el('span', { class: 'pill failed', title: failed.map((d) => `${d.hostname}: ${d.approvalMessage ?? ''}`).join('\n') }, `Failed on ${failed.length}`);
    if (approved === devices.length) return el('span', { class: 'pill approved' }, 'Approved, installing');
    if (approved) return el('span', { class: 'pill approved' }, `Approved on ${approved}`);
    return el('span', { class: 'pill' }, 'Waiting for you');
  }

  function severityPill(severity) {
    if (!severity) return '–';
    return el('span', { class: `pill ${severity.toLowerCase()}` }, severity);
  }

  const updateKind = (kind) => ({ app: 'App', linux: 'Package', macos: 'macOS' }[kind] ?? 'Windows');

  async function approve(items) {
    const r = await api('updates/approve', { method: 'POST', body: JSON.stringify({ items }) });
    showNotice(r.installs ? `Approved ${r.installs} install${r.installs === 1 ? '' : 's'}. They start at each PC's next check-in.` : 'Those updates were already approved.');
    await loadDevices();
    loadUpdates();
  }

  // PCs where Windows still installs updates by itself: approving here doesn't decide what installs on them.
  async function loadUpdateControl() {
    const box = $('updates-self-installing');
    const r = await api('updates/control').catch(() => null);
    const pcs = r?.selfInstalling ?? [];
    box.hidden = pcs.length === 0;
    if (!pcs.length) return;
    const names = pcs.slice(0, 5).map((d) => d.hostname).join(', ') + (pcs.length > 5 ? ` and ${pcs.length - 5} more` : '');
    box.replaceChildren(icon('circle-alert', 'sm'),
      el('span', { class: 'callout-text' }, el('strong', {}, `Windows still installs updates by itself on ${plural(pcs.length, 'PC')}`),
        ` (${names}). Approvals here don't stop it. Turn on Windows Update control so only updates you approve install, and the update buttons in Windows Settings are switched off.`),
      isFullAdmin() ? el('button', { type: 'button', class: 'btn small primary', onclick: async () => {
        if (!await ask('Only install approved updates?', `Windows stops installing updates by itself on ${plural(pcs.length, 'PC')}, and the update buttons in Settings are switched off. From then on only updates you approve here, or a group rule approves, install. Defender's virus definitions keep updating.`, { ok: 'Turn on' })) return;
        const res = await api('updates/control', { method: 'POST' });
        toast(`Windows Update control is on for ${plural(res.devices, 'PC')}. Each PC picks it up at its next check-in.`, 'ok');
        loadUpdateControl();
      } }, 'Turn on Windows Update control') : null);
  }

  async function loadUpdates() {
    loadUpdateControl();
    state.updates = await api('updates');
    const apps = state.updates.filter((u) => u.kind === 'app');
    const wins = state.updates.filter((u) => u.kind === 'windows');
    const devicesCell = (u) => el('td', { title: u.devices.map((d) => d.hostname).join(', ') },
      u.devices.length === 1 ? u.devices[0].hostname : `${u.devices.length} PCs`);
    const admin = canAct();
    const declineItems = async (u, on) => {
      if (on && !await ask(`Decline ${u.title}?`, 'It stops showing as waiting and no update ring approves it. PCs that were already sent it keep it. You can undo this.', { ok: 'Decline' })) return;
      await api(on ? 'updates/decline' : 'updates/undecline', { method: 'POST', body: JSON.stringify({ items: [{ kind: u.kind, key: u.key }] }) });
      toast(on ? `Declined ${u.title}.` : `${u.title} is waiting for approval again.`, 'ok');
      loadUpdates();
    };
    const actionsCell = (u) => el('td', { class: 'actions-cell' }, !admin ? null : u.declinedAt
      ? el('button', { type: 'button', class: 'btn small', onclick: () => declineItems(u, false) }, 'Undo decline')
      : [u.devices.every((d) => d.approvalStatus === 'approved') ? null
          : el('button', { type: 'button', class: 'btn small', onclick: () => approve([{ kind: u.kind, key: u.key }]) }, 'Approve'),
        moreMenu([{ label: 'Decline everywhere', icon: 'ban', onclick: () => declineItems(u, true) }], `More for ${u.title}`)]);
    // Update rings: a line per ring that waits for another, for rings with a PC that lists the update.
    const rolloutLine = (u) => {
      const rings = u.rollout ?? [];
      return rings.length ? el('span', { class: 'sub-line ring-line' }, ...rings.map((r) => el('a', {
        href: `#ring/${r.ringId}`,
        class: `pill ${r.released ? 'ok' : 'paused'}`,
        title: r.tried ? `${r.after}: installed on ${r.installed} of ${r.tried} PCs that tried it${r.failed ? `, failed on ${r.failed}` : ''}. ${r.ring} moves on at ${r.percent}%.`
          : r.waiting ? `${r.after} hasn't installed it yet.` : `No PC in ${r.after} needs it.`,
      }, r.released ? `${r.ring}: released` : `${r.ring}: waiting for ${r.after}${r.tried ? ` (${r.installed}/${r.tried})` : ''}`))) : null;
    };
    const statusCell = (u) => el('td', {}, u.declinedAt
      ? el('span', { class: 'pill paused', title: `Declined by ${u.declinedBy} ${ago(u.declinedAt).toLowerCase()}` }, 'Declined')
      : statusPill(u.devices), u.declinedAt ? null : rolloutLine(u));
    const byDecline = (a, b) => (a.declinedAt ? 1 : 0) - (b.declinedAt ? 1 : 0);
    const pkgs = state.updates.filter((u) => u.kind === 'linux').sort((a, b) => byDecline(a, b) || (b.severity ? 1 : 0) - (a.severity ? 1 : 0));
    apps.sort(byDecline);
    wins.sort(byDecline);

    $('app-updates').replaceChildren(...apps.map((u) => el('tr', { class: u.declinedAt ? 'declined' : null },
      el('td', { class: 'name' }, u.title),
      el('td', {}, `${u.devices[0]?.currentVersion ?? '?'} → ${u.availableVersion ?? '?'}`),
      devicesCell(u), statusCell(u), actionsCell(u))));
    $('windows-updates').replaceChildren(...wins.map((u) => el('tr', { class: u.declinedAt ? 'declined' : null },
      el('td', { class: 'name' }, u.title), el('td', {}, u.kb ?? '–'), el('td', {}, severityPill(u.severity)),
      devicesCell(u), statusCell(u), actionsCell(u))));

    // Packages differ between distributions, so the version shown is for one computer and the rest are counted.
    $('linux-updates-card').hidden = pkgs.length === 0;
    $('linux-updates').replaceChildren(...pkgs.map((u) => el('tr', { class: u.declinedAt ? 'declined' : null },
      el('td', { class: 'name' }, u.title), el('td', {}, u.availableVersion ?? '?'),
      el('td', {}, u.severity ? el('span', { class: 'pill warn' }, 'Security') : ''),
      devicesCell(u), statusCell(u), actionsCell(u))));
    const open = (list) => list.filter((u) => !u.declinedAt && u.devices.some((d) => d.approvalStatus !== 'approved'));
    const pendingFixes = open(pkgs.filter((u) => u.severity));
    $('approve-all-linux').hidden = open(pkgs).length < 2;
    $('approve-security-linux').hidden = pendingFixes.length === 0;
    $('approve-all-linux').onclick = () => approve(open(pkgs).map((u) => ({ kind: u.kind, key: u.key })));
    $('approve-security-linux').onclick = () => approve(pendingFixes.map((u) => ({ kind: u.kind, key: u.key })));

    const macs = state.updates.filter((u) => u.kind === 'macos').sort(byDecline);
    $('mac-updates-card').hidden = macs.length === 0;
    $('mac-updates').replaceChildren(...macs.map((u) => el('tr', { class: u.declinedAt ? 'declined' : null },
      el('td', { class: 'name' }, u.title), el('td', {}, u.severity ? el('span', { class: 'pill warn' }, 'Security') : '–'),
      el('td', {}, u.mayRestart ? 'Somebody at the Mac' : 'By itself'),
      el('td', { title: u.devices.map((d) => d.hostname).join(', ') }, u.devices.length === 1 ? u.devices[0].hostname : `${u.devices.length} Macs`),
      u.mayRestart && !u.declinedAt && u.devices.every((d) => d.approvalStatus === 'approved') ? el('td', {}, el('span', { class: 'pill warn' }, 'Approved, asking the person')) : statusCell(u), actionsCell(u))));

    $('no-app-updates').hidden = apps.length > 0;
    $('no-windows-updates').hidden = wins.length > 0;
    const pendingApps = apps.filter((u) => !u.declinedAt && u.devices.some((d) => d.approvalStatus !== 'approved'));
    const pendingWins = wins.filter((u) => !u.declinedAt && u.devices.some((d) => d.approvalStatus !== 'approved'));
    $('approve-all-apps').hidden = pendingApps.length < 2;
    $('approve-all-windows').hidden = pendingWins.length < 2;
    $('approve-all-apps').onclick = () => approve(pendingApps.map((u) => ({ kind: u.kind, key: u.key })));
    $('approve-all-windows').onclick = () => approve(pendingWins.map((u) => ({ kind: u.kind, key: u.key })));
  }

  $('scan-all').addEventListener('click', async () => {
    const r = await api('commands/broadcast', { method: 'POST', body: JSON.stringify({ kind: 'updates.scan' }) });
    showNotice(`Asked ${r.devices} PC${r.devices === 1 ? '' : 's'} to look for updates. Results appear here within a few minutes.`);
  });

  // ---------- Updates overview and Quality updates ----------
  // The overview answers "are we patched?"; Quality updates lists each Windows update with its progress in every ring.

  let qualityData = null;   // { rings, updates } as the server sent them
  let qualityTab = 'month';
  let qualityPick = null;   // the update picked on the list, for the toolbar
  const canApproveUpdates = () => state.me?.role === 'admin' || state.me?.role === 'technician';
  const monthDay = (iso) => (iso ? new Date(iso).toLocaleDateString([], { month: 'short', day: 'numeric' }) : '');
  const patchWhen = (iso) => new Date(iso).toLocaleString([], { weekday: 'short', month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' });

  const BEHIND_REASONS = {
    restart: { title: 'Waiting for a restart', bar: 'warn' },
    failed: { title: 'Install failed', bar: 'bad' },
    offline: { title: 'Offline', bar: 'off' },
    installing: { title: 'Installing', bar: 'info' },
    approval: { title: 'Waiting for approval or paused', bar: 'warn' },
    notscanned: { title: "Hasn't reported its updates", bar: 'off' },
  };

  /** A coloured part of a progress bar. Widths are set in script: the page's security policy blocks style attributes. */
  function barPart(cls, width) {
    const part = el('span', { class: cls });
    part.style.width = width;
    return part;
  }

  function updateCmd(label, ico, onclick, disabled = false, title = null) {
    return el('button', { type: 'button', class: 'btn subtle', disabled: disabled ? '' : null, title, onclick }, icon(ico), label);
  }

  function csvDownload(name, rows) {
    const cell = (v) => {
      let s = String(v ?? '');
      if (/^[=+\-@\t\r]/.test(s)) s = `'${s}`;
      return /[",\n\r]/.test(s) ? `"${s.replace(/"/g, '""')}"` : s;
    };
    const blob = new Blob(['\ufeff' + rows.map((r) => r.map(cell).join(',')).join('\r\n')], { type: 'text/csv;charset=utf-8' });
    const a = el('a', { href: URL.createObjectURL(blob), download: `devicehaven-${name}-${new Date().toISOString().slice(0, 10)}.csv` });
    document.body.append(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(a.href), 1000);
  }

  async function checkPcsNow() {
    const r = await api('updates/scan', { method: 'POST', body: '{}' });
    toast(`Asked ${plural(r.pcs, 'PC')} to check for updates. Results come in as they check in.`, 'ok');
  }

  // ----- Overview -----

  async function loadPatching() {
    const [o, q] = await Promise.all([api('updates/overview'), api('updates/quality')]);
    qualityData = q;
    renderPatching(o);
  }

  function renderPatching(o) {
    const admin = isFullAdmin();
    const anyPaused = o.rings.some((r) => r.paused);
    $('patching-cmds').replaceChildren(...[
      admin ? updateCmd(anyPaused && o.rings.every((r) => r.paused) ? 'Start all rings again' : 'Pause all rings', o.rings.every((r) => r.paused) ? 'play' : 'pause', () => pauseAllRings(o)) : null,
      admin ? updateCmd('Push an urgent fix', 'zap', () => { location.hash = 'quality'; toast('Pick the update, then choose Push to all now.', 'info'); }) : null,
      canApproveUpdates() ? updateCmd('Check PCs now', 'refresh-cw', checkPcsNow) : null,
      updateCmd('Export', 'download', () => csvDownload('pcs-behind', [['PC', 'Why', 'Details'], ...o.behind.map((b) => [b.hostname, BEHIND_REASONS[b.reason]?.title ?? b.reason, b.detail])])),
    ].filter(Boolean));

    const stat = (value, cls, label, link, href, of = null) => el(href ? 'a' : 'div', { class: 'card stat', href },
      el('div', { class: `value ${cls}` }, String(value), of ? el('span', { class: 'of' }, ` of ${of}`) : null),
      el('div', { class: 'note' }, label), link ? el('div', { class: 'note link' }, link) : null);
    $('patching-stats').replaceChildren(
      stat(o.upToDate, o.upToDate === o.pcs ? 'ok' : '', 'PCs up to date', null, null, o.pcs),
      stat(o.restart, o.restart ? 'warn' : '', 'Waiting for a restart', o.restart ? 'See them' : null, o.restart ? '#restarts' : null),
      stat(o.failed, o.failed ? 'bad' : '', 'Installs failed', o.failed ? 'Why' : null, o.failed ? '#behind/failed' : null),
      stat(o.offline, '', "Haven't checked in for 7+ days", o.offline ? 'Which ones' : null, o.offline ? '#behind/offline' : null),
      stat(o.approval, o.approval ? 'warn' : '', 'Waiting for approval or paused', o.approval ? 'Approve' : null, o.approval ? '#quality/approval' : null));

    // This month's update, ring by ring.
    const h = o.highlight;
    if (!h) {
      $('patching-highlight').replaceChildren(el('h2', {}, "This month's update"),
        el('p', { class: 'muted' }, o.pcs ? 'No Windows security update is waiting on any PC. Every PC that has reported is up to date.' : 'No PCs yet. Add one from Devices, Enrolment.'));
    } else {
      const byRing = new Map(h.rings.map((p) => [p.ringId, p]));
      const cards = o.rings.map((r, i) => {
        const p = byRing.get(r.id);
        const gate = r.gateRingId ? o.rings.find((x) => x.id === r.gateRingId) : null;
        const arrow = i ? el('div', { class: 'ring-arrow patch-arrow' }, icon('chevron-right'),
          el('span', { class: 'muted small' }, gate ? `after ${gate.name}${r.gatePercent ? `, ${r.gatePercent}% OK` : ''}` : r.delayDays ? `after ${plural(r.delayDays, 'day')}` : 'no wait')) : null;
        const total = p ? p.installed + p.installing + p.waiting + p.failed : 0;
        const pct = (n) => (total ? `${(100 * n) / total}%` : '0');
        const card = el('a', { href: `#ring/${r.id}`, class: 'ring-card patch-ring' },
          el('span', { class: 'ring-card-head' }, el('span', { class: 'ring-num' }, r.order), el('strong', {}, r.name)),
          el('span', { class: 'muted small' }, plural(r.pcs, 'PC')),
          p ? el('span', {}, el('strong', { class: `ring-state ${p.state}` }, ringStateText(p)), p.due ? ` · ${p.state === 'scheduled' ? 'starts' : 'deadline'} ${monthDay(p.due)}` : '')
            : el('span', { class: 'muted' }, r.paused ? 'Ring paused' : 'No PC in this ring needs it'),
          p ? el('span', { class: 'patch-bar', role: 'img', 'aria-label': `${p.installed} of ${total} installed` },
            barPart('ok', pct(p.installed)), barPart('bad', pct(p.failed)), barPart('info', pct(p.installing))) : null,
          p ? el('span', { class: 'muted small' }, [`${p.installed} of ${total} installed`, p.restart ? `${p.restart} restart` : null, p.failed ? `${p.failed} failed` : null].filter(Boolean).join(' · ')) : null,
          p?.note ? el('span', { class: 'muted small' }, p.note) : null);
        return [arrow, card].filter(Boolean);
      }).flat();
      $('patching-highlight').replaceChildren(
        el('h2', {}, `${h.title}${h.kb && !h.title.includes(h.kb) ? ` (${h.kb})` : ''}, ring by ring`),
        el('div', { class: 'ring-chain patch-chain' }, ...cards),
        el('p', { class: 'muted small' }, h.firstSeen ? `First seen on your PCs ${monthDay(h.firstSeen)}. ` : '',
          el('a', { href: `#quality/all?${encodeURIComponent(h.key)}` }, 'Open the update'),
          isFullAdmin() && !h.paused ? [' · ', el('a', { href: '#', onclick: (e) => { e.preventDefault(); pauseUpdate(h, true).then(loadPatching); } }, 'Pause it')] : null,
          h.paused ? [' · ', el('span', { class: 'pill paused' }, 'Paused')] : null));
    }

    // Why PCs are behind.
    const counts = Object.keys(BEHIND_REASONS).map((k) => [k, o.behind.filter((b) => b.reason === k)]).filter(([, l]) => l.length);
    const behindTotal = o.behind.length;
    const wanted = (location.hash.split('?')[1] ?? '');
    $('patching-behind').replaceChildren(...[
      el('h2', {}, behindTotal ? `Why ${plural(behindTotal, 'PC is', 'PCs are')} behind` : 'No PCs are behind'),
      ...counts.map(([k, list]) => {
        const r = BEHIND_REASONS[k];
        const pcs = el('div', { class: 'behind-pcs', hidden: wanted === k ? null : '' },
          ...list.slice(0, 100).map((b) => el('div', {}, el('a', { href: `#device/${b.id}` }, b.hostname), el('span', { class: 'muted small' }, ` ${b.detail}`))));
        const toggle = el('button', { type: 'button', class: 'link-btn', 'aria-expanded': String(wanted === k),
          onclick: () => { pcs.hidden = !pcs.hidden; toggle.setAttribute('aria-expanded', String(!pcs.hidden)); toggle.textContent = pcs.hidden ? 'View' : 'Hide'; } }, wanted === k ? 'Hide' : 'View');
        return el('div', { class: 'behind-row' },
          el('div', { class: 'behind-head' },
            el('span', { class: 'behind-num' }, list.length),
            el('div', { class: 'behind-text' }, el('strong', {}, r.title), el('span', { class: 'muted small' }, list[0].detail + (list.length > 1 ? ' (one example)' : ''))),
            el('span', { class: `patch-bar slim ${r.bar}` }, barPart('', `${(100 * list.length) / Math.max(behindTotal, 1)}%`)),
            toggle),
          pcs);
      }),
      behindTotal ? el('p', {}, el('a', { href: '#behind' }, 'See every PC and fix it')) : null,
      behindTotal ? null : el('p', { class: 'muted' }, 'Every PC that has checked in has the updates its ring allows.'),
      o.notDue ? el('p', { class: 'muted small' }, `${plural(o.notDue, 'more PC')} simply ${o.notDue === 1 ? "isn't" : "aren't"} due yet (their ring hasn't started). They aren't counted as behind.`) : null,
    ].filter(Boolean));

    $('patching-coming').replaceChildren(el('h2', {}, 'Coming up'),
      el('div', { class: 'table-wrap' }, el('table', {},
        el('thead', {}, el('tr', {}, el('th', {}, 'When'), el('th', {}, 'What'))),
        el('tbody', {}, ...o.comingUp.map((c) => el('tr', {}, el('td', { class: 'nowrap' }, patchWhen(c.when)), el('td', {}, c.what)))))));
  }

  async function pauseAllRings(o) {
    const pause = !o.rings.every((r) => r.paused);
    if (!await ask(pause ? 'Pause every update ring?' : 'Start every ring again?',
      pause ? 'No new Windows or app updates are approved automatically until you start the rings again. Installs already approved still finish, and virus definitions keep installing.'
        : 'Rings go back to approving updates on their own schedules.', { ok: pause ? 'Pause all rings' : 'Start all rings' })) return;
    for (const r of o.rings.filter((x) => x.paused !== pause)) await api(`update-rings/${r.id}/pause`, { method: 'POST', body: JSON.stringify({ paused: pause }) });
    toast(pause ? 'Every ring is paused.' : 'Every ring is running again.', 'ok');
    loadPatching();
  }

  // ----- Feature updates -----

  const READY = {
    ready: ['Ready', 'ok'], waiting: ['Not offered yet', ''], installing: ['Installing', ''], restart: ['Restart needed', 'warn'], failed: ['Failed', 'bad'],
    disk: ['Low disk', 'bad'], held: ['Held by Microsoft', 'warn'], hardware: ['Hardware', 'bad'], offline: ['Offline', ''], there: ['On it', 'ok'], none: ['No version picked', ''],
  };
  let featureData = null;
  let featureTab = 'moving';
  const featurePicks = new Set();

  const featureShown = () => featureData.pcs.filter((p) => featureTab === 'moving' ? !['there', 'none'].includes(p.state) : featureTab === 'all' || p.state === featureTab);
  const longDay = (d) => new Date(`${d}T12:00:00`).toLocaleDateString([], { month: 'short', day: 'numeric', year: 'numeric' });

  async function loadFeatureUpdates(tab) {
    if (tab === 'all' || READY[tab]) featureTab = tab;
    featureData = await api('updates/features');
    renderFeatureUpdates();
  }

  function renderFeatureUpdates() {
    const { versions, rings, pcs } = featureData;
    const can = canApproveUpdates();
    const most = Math.max(1, ...versions.map((v) => v.pcs));
    const support = { ok: (v) => `Security updates until ${longDay(v.ends)}`, ending: (v) => `Security updates end ${longDay(v.ends)}`, ended: (v) => `No security updates since ${longDay(v.ends)}`, unknown: () => 'Support dates not known' };
    $('fu-versions').replaceChildren(...versions.map((v) => {
      const fill = el('i', { class: { ended: 'bad', ending: 'warn', unknown: 'muted' }[v.state] ?? '' });
      fill.style.width = `${Math.round(v.pcs / most * 100)}%`;
      return el('div', { class: 'bar-row' }, el('span', {}, el('strong', {}, v.name), ' ', el('span', { class: v.state === 'ended' ? 'why bad' : v.state === 'ending' ? 'why warn' : 'muted' }, support[v.state](v))), el('span', {}, plural(v.pcs, 'PC')), el('span', { class: 'track' }, fill));
    }), versions.length ? '' : el('p', { class: 'muted small' }, 'No Windows PCs yet.'));

    $('fu-rings').replaceChildren(...rings.map((r) => el('tr', {},
      el('td', {}, el('a', { href: `#ring/${r.id}` }, r.name)),
      el('td', {}, r.version ? `Windows 11 ${r.version}` : 'The version they have'),
      el('td', {}, r.version ? `${r.there} of ${r.pcs}` : plural(r.pcs, 'PC')),
      el('td', {}, !r.version ? '–' : r.gateRingId ? `After ${rings.find((x) => x.id === r.gateRingId)?.name ?? 'another ring'}` : 'When the ring\'s wait is over'))));

    const rows = featureShown();
    pickAll($('fu-all'), featurePicks, rows);
    const picked = rows.filter((p) => featurePicks.has(p.id));
    const ready = picked.filter((p) => ['ready', 'failed', 'disk'].includes(p.state));
    const fixes = Object.keys(FIXES).map((k) => [k, picked.filter((p) => p.fix === k)]).filter(([, l]) => l.length);
    $('fu-cmds').replaceChildren(...[
      can ? updateCmd(ready.length ? `Upgrade now (${ready.length})` : 'Upgrade now', 'arrow-up', async () => {
        const low = ready.filter((p) => p.state === 'disk').length;
        if (!await ask(`Upgrade ${plural(ready.length, 'PC')} now?`, `The download is about 4 GB and installing can take an hour or more. People can keep working, and it finishes when they restart.${low ? ` ${plural(low, 'PC')} may not have enough disk space.` : ''}`, { ok: 'Upgrade' })) return;
        const r = await api('updates/features/upgrade', { method: 'POST', body: JSON.stringify({ deviceIds: ready.map((p) => p.id) }) });
        toast(`Upgrade approved for ${plural(r.installs, 'PC')}.`, 'ok');
        featurePicks.clear();
        loadFeatureUpdates();
      }, !ready.length) : null,
      ...(can ? fixes.map(([k, l]) => updateCmd(`${FIXES[k].label} (${l.length})`, FIXES[k].icon, async () => { if (await runFix(k, l.map((p) => p.id))) { featurePicks.clear(); loadFeatureUpdates(); } })) : []),
      can ? updateCmd('Check PCs now', 'refresh-cw', checkPcsNow) : null,
      updateCmd('Export', 'download', () => csvDownload('windows-versions', [['PC', 'Ring', 'Has now', 'Moving to', 'Status', 'Details', 'Free disk (GB)'],
        ...rows.map((p) => [p.hostname, p.ring ?? '', p.windows, p.target ?? '', p.why, p.detail ?? '', p.diskFreeGb ?? ''])])),
    ].filter(Boolean));
    const moving = pcs.filter((p) => !['there', 'none'].includes(p.state)).length;
    $('fu-tabs').replaceChildren(...[['moving', 'To move', moving], ...Object.entries(READY).map(([k, [label]]) => [k, label, pcs.filter((p) => p.state === k).length]), ['all', 'All', pcs.length]]
      .filter(([k, , n]) => n || k === 'moving' || k === featureTab)
      .map(([k, label, n]) => el('button', { type: 'button', role: 'tab', 'aria-selected': String(k === featureTab), onclick: () => { featureTab = k; renderFeatureUpdates(); } }, label, el('span', { class: 'count' }, ` (${n})`))));
    $('fu-rows').replaceChildren(...rows.map((p) => el('tr', { class: featurePicks.has(p.id) ? 'picked' : null },
      pickCell(featurePicks, p, p.hostname, renderFeatureUpdates),
      pcCell(p.id, p.hostname, p.ring),
      el('td', {}, p.windows), el('td', {}, p.target ?? 'Stays'),
      el('td', {}, el('strong', { class: `why ${READY[p.state][1]}` }, p.why), p.detail ? el('span', { class: 'sub-line' }, p.detail) : null),
      el('td', { class: 'row-links' }, can && FIXES[p.fix] ? el('button', { type: 'button', class: 'link-btn', onclick: async () => { if (await runFix(p.fix, [p.id])) loadFeatureUpdates(); } }, icon(FIXES[p.fix].icon, 'sm'), FIXES[p.fix].label) : ''))));
    $('fu-empty').hidden = rows.length > 0;
    $('fu-empty').textContent = featureTab !== 'moving' ? 'No PCs here.' : rings.some((r) => r.version) ? 'Every PC is on the version its ring keeps it on.' : 'No ring has a version picked, so PCs stay on the version they have. Pick one in a ring, under Windows updates.';
  }
  $('fu-all').addEventListener('change', (e) => { featurePicks.clear(); if (e.target.checked) featureShown().forEach((p) => featurePicks.add(p.id)); renderFeatureUpdates(); });

  // ----- Drivers and firmware -----

  const DRIVER_TABS = [['waiting', 'Waiting'], ['approval', 'Waiting for approval'], ['firmware', 'BIOS and firmware'], ['drivers', 'Drivers'], ['declined', 'Declined'], ['all', 'All']];
  const DRIVER_MODES = { auto: 'Automatic', off: 'Only the ones I approve', never: 'Off' };
  let driverData = null;
  let driverTab = 'waiting';
  let driverPick = null;

  function driverInTab(d, tab) {
    const u = d.update;
    if (tab === 'all') return true;
    if (tab === 'declined') return !!u.declinedAt;
    if (u.declinedAt) return false;
    if (tab === 'approval') return u.rings.some((p) => p.state === 'approve');
    if (tab === 'firmware') return d.kind !== 'Driver';
    if (tab === 'drivers') return d.kind === 'Driver';
    return u.waiting + u.installing + u.failed > 0;
  }

  async function loadDriverUpdates(tab) {
    if (DRIVER_TABS.some(([k]) => k === tab)) driverTab = tab;
    driverData = await api('updates/drivers');
    const sources = [...new Set(driverData.updates.map((d) => d.source))].sort();
    const was = $('du-source').value;
    $('du-source').replaceChildren(el('option', { value: '' }, 'From: anywhere'), ...sources.map((s) => el('option', { value: s }, s)));
    $('du-source').value = sources.includes(was) ? was : '';
    renderDriverUpdates();
  }

  function renderDriverUpdates() {
    const { rings, updates, makerPcs } = driverData;
    const admin = isFullAdmin();
    const can = canApproveUpdates();
    $('du-tabs').replaceChildren(...DRIVER_TABS.map(([k, label]) => el('button', { type: 'button', role: 'tab', 'aria-selected': String(k === driverTab),
      onclick: () => { driverTab = k; renderDriverUpdates(); } }, label, el('span', { class: 'count' }, ` (${updates.filter((d) => driverInTab(d, k)).length})`))));
    const text = $('du-search').value.trim().toLowerCase();
    const source = $('du-source').value;
    const shown = updates.filter((d) => driverInTab(d, driverTab) && (!source || d.source === source)
      && (!text || `${d.update.title} ${d.pcs.map((p) => `${p.hostname} ${p.model ?? ''}`).join(' ')}`.toLowerCase().includes(text)));
    if (!shown.some((d) => d.update.key === driverPick)) driverPick = null;
    const picked = updates.find((d) => d.update.key === driverPick)?.update;
    const after = (p) => p.then(() => loadDriverUpdates());
    $('du-cmds').replaceChildren(...[
      can ? updateCmd('Approve', 'check', () => after(approveForRings(picked)), !picked || !!picked.declinedAt || picked.waiting === 0) : null,
      admin ? updateCmd(picked?.declinedAt ? 'Restore' : 'Decline', picked?.declinedAt ? 'rotate-ccw' : 'ban', () => after(declineUpdate(picked, !picked.declinedAt)), !picked) : null,
      admin ? updateCmd(picked?.paused ? 'Start again' : 'Pause', picked?.paused ? 'play' : 'pause', () => after(pauseUpdate(picked, !picked.paused)), !picked || !!picked.declinedAt) : null,
      el('span', { class: 'sep' }),
      can ? updateCmd('Check PCs now', 'refresh-cw', checkPcsNow) : null,
      can && makerPcs.some((p) => p.canList) ? updateCmd("Check makers' tools", 'cpu', checkMakerTools) : null,
      updateCmd('Export', 'download', () => csvDownload('drivers-and-firmware', [['Update', 'Kind', 'From', 'Urgency', 'PC', 'Model', 'Status', 'Declined'],
        ...shown.flatMap((d) => d.pcs.map((p) => [d.update.title, d.kind, d.source, d.urgency ?? '', p.hostname, p.model ?? '', p.status, d.update.declinedAt ? 'Yes' : '']))])),
      !picked && can ? el('span', { class: 'muted small' }, 'Pick an update to act on it.') : null,
    ].filter(Boolean));

    const missing = makerPcs.filter((p) => p.canList && !p.hasTool);
    const lenovo = makerPcs.filter((p) => !p.canList);
    $('du-tools').replaceChildren(...[
      missing.length ? el('div', { class: 'callout info' }, icon('info', 'sm'), el('span', {},
        `${plural(missing.length, 'PC')} ${missing.length === 1 ? "doesn't" : "don't"} have ${[...new Set(missing.map((p) => p.tool))].join(' or ')} yet, so ${missing.length === 1 ? 'its' : 'their'} BIOS and firmware updates may not all show here: ${missing.slice(0, 5).map((p) => p.hostname).join(', ')}${missing.length > 5 ? '…' : ''}. `,
        can ? el('button', { type: 'button', class: 'link-btn', onclick: checkMakerTools }, 'Install it and check') : null)) : null,
      lenovo.length ? el('p', { class: 'muted small' }, `Lenovo's tool can't list updates, so ${plural(lenovo.length, 'Lenovo PC')} only ${lenovo.length === 1 ? 'shows' : 'show'} what Windows Update offers. Use Drivers and BIOS on the PC's page to run Lenovo's tool.`) : null,
    ].filter(Boolean));

    $('du-rows').replaceChildren(...shown.map((d) => {
      const u = d.update;
      const names = d.pcs.map((p) => `${p.hostname}${p.model ? ` (${p.model})` : ''}`);
      return el('tr', { class: u.key === driverPick ? 'picked' : null },
        el('td', { class: 'pick' }, el('input', { type: 'radio', name: 'driver-pick', 'aria-label': `Pick ${u.title}`, checked: u.key === driverPick ? '' : null, onchange: () => { driverPick = u.key; renderDriverUpdates(); } })),
        el('td', {}, el('strong', { class: 'name' }, u.title), el('span', { class: 'sub-line' }, [d.kind, d.urgency, `first seen ${monthDay(u.firstSeen)}`].filter(Boolean).join(' · ')),
          u.declinedAt ? el('span', { class: 'sub-line' }, `Declined by ${u.declinedBy ?? 'someone'} ${monthDay(u.declinedAt)}`) : null),
        el('td', {}, d.source),
        el('td', { title: names.join('\n') }, names.slice(0, 2).join(', '), names.length > 2 ? el('span', { class: 'sub-line' }, `and ${names.length - 2} more`) : null),
        el('td', {}, el('div', { class: 'ring-pills' }, ...qualityPills(u, rings))));
    }));
    $('du-empty').hidden = shown.length > 0;
    $('du-empty').textContent = updates.length === 0 ? 'No driver or firmware updates yet. PCs report them when they check for updates (agent 0.13.162 or newer).'
      : driverTab === 'approval' ? 'Nothing is waiting for your approval.' : 'No updates match.';
    $('du-rules').replaceChildren(...rings.map((r) => el('tr', {}, el('td', {}, el('a', { href: `#ring/${r.id}` }, r.name)),
      el('td', {}, DRIVER_MODES[r.drivers]), el('td', {}, DRIVER_MODES[r.firmware]),
      el('td', {}, r.drivers === 'auto' || r.firmware === 'auto' ? `${r.driverDelayDays ? plural(r.driverDelayDays, 'day') : 'No wait'}${r.gateRingId ? `, after ${rings.find((x) => x.id === r.gateRingId)?.name ?? 'another ring'}` : ''}` : '–'))));
  }

  async function checkMakerTools() {
    const pcs = driverData.makerPcs.filter((p) => p.canList);
    const install = pcs.filter((p) => !p.hasTool).length;
    if (install && !await ask(`Check ${plural(pcs.length, 'PC')} with the maker's tool?`,
      `Dell Command | Update or HP Image Assistant is installed on ${plural(install, 'PC')} that ${install === 1 ? "doesn't" : "don't"} have it, then each PC lists what's available. No updates are installed.`, { ok: 'Install and check' })) return;
    const r = await api('updates/drivers/scan', { method: 'POST', body: '{}' });
    toast(`Asked ${plural(r.pcs, 'PC')}. This takes a few minutes on each one.`, 'ok');
  }
  ['du-search', 'du-source'].forEach((id) => $(id).addEventListener(id === 'du-search' ? 'input' : 'change', () => driverData && renderDriverUpdates()));

  // ----- PCs behind and why, Restarts, Update history -----

  const FIXES = {
    disk: { label: 'Clean up disk', icon: 'hard-drive', text: 'Clears temporary files, downloaded updates and old Windows components, then tries the updates again. Nobody\'s own files are touched.' },
    repair: { label: 'Repair Windows Update', icon: 'wrench', text: 'Stops Windows Update, gives it a fresh download folder, starts it again, then tries the updates again.' },
    retry: { label: 'Try again', icon: 'refresh-cw' },
    remind: { label: 'Send a reminder', icon: 'bell' },
    wake: { label: 'Wake it', icon: 'power' },
    check: { label: 'Check now', icon: 'refresh-cw' },
  };
  let behindData = null;
  let behindTab = '';
  const behindPicks = new Set();
  let restartRows = [];
  const restartPicks = new Set();

  async function runFix(fix, ids) {
    const f = FIXES[fix];
    if (f.text && !await ask(`${f.label} on ${plural(ids.length, 'PC')}?`, f.text, { ok: f.label })) return false;
    const r = await api('updates/fix', { method: 'POST', body: JSON.stringify({ fix, deviceIds: ids }) });
    const did = { disk: 'Cleaning up', repair: 'Repairing Windows Update on', retry: 'Trying again on', remind: 'Reminder sent to', wake: 'Wake-up sent to', check: 'Asked' }[fix];
    toast(`${did} ${plural(r.done, 'PC')}${r.problems.length ? `. ${r.problems.join(' ')}` : '.'}`, r.problems.length ? 'info' : 'ok');
    return true;
  }

  function howLong(iso) {
    if (!iso) return '–';
    const hours = Math.max(0, Date.now() - new Date(iso)) / 3600000;
    return hours < 1 ? 'Under an hour' : hours < 24 ? plural(Math.floor(hours), 'hour') : plural(Math.floor(hours / 24), 'day');
  }

  const pcCell = (id, name, ...sub) => el('td', {}, el('a', { href: `#device/${id}`, class: 'strong' }, name), el('span', { class: 'sub-line' }, sub.filter(Boolean).join(' · ')));
  const listCell = (items, none = '–') => el('td', { title: items?.length > 1 ? items.join('\n') : null }, items?.length ? items[0] : none,
    items?.length > 1 ? el('span', { class: 'sub-line' }, `and ${plural(items.length - 1, 'more', 'more')}`) : null);

  /** A tick box per row, kept in `picks`, and one in the heading for all of them. */
  function pickCell(picks, row, label, redraw) {
    return el('td', { class: 'pick' }, el('input', { type: 'checkbox', 'aria-label': `Pick ${label}`, checked: picks.has(row.id) ? '' : null,
      onchange: (e) => { if (e.target.checked) picks.add(row.id); else picks.delete(row.id); redraw(); } }));
  }
  function pickAll(box, picks, rows) {
    for (const id of [...picks]) if (!rows.some((r) => r.id === id)) picks.delete(id);
    box.checked = rows.length > 0 && rows.every((r) => picks.has(r.id));
    box.indeterminate = !box.checked && picks.size > 0;
  }

  async function loadBehind(tab) {
    if (tab !== undefined) behindTab = BEHIND_REASONS[tab] ? tab : '';
    behindData = await api('updates/overview');
    // Broken installs first, then the longest behind.
    behindData.behind.sort((a, b) => (b.reason === 'failed') - (a.reason === 'failed') || (a.since ?? '9').localeCompare(b.since ?? '9'));
    renderBehind();
  }

  const behindShown = () => behindData.behind.filter((b) => !behindTab || b.reason === behindTab);

  function renderBehind() {
    const all = behindData.behind;
    const rows = behindShown();
    pickAll($('behind-all'), behindPicks, rows);
    const can = canApproveUpdates();
    // Every fix that suits a picked PC, with how many it's for.
    const picked = rows.filter((b) => behindPicks.has(b.id));
    const fixes = Object.keys(FIXES).map((k) => [k, picked.filter((b) => b.fix === k)]).filter(([, l]) => l.length);
    $('behind-cmds').replaceChildren(...[
      ...(can ? fixes.map(([k, l]) => updateCmd(`${FIXES[k].label} (${l.length})`, FIXES[k].icon, async () => { if (await runFix(k, l.map((b) => b.id))) { behindPicks.clear(); loadBehind(); } })) : []),
      fixes.length && can ? el('span', { class: 'sep' }) : null,
      can ? updateCmd('Check PCs now', 'refresh-cw', checkPcsNow) : null,
      updateCmd('Refresh', 'refresh-cw', () => loadBehind()),
      updateCmd('Export', 'download', () => csvDownload('pcs-behind', [['PC', 'Ring', 'User', 'Missing', 'Why', 'Details', 'Behind since'],
        ...rows.map((b) => [b.hostname, b.ring ?? '', b.user ?? '', (b.missing ?? []).join('; '), b.why, b.detail, b.since ? b.since.slice(0, 10) : ''])])),
    ].filter(Boolean));
    $('behind-tabs').replaceChildren(...[['', 'All behind'], ...Object.entries(BEHIND_REASONS).map(([k, r]) => [k, r.title])]
      .map(([k, label]) => [k, label, k ? all.filter((b) => b.reason === k).length : all.length])
      .filter(([k, , n]) => !k || n || k === behindTab)
      .map(([k, label, n]) => el('button', { type: 'button', role: 'tab', 'aria-selected': String(k === behindTab), onclick: () => { behindTab = k; renderBehind(); } }, label, el('span', { class: 'count' }, ` (${n})`))));
    $('behind-rows').replaceChildren(...rows.map((b) => el('tr', { class: behindPicks.has(b.id) ? 'picked' : null },
      pickCell(behindPicks, b, b.hostname, renderBehind),
      pcCell(b.id, b.hostname, b.ring, b.user),
      listCell(b.missing),
      el('td', {}, el('strong', { class: `why ${BEHIND_REASONS[b.reason]?.bar ?? ''}` }, b.why), el('span', { class: 'sub-line' }, b.detail)),
      el('td', { class: 'nowrap', title: b.since ? new Date(b.since).toLocaleString() : null }, howLong(b.since)),
      el('td', { class: 'row-links' }, !can || !b.fix ? '' : b.fix === 'approve' ? (!isWindowsPc(state.devices.find((d) => d.id === b.id))
        ? el('a', { href: `#device/${b.id}`, onclick: () => { nextDeviceTab = 'updates'; } }, 'Review it') : el('a', { href: '#quality/approval' }, 'Review it'))
        : el('button', { type: 'button', class: 'link-btn', onclick: async () => { if (await runFix(b.fix, [b.id])) loadBehind(); } }, icon(FIXES[b.fix].icon, 'sm'), FIXES[b.fix].label)))));
    $('behind-empty').hidden = rows.length > 0;
    $('behind-empty').textContent = all.length ? 'No PC is behind for that reason.' : behindData.pcs ? 'No PCs are behind. Every PC that has checked in has the updates its ring allows.' : 'No PCs yet. Add one from Devices, Enrolment.';
    $('behind-notdue').hidden = !behindData.notDue;
    $('behind-notdue').textContent = `${plural(behindData.notDue, 'more PC')} simply ${behindData.notDue === 1 ? "isn't" : "aren't"} due yet, because their ring hasn't started.`;
  }
  $('behind-all').addEventListener('change', (e) => { behindPicks.clear(); if (e.target.checked) behindShown().forEach((b) => behindPicks.add(b.id)); renderBehind(); });

  async function loadRestarts() {
    restartRows = await api('updates/restarts');
    renderRestarts();
  }

  function renderRestarts() {
    pickAll($('restarts-all'), restartPicks, restartRows);
    const can = canApproveUpdates();
    $('restarts-cmds').replaceChildren(...[
      can ? updateCmd(restartPicks.size ? `Send a reminder (${restartPicks.size})` : 'Send a reminder', 'bell', async () => { if (await runFix('remind', [...restartPicks])) { restartPicks.clear(); renderRestarts(); } }, !restartPicks.size) : null,
      updateCmd('Refresh', 'refresh-cw', loadRestarts),
      updateCmd('Export', 'download', () => csvDownload('restarts', [['PC', 'Ring', 'User', 'Waiting since', 'Planned', 'Deadline', 'Overdue', 'Installed'],
        ...restartRows.map((r) => [r.hostname, r.ring ?? '', r.user ?? '', r.since ?? '', r.planned ?? '', r.deadline ?? '', r.overdue ? 'Yes' : '', r.installed.join('; ')])])),
      can && restartRows.length && !restartPicks.size ? el('span', { class: 'muted small' }, 'Pick PCs to remind them.') : null,
    ].filter(Boolean));
    $('restarts-rows').replaceChildren(...restartRows.map((r) => el('tr', { class: restartPicks.has(r.id) ? 'picked' : null },
      pickCell(restartPicks, r, r.hostname, renderRestarts),
      pcCell(r.id, r.hostname, r.ring, r.user, r.online ? null : 'offline'),
      el('td', { class: 'nowrap' }, howLong(r.since)),
      el('td', { class: 'nowrap' }, r.planned ? patchWhen(r.planned) : el('span', { class: 'muted' }, 'No time picked')),
      el('td', { class: 'nowrap' }, r.deadline ? patchWhen(r.deadline) : '–', r.overdue ? el('span', { class: 'sub-line' }, el('strong', { class: 'why bad' }, 'Overdue')) : null),
      listCell(r.installed, r.reason ?? 'Windows says a restart is waiting'))));
    $('restarts-empty').hidden = restartRows.length > 0;
    $('restarts-empty').textContent = 'No PC is waiting for a restart.';
  }
  $('restarts-all').addEventListener('change', (e) => { restartPicks.clear(); if (e.target.checked) restartRows.forEach((r) => restartPicks.add(r.id)); renderRestarts(); });

  let historyAsk = 0;
  async function loadUpdateHistory(device) {
    const q = new URLSearchParams({ days: $('uh-days').value, status: $('uh-status').value, kind: $('uh-kind').value, q: $('uh-search').value.trim(), definitions: String($('uh-defs').checked) });
    if (device === undefined) device = location.hash.split('/')[1];
    if (device) q.set('device', device);
    const mine = ++historyAsk;
    const h = await api(`updates/history?${q}`);
    if (mine !== historyAsk) return;   // a newer search is on its way
    $('uh-cmds').replaceChildren(...[
      updateCmd('Refresh', 'refresh-cw', () => loadUpdateHistory()),
      updateCmd('Export', 'download', () => csvDownload('update-history', [['When', 'PC', 'Kind', 'Update', 'KB', 'Version', 'Result', 'Details', 'Approved by'],
        ...h.rows.map((r) => [r.at, r.hostname, updateKind(r.kind), r.title, r.kb ?? '', r.version ?? '', r.ok ? 'Installed' : 'Failed', r.why ?? r.message ?? '', r.approvedBy ?? ''])])),
      device ? el('a', { href: '#updatehistory', class: 'small' }, 'Show every PC') : null,
    ].filter(Boolean));
    $('uh-count').textContent = h.total ? `${plural(h.total, 'install')}: ${h.installed} worked, ${h.failed} failed.${h.rows.length >= 1000 ? ' Showing the latest 1,000.' : ''}` : '';
    $('uh-rows').replaceChildren(...h.rows.map((r) => el('tr', {},
      el('td', { class: 'nowrap' }, patchWhen(r.at)),
      el('td', {}, el('a', { href: `#device/${r.deviceId}` }, r.hostname)),
      el('td', {}, el('strong', { class: 'name' }, r.title), el('span', { class: 'sub-line' }, [updateKind(r.kind), r.version].filter(Boolean).join(' · '))),
      el('td', {}, el('span', { class: `pill ${r.ok ? 'ok' : 'bad'}` }, icon(r.ok ? 'check' : 'x', 'sm'), r.ok ? ' Installed' : ' Failed'),
        r.ok ? null : el('span', { class: 'sub-line' }, r.why ?? r.message ?? '')),
      el('td', {}, r.approvedBy ?? el('span', { class: 'muted' }, 'Not recorded')))));
    $('uh-empty').hidden = h.rows.length > 0;
    $('uh-empty').textContent = 'No installs match.';
  }
  let historyTimer;
  $('uh-search').addEventListener('input', () => { clearTimeout(historyTimer); historyTimer = setTimeout(() => loadUpdateHistory(), 250); });
  ['uh-days', 'uh-status', 'uh-kind', 'uh-defs'].forEach((id) => $(id).addEventListener('change', () => loadUpdateHistory()));

  // ----- Quality updates -----

  function ringStateText(p) {
    switch (p.state) {
      case 'done': return 'Done';
      case 'failed': return `${p.failed} failed`;
      case 'installing': return p.note === 'Pushed to all now' ? 'Pushed' : 'Installing';
      case 'scheduled': return 'Scheduled';
      case 'gate': return 'Waiting for the ring before';
      case 'approve': return 'Needs your approval';
      case 'held': return 'Feature update';
      case 'off': return 'Off in this ring';
      case 'paused': return 'Paused';
      case 'ring-paused': return 'Ring paused';
      case 'declined': return 'Declined';
      default: return p.state;
    }
  }

  const QUALITY_TABS = [['month', 'This month'], ['approval', 'Waiting for approval'], ['all', 'All updates'], ['declined', 'Declined']];

  function qualityInTab(u, tab) {
    if (tab === 'declined') return !!u.declinedAt;
    if (u.declinedAt) return false;
    if (tab === 'approval') return u.rings.some((p) => p.state === 'approve');
    if (tab === 'month') {
      const seen = u.firstSeen ? new Date(u.firstSeen) : null;
      return u.waiting + u.installing + u.failed > 0 || (seen && Date.now() - seen < 35 * 86400000);
    }
    return true;
  }

  async function loadQuality(arg) {
    const [tab, key] = (arg ?? '').split('?');
    if (QUALITY_TABS.some(([k]) => k === tab)) qualityTab = tab;
    if (key) qualityPick = decodeURIComponent(key);
    qualityData = await api('updates/quality');
    const classes = [...new Set(qualityData.updates.map((u) => u.classification))].sort();
    const keep = (sel, opts, any) => {
      const v = sel.value;
      sel.replaceChildren(el('option', { value: '' }, any), ...opts.map(([val, label]) => el('option', { value: val }, label)));
      sel.value = opts.some(([val]) => String(val) === v) ? v : '';
    };
    keep($('quality-class'), classes.map((c) => [c, c]), 'Classification: any');
    keep($('quality-ring'), qualityData.rings.map((r) => [String(r.id), r.name]), 'Ring: any');
    renderQuality();
  }

  function renderQuality() {
    const { rings, updates } = qualityData;
    const admin = isFullAdmin();
    $('quality-tabs').replaceChildren(...QUALITY_TABS.map(([k, label]) => {
      const n = updates.filter((u) => qualityInTab(u, k)).length;
      return el('button', { type: 'button', role: 'tab', 'aria-selected': String(k === qualityTab), onclick: () => { qualityTab = k; renderQuality(); } },
        label, k === 'approval' && n ? el('span', { class: 'count' }, ` (${n})`) : null);
    }));
    const text = $('quality-search').value.trim().toLowerCase();
    const cls = $('quality-class').value;
    const ring = Number($('quality-ring').value) || null;
    const shown = updates.filter((u) => qualityInTab(u, qualityTab)
      && (!text || `${u.title} ${u.kb ?? ''} ${u.key}`.toLowerCase().includes(text))
      && (!cls || u.classification === cls)
      && (!ring || u.rings.some((p) => p.ringId === ring)));
    if (!shown.some((u) => u.key === qualityPick)) qualityPick = null;
    const picked = updates.find((u) => u.key === qualityPick);

    const canRoll = picked && picked.kb && picked.installed > 0;
    $('quality-cmds').replaceChildren(...[
      admin ? updateCmd('Push to all now', 'zap', () => pushUpdate(picked), !picked || picked.waiting === 0) : null,
      admin ? updateCmd(picked?.paused ? 'Start again' : 'Pause', picked?.paused ? 'play' : 'pause', () => pauseUpdate(picked, !picked.paused).then(() => loadQuality()), !picked || !!picked.declinedAt) : null,
      canApproveUpdates() ? updateCmd('Approve', 'check', () => approveForRings(picked), !picked || !!picked.declinedAt || picked.waiting === 0) : null,
      admin ? updateCmd(picked?.declinedAt ? 'Restore' : 'Decline', picked?.declinedAt ? 'rotate-ccw' : 'ban', () => declineUpdate(picked, !picked.declinedAt), !picked) : null,
      admin ? updateCmd('Roll back', 'history', () => rollBackUpdate(picked), !canRoll, picked && !canRoll ? (picked.kb ? 'No PC has it installed' : 'Only updates with a KB number can be rolled back') : null) : null,
      el('span', { class: 'sep' }),
      canApproveUpdates() ? updateCmd('Check PCs now', 'refresh-cw', checkPcsNow) : null,
      updateCmd('Export', 'download', () => csvDownload('quality-updates', [['Update', 'KB', 'Classification', 'First seen', 'Installed', 'Installing', 'Waiting', 'Failed', 'Needs restart', 'Declined', 'Paused'],
        ...shown.map((u) => [u.title, u.kb ?? '', u.classification, u.firstSeen ? u.firstSeen.slice(0, 10) : '', u.installed, u.installing, u.waiting, u.failed, u.restart, u.declinedAt ? 'Yes' : '', u.paused ? 'Yes' : ''])])),
      !picked && (admin || canApproveUpdates()) ? el('span', { class: 'muted small' }, 'Pick an update to act on it.') : null,
    ].filter(Boolean));

    $('quality').replaceChildren(...shown.map((u) => {
      const pills = qualityPills(u, rings);
      const sub = [u.kb, u.classification, u.mayRestart ? 'needs restart' : null].filter(Boolean).join(' · ');
      const acts = qualityRowActions(u);
      return el('tr', { class: u.key === qualityPick ? 'picked' : null },
        el('td', { class: 'pick' }, el('input', { type: 'radio', name: 'quality-pick', 'aria-label': `Pick ${u.title}`, checked: u.key === qualityPick ? '' : null,
          onchange: () => { qualityPick = u.key; renderQuality(); } })),
        el('td', {}, el('strong', { class: 'name' }, u.title), el('span', { class: 'sub-line' }, sub),
          u.declinedAt ? el('span', { class: 'sub-line' }, `Declined by ${u.declinedBy ?? 'someone'} ${monthDay(u.declinedAt)}${u.rolledBack ? ', after a roll back' : ''}`) : null),
        el('td', { class: 'nowrap' }, monthDay(u.firstSeen)),
        el('td', {}, el('div', { class: 'ring-pills' }, ...pills)),
        el('td', { class: 'row-links' }, ...acts));
    }));
    const empty = $('quality-empty');
    empty.hidden = shown.length > 0;
    empty.textContent = updates.length === 0 ? 'No Windows quality updates yet. PCs report what Windows Update offers them when they check for updates.'
      : qualityTab === 'approval' ? 'Nothing is waiting for your approval.' : 'No updates match.';
  }

  function qualityPills(u, rings) {
    if (u.declinedAt) return [el('span', { class: 'pill paused' }, icon('ban', 'sm'), ' Declined')];
    if (u.pushed && u.waiting + u.installing === 0) return [el('span', { class: 'pill ok' }, icon('zap', 'sm'), ` Pushed to all by ${u.pushed.by} · ${u.installed}/${u.installed + u.failed}`)];
    const total = u.installed + u.installing + u.waiting + u.failed;
    if (u.rings.length > 1 && u.rings.every((p) => p.state === 'done')) {
      return [el('span', { class: 'pill ok' }, icon('check', 'sm'), ` All rings · ${u.installed}/${total}`)];
    }
    const out = u.rings.map((p) => {
      const n = p.installed + p.installing + p.waiting + p.failed;
      const cls = { done: 'ok', failed: 'bad', installing: 'info', scheduled: 'info', approve: 'warn', paused: 'paused', 'ring-paused': 'paused', declined: 'paused', gate: 'info', held: 'paused', off: 'paused' }[p.state] ?? '';
      const ico = { done: 'check', failed: 'x', installing: 'clock', scheduled: 'calendar-clock', approve: 'hand', paused: 'pause', 'ring-paused': 'pause', gate: 'clock', held: 'ban', off: 'ban' }[p.state];
      const extra = p.state === 'scheduled' && p.due ? ` · starts ${monthDay(p.due)}` : p.due ? ` · due ${monthDay(p.due)}` : p.state === 'approve' ? ' · approve' : p.state === 'paused' ? ' · paused' : p.state === 'gate' ? ' · waiting for the ring before' : p.state === 'ring-paused' ? ' · ring paused' : p.state === 'off' ? ' · off' : '';
      return el('span', { class: `pill ${cls}`, title: p.note ?? ringStateText(p) }, ico ? icon(ico, 'sm') : null, ` ${p.ring} ${p.installed}/${n}${extra}`);
    });
    if (u.failed && !u.rings.some((p) => p.state === 'failed')) out.push(el('span', { class: 'pill bad' }, icon('x', 'sm'), ` ${u.failed} failed`));
    if (u.paused) out.push(el('span', { class: 'pill paused' }, icon('pause', 'sm'), ` Paused by ${u.paused.by}`));
    if (u.pushed) out.push(el('span', { class: 'pill ok' }, icon('zap', 'sm'), ` Pushed to all by ${u.pushed.by}`));
    return out.length ? out : [el('span', { class: 'muted' }, 'No PC in a ring needs it')];
  }

  function qualityRowActions(u) {
    const admin = isFullAdmin();
    const link = (label, ico, fn) => el('button', { type: 'button', class: 'link-btn', onclick: (e) => { e.stopPropagation(); fn(); } }, icon(ico, 'sm'), label);
    const out = [];
    if (u.declinedAt) { if (admin) out.push(link('Restore', 'rotate-ccw', () => declineUpdate(u, false))); return out; }
    const pending = u.waiting + u.installing > 0;
    if (u.pushed && !pending) return [el('span', { class: 'muted small' }, 'Skipped waits and windows')];
    if (admin && pending && u.waiting > 0) out.push(link(u.paused ? 'Start again' : 'Pause', u.paused ? 'play' : 'pause', () => pauseUpdate(u, !u.paused).then(() => loadQuality())));
    if (admin && u.waiting > 0 && !u.pushed) out.push(link('Push to all now', 'zap', () => pushUpdate(u)));
    if (canApproveUpdates() && u.rings.some((p) => p.state === 'approve')) {
      const need = u.rings.filter((p) => p.state === 'approve');
      out.push(link(need.length === 1 ? `Approve for ${need[0].ring}` : 'Approve…', 'check', () => approveForRings(u)));
    }
    if (admin && !pending && u.kb && u.installed > 0) out.push(link('Roll back', 'history', () => rollBackUpdate(u)));
    return out.flatMap((x, i) => (i ? [el('span', { class: 'muted' }, ' · '), x] : [x]));
  }

  async function pauseUpdate(u, paused) {
    if (!u) return;
    await api('updates/quality/pause', { method: 'POST', body: JSON.stringify({ key: u.key, paused }) });
    toast(paused ? `Paused ${u.title}. Rings don't approve it until you start it again.` : `${u.title} goes ahead in each ring again.`, 'ok');
  }

  async function pushUpdate(u) {
    if (!u) return;
    if (!await ask(`Push ${u.title} to every PC now?`,
      'Every PC that needs it installs it at its next check-in, skipping ring waits, gates and maintenance windows. Use this for urgent security fixes. DeviceHaven still never forces a restart.',
      { ok: 'Push to all now', danger: true })) return;
    const r = await api('updates/quality/push', { method: 'POST', body: JSON.stringify({ key: u.key }) });
    toast(`Pushed: ${plural(r.installs, 'PC')} will install it now.`, 'ok');
    loadQuality();
  }

  async function approveForRings(u) {
    if (!u) return;
    const need = u.rings.filter((p) => p.waiting > 0);
    if (!need.length) { toast('No PC is waiting for this update.', 'info'); return; }
    const boxes = need.map((p) => el('input', { type: 'checkbox', value: p.ringId, checked: p.state === 'approve' || need.length === 1 ? '' : null }));
    const done = ask(`Approve ${u.title}`, '', { ok: 'Approve' });
    $('cf-text').replaceWith(el('div', { id: 'cf-text', class: 'radio-list' },
      el('p', { class: 'muted' }, 'Which rings get it? Their PCs install it at their next check-in or maintenance window.'),
      ...need.map((p, i) => el('label', {}, boxes[i], ` ${p.ring}`, el('span', { class: 'muted small' }, ` · ${plural(p.waiting, 'PC')} waiting`)))));
    const ok = await done;
    $('cf-text').replaceWith(el('p', { id: 'cf-text' }));
    if (!ok) return;
    const ringIds = boxes.filter((b) => b.checked).map((b) => Number(b.value));
    if (!ringIds.length) { toast('No ring picked, so nothing was approved.', 'info'); return; }
    const r = await api('updates/quality/approve', { method: 'POST', body: JSON.stringify({ key: u.key, ringIds }) });
    toast(`Approved for ${plural(r.installs, 'PC')}.`, 'ok');
    loadQuality();
  }

  async function declineUpdate(u, declined) {
    if (!u) return;
    if (declined && !await ask(`Decline ${u.title}?`, 'No ring installs it, and it moves to the Declined tab. You can restore it later.', { ok: 'Decline' })) return;
    await api(`updates/${declined ? 'decline' : 'undecline'}`, { method: 'POST', body: JSON.stringify({ items: [{ kind: 'windows', key: u.key }] }) });
    toast(declined ? 'Declined.' : 'Restored. Rings handle it as usual again.', 'ok');
    loadQuality();
  }

  async function rollBackUpdate(u) {
    if (!u) return;
    if (!await ask(`Roll back ${u.title}?`,
      `DeviceHaven runs a script on the ${plural(u.installed, 'PC')} that ${u.installed === 1 ? 'has' : 'have'} it to uninstall ${u.kb}, and declines it so it doesn't come back. PCs need a restart to finish; nothing restarts on its own. Some security updates can't be removed by Windows.`,
      { ok: 'Roll back', danger: true })) return;
    const r = await api('updates/quality/rollback', { method: 'POST', body: JSON.stringify({ key: u.key }) });
    toast(`Removing it from ${plural(r.sent, 'PC')}${r.skipped ? `; ${r.skipped} skipped because scripts are turned off` : ''}.`, 'ok');
    loadQuality();
  }

  ['quality-search', 'quality-class', 'quality-ring'].forEach((id) => $(id).addEventListener(id === 'quality-search' ? 'input' : 'change', () => qualityData && renderQuality()));

  // ---------- Update rings ----------
  // A ring says when its PCs get updates. Rings run in order, and each PC is in exactly one (the server works out which).

  let ringsData = null;     // { rings, groups } as the server sent them
  let ringPick = null;      // the ring picked on the list, for the toolbar
  let ringPage = null;      // the open ring: { id, saved, draft, history, tab }

  const RING_QUALITY = [
    { key: 'all', title: 'All quality updates', text: 'Security, cumulative, .NET and servicing stack updates' },
    { key: 'security', title: 'Only security and critical updates', text: 'Everything else waits for you on Updates waiting' },
    { key: 'approve', title: 'Only the ones I approve', text: 'Nothing installs until you press Approve' },
  ];
  const RING_TABS = [['windows', 'Windows updates'], ['drivers', 'Drivers and firmware'], ['apps', 'Apps'], ['linux', 'Linux'], ['macos', 'macOS'], ['installs', 'Installs and restarts'], ['assigned', 'Assigned to'], ['history', 'History']];
  const RING_ACTIONS = {
    'updates.ring_created': 'Made', 'updates.ring_saved': 'Changed', 'updates.ring_moved': 'Moved', 'updates.ring_paused': 'Paused',
    'updates.ring_resumed': 'Started again', 'updates.ring_deleted': 'Deleted',
  };

  function ringWindowText(w) {
    if (!w) return null;
    const days = w.days.length === 7 ? 'Every day' : [...w.days].sort((a, b) => ((a + 6) % 7) - ((b + 6) % 7)).map((d) => dayNames[d]).join(', ');
    return `${days}, ${w.startHour === w.endHour ? 'all day' : `${hourName(w.startHour)} to ${hourName(w.endHour)}`}`;
  }

  function ringWindowsCell(r, rings) {
    const s = r.settings;
    const gate = s.gateRingId ? rings.find((x) => x.id === s.gateRingId) : null;
    let main;
    if (s.quality === 'approve') main = 'Only ones you approve';
    else {
      const wait = s.qualityDelayDays ? `${s.qualityDelayDays}+ days` : null;
      main = gate ? `After ${gate.name}${wait ? `, ${wait}` : ''}` : wait ? `After ${plural(s.qualityDelayDays, 'day')}` : 'Right away';
      if (s.quality === 'security') main += ', security only';
    }
    return [main, el('span', { class: 'sub-line' }, s.qualityDeadlineDays ? `deadline ${plural(s.qualityDeadlineDays, 'day')}` : 'no deadline'), s.windowsVersion ? el('span', { class: 'sub-line' }, `keeps PCs on ${s.windowsVersion}`) : null];
  }

  function ringAppsText(s) {
    if (s.appsAuto === 'off') return 'You approve';
    const what = s.appsAuto === 'all' ? 'All apps' : plural((s.appAllowList ?? []).length, 'listed app');
    return `${what}, ${s.appDelayDays ? `after ${plural(s.appDelayDays, 'day')}` : 'right away'}${s.appExceptions?.length ? `, ${plural(s.appExceptions.length, 'exception')}` : ''}`;
  }

  function ringAssignedCell(r) {
    const inc = r.assigned.filter((t) => !t.excluded);
    const exc = r.assigned.filter((t) => t.excluded);
    const out = [];
    if (r.isDefault) out.push(el('div', {}, 'Every PC'));
    out.push(...inc.map((t) => el('div', {}, t.name ?? t.target)));
    out.push(...exc.map((t) => el('div', {}, el('span', { class: 'bad' }, 'Not '), t.name ?? t.target)));
    return out.length ? out : el('span', { class: 'muted' }, 'Nobody yet');
  }

  // ---------- Staged rollouts ----------

  let rolloutsData = null;
  let rolloutsTimer = 0;

  /** The number on the menu: rollouts that are paused and need someone. */
  function rolloutsBadge(list) {
    const paused = list.filter((r) => r.state === 'paused').length;
    $('nav-rollouts').textContent = paused;
    $('nav-rollouts').hidden = !paused;
  }

  /** On an app's or GPO's page: a line saying its change hasn't reached every device yet. */
  async function rolloutNote(kind, subject) {
    const data = await api('rollouts').catch(() => null);
    const r = data?.rollouts.find((x) => x.kind === kind && x.subject.toLowerCase() === subject.toLowerCase() && (x.state === 'running' || x.state === 'paused'));
    if (!r) return null;
    const total = r.stages.reduce((n, s) => n + s.total, 0);
    const sent = r.stages.reduce((n, s) => n + s.sent, 0);
    return el('div', { class: `callout rollout-note ${r.state === 'paused' ? 'warn' : ''}` }, icon(r.state === 'paused' ? 'pause' : 'list-checks'),
      el('span', {}, r.state === 'paused' ? 'The last change is paused: ' : 'The last change is rolling out in stages: ', `${sent} of ${plural(total, 'device')} got it so far. `,
        el('a', { href: '#rollouts' }, 'Open Staged rollouts')));
  }

  async function loadRollouts() {
    clearTimeout(rolloutsTimer);
    const needs = [api('rollouts')];
    if (!state.groups.length) needs.push(api('groups').then((g) => { state.groups = g; }).catch(() => {}));
    if (!state.devices.length) needs.push(api('devices').then((d) => { state.devices = d; }).catch(() => {}));
    needs.push(api('smart-groups').then((g) => { state.smartGroups = g; }).catch(() => {}));
    [rolloutsData] = await Promise.all(needs);
    renderRollouts();
    renderRolloutSettings();
    againRollouts();
  }

  // The rollouts themselves are read again every 15 seconds; the settings form is left alone, someone may be typing in it.
  function againRollouts() {
    clearTimeout(rolloutsTimer);
    rolloutsTimer = setTimeout(async () => {
      if ($('view-rollouts').hidden) return;
      try { rolloutsData.rollouts = (await api('rollouts')).rollouts; renderRollouts(); } catch { /* the next look tries again */ }
      againRollouts();
    }, 15000);
  }

  const rolloutKinds = { agent: ['Agent update', 'download'], app: ['App', 'app-window'], policy: ['Group Policy', 'scroll-text'] };
  const stageNames = { 1: 'Test devices', 2: 'Second group', 3: 'Everyone else' };
  const hoursText = (h) => (h % 24 === 0 ? plural(h / 24, 'day') : plural(h, 'hour'));

  function renderRollouts() {
    const list = rolloutsData.rollouts;
    rolloutsBadge(list);
    const live = list.filter((r) => r.state === 'running' || r.state === 'paused');
    const past = list.filter((r) => !live.includes(r));
    $('rollouts-live').replaceChildren(...(live.length ? live.map(rolloutCard) : [el('div', { class: 'card' }, el('div', { class: 'empty-state' }, icon('list-checks'),
      el('strong', {}, 'Nothing is rolling out right now'), el('span', {}, 'The next change of a kind you switch on below shows here, stage by stage.')))]));
    $('rollouts-past-card').hidden = !past.length;
    $('rollouts-past').replaceChildren(...past.map((r) => {
      const total = r.stages.reduce((n, s) => n + s.total, 0);
      const done = r.stages.reduce((n, s) => n + s.done, 0);
      return clickableRow(el('tr', {}, el('td', {}, el('strong', {}, r.title), el('span', { class: 'sub-line' }, rolloutKinds[r.kind]?.[0])),
        el('td', {}, ago(r.createdAt), el('span', { class: 'sub-line' }, `by ${r.createdBy}`)),
        el('td', {}, el('span', { class: `pill ${r.state === 'done' ? 'ok' : ''}`.trim() }, r.state === 'done' ? 'Finished' : 'Replaced'), r.reason ? el('span', { class: 'sub-line' }, r.reason) : null),
        el('td', {}, `${done} of ${total}`)), () => openRollout(r.id));
    }));
  }

  function rolloutCard(r) {
    const [kind, ico] = rolloutKinds[r.kind] ?? ['Change', 'info'];
    const paused = r.state === 'paused';
    const here = r.stages.find((s) => s.stage === r.stage);
    const act = async (path, done) => {
      const res = await api(`rollouts/${r.id}/${path}`, { method: 'POST' });
      toast(done(res), 'ok');
      loadRollouts();
    };
    const waiting = !here ? '' : r.stage === 3 ? 'Devices that are switched off get it when they\'re back.'
      : here.done === 0 ? (here.sent ? 'Waiting to hear how it went.' : 'Waiting for these devices to check in.')
        : `The next stage starts once this has worked for ${hoursText(r.waitHours)}.`;
    const last = r.stage === 3;
    return el('div', { class: 'card rollout' },
      el('div', { class: 'card-head' },
        el('div', {}, el('h2', {}, icon(ico), ' ', r.title), el('p', { class: 'muted small' }, `${kind} · started ${ago(r.createdAt).toLowerCase()} by ${r.createdBy}`)),
        el('span', { class: `pill ${paused ? 'warn' : 'info'}` }, paused ? 'Paused' : 'Rolling out')),
      paused ? el('div', { class: 'callout warn' }, icon('triangle-alert'), el('span', {}, `${r.reason ?? 'Paused.'} No more devices get it until you decide.`,
        r.kind === 'policy' ? ' To undo it everywhere, open the GPO and restore the last version in its History.' : '')) : null,
      el('ol', { class: 'rollout-stages' }, ...r.stages.map((s) => {
        const at = s.stage < r.stage ? 'past' : s.stage === r.stage ? 'now' : 'later';
        return el('li', { class: at }, el('strong', {}, stageNames[s.stage]),
          el('progress', { class: 'bar', max: s.total, value: s.done, 'aria-label': `${stageNames[s.stage]}: ${s.done} of ${s.total} done` }),
          el('span', { class: 'small' }, `${s.done} of ${plural(s.total, 'device')} done`),
          s.failed ? el('span', { class: 'small bad-text' }, `${s.failed} failed`) : null,
          at === 'now' && !paused ? el('span', { class: 'small muted' }, waiting) : at === 'later' ? el('span', { class: 'small muted' }, 'Not started') : null);
      })),
      el('div', { class: 'row-actions left' },
        el('button', { type: 'button', class: 'btn', onclick: () => openRollout(r.id) }, icon('list'), 'See devices'),
        isFullAdmin() ? [
          paused ? el('button', { type: 'button', class: 'btn', onclick: async () => {
            if (await ask(`Continue ${r.title}?`, 'It goes on from this stage. The failures so far no longer count; new ones can pause it again.', { ok: 'Continue' })) act('resume', () => 'The rollout goes on.');
          } }, icon('play'), 'Continue') : el('button', { type: 'button', class: 'btn', onclick: () => act('pause', () => 'Paused. No more devices get it.') }, icon('pause'), 'Pause'),
          !last && !paused ? el('button', { type: 'button', class: 'btn', onclick: async () => {
            if (await ask('Start the next stage now?', 'It doesn\'t wait to see how this stage does.', { ok: 'Start next stage' })) act('next', (x) => `Started for ${plural(x.devices, 'more device')}.`);
          } }, icon('skip-forward'), 'Start next stage') : null,
          !last || paused ? el('button', { type: 'button', class: 'btn', onclick: async () => {
            if (await ask(`Give ${r.title} to every device now?`, 'It skips the remaining stages.', { ok: 'Give to everyone', danger: paused })) act('everyone', (x) => `Sent to ${plural(x.devices, 'more device')}.`);
          } }, icon('send'), 'Give to everyone') : null] : null));
  }

  async function openRollout(id) {
    const { rollout: r, devices } = await api(`rollouts/${id}`);
    const status = (d) => (d.result === 'done' ? ['ok', 'Done'] : d.result === 'failed' ? ['bad', 'Failed'] : d.offeredAt ? ['info', 'Sent'] : ['', 'Waiting']);
    openDrawer(el('div', {}, el('div', { class: 'table-wrap' }, el('table', {},
      el('thead', {}, el('tr', {}, el('th', {}, 'Device'), el('th', {}, 'Stage'), el('th', {}, 'Status'), el('th', {}, 'Last seen'))),
      el('tbody', {}, ...devices.map((d) => {
        const [cls, text] = status(d);
        return el('tr', {}, el('td', {}, el('a', { href: `#device/${d.deviceId}` }, d.hostname)), el('td', {}, stageNames[d.stage]),
          el('td', {}, el('span', { class: `pill ${cls}`.trim() }, text), d.message ? el('span', { class: 'sub-line' }, d.message) : null), el('td', {}, ago(d.lastSeen)));
      }))))), r.title, { wide: true });
  }

  function renderRolloutSettings() {
    const s = rolloutsData.settings;
    const admin = isFullAdmin();
    let test = s.test.map((t) => ({ ...t }));
    const off = admin ? null : '';
    const check = (id, on, text, help) => el('label', { class: 'check' }, el('input', { type: 'checkbox', id, checked: on ? '' : null, disabled: off }), el('span', {}, text, help ? el('small', { class: 'sub-line' }, help) : null));
    const num = (id, label, value, max, help) => el('label', {}, label, el('input', { type: 'number', id, min: 1, max, value, required: '', disabled: off }), el('small', {}, help));
    const chips = el('div', { class: 'chips static' });
    const pick = el('select', { id: 'ro-pick', disabled: off });
    const draw = () => {
      chips.replaceChildren(...(test.length ? test.map((t) => el('span', { class: 'pill' }, t.name, admin ? el('button', { type: 'button', class: 'pill-x', 'aria-label': `Remove ${t.name}`,
        onclick: () => { test = test.filter((x) => x !== t); draw(); } }, '×') : null)) : [el('span', { class: 'muted small' }, 'DeviceHaven picks: a tenth of the devices, the ones seen most recently (at least one).')]));
      const options = (kind, label, list) => {
        const left = list.filter((o) => !test.some((t) => t.kind === kind && t.id === String(o.id)));
        return left.length ? el('optgroup', { label }, ...left.map((o) => el('option', { value: `${kind}:${o.id}` }, o.name))) : null;
      };
      pick.replaceChildren(...[el('option', { value: '' }, 'Add a device or group…'),
        options('device', 'Devices', state.devices.filter((d) => !d.revoked).map((d) => ({ id: d.id, name: d.displayName ?? d.hostname }))),
        options('group', 'Groups', state.groups.map((g) => ({ id: g.id, name: g.name }))),
        options('smart', 'Smart groups', (state.smartGroups ?? []).map((g) => ({ id: g.id, name: g.name })))].filter(Boolean));
    };
    pick.addEventListener('change', () => {
      const at = pick.value.indexOf(':');
      if (at < 0) return;
      test.push({ kind: pick.value.slice(0, at), id: pick.value.slice(at + 1), name: pick.selectedOptions[0].textContent });
      draw();
    });
    draw();
    const form = $('rollouts-form');
    form.replaceChildren(...[
      el('div', { class: 'card-head' }, el('div', {}, el('h2', {}, 'Settings'), el('p', { class: 'muted small' }, 'Rollouts already going keep the settings they started with.'))),
      el('div', { class: 'rollout-form' },
        el('fieldset', {}, el('legend', {}, 'Roll out in stages'),
          check('ro-agent', s.agentMode === 'staged', 'Agent updates', s.agentMode === 'manual' ? 'Now set to update only when you choose. Ticking this updates agents by themselves, in stages.' : 'New agent versions that come with a server update.'),
          check('ro-apps', s.apps, 'Apps', 'Required apps, when you assign them to more devices or upload a new package version.'),
          check('ro-policies', s.policies, 'Group Policy', 'Changes to a GPO. Devices keep the old settings until it\'s their turn. Undoing a change or switching a GPO off reaches every device at once.')),
        el('div', { class: 'field' }, el('strong', {}, 'Test devices (first stage)'), chips, admin ? pick : null),
        el('div', { class: 'grid2' },
          num('ro-second', 'Second stage (% of the other devices)', s.secondPercent, 100, 'Skipped when fewer than 4 are left. Then everyone else.'),
          num('ro-wait', 'Wait between stages (hours)', s.waitHours, 336, 'How long a change must work before the next stage starts.'),
          num('ro-fail', 'Pause when this many fail (%)', s.maxFailPercent, 100, 'Of the devices that got it so far. You also get an alert.')),
        admin ? el('div', { class: 'row-actions left' }, el('button', { type: 'submit', class: 'btn primary' }, 'Save')) : null)]);
    form.onsubmit = async (e) => {
      e.preventDefault();
      const agent = $('ro-agent').checked;
      rolloutsData.settings = await api('rollouts/settings', { method: 'PUT', body: JSON.stringify({
        agent, apps: $('ro-apps').checked, policies: $('ro-policies').checked, test: test.map(({ kind, id }) => ({ kind, id })),
        secondPercent: Number($('ro-second').value), waitHours: Number($('ro-wait').value), maxFailPercent: Number($('ro-fail').value),
      }) });
      toast('Staged rollout settings saved.', 'ok');
      renderRolloutSettings();
    };
  }

  async function loadRings() {
    ringsData = await api('update-rings');
    renderRings();
  }

  function renderRings() {
    const { rings } = ringsData;
    if (!rings.some((r) => r.id === ringPick)) ringPick = null;
    const admin = isFullAdmin();
    const picked = rings.find((r) => r.id === ringPick);
    const at = picked ? rings.indexOf(picked) : -1;
    const btn = (label, ico, onclick, disabled) => el('button', { type: 'button', class: 'btn subtle', disabled: disabled ? '' : null, onclick }, icon(ico), label);
    $('rings-cmds').replaceChildren(...(admin ? [
      btn('Create ring', 'plus', () => createRing(null)),
      btn('Move up', 'arrow-up', () => moveRing(picked, 'up'), !picked || at === 0),
      btn('Move down', 'arrow-down', () => moveRing(picked, 'down'), !picked || at === rings.length - 1),
      btn(picked?.settings.paused ? 'Start ring again' : 'Pause ring', picked?.settings.paused ? 'play' : 'pause', () => pauseRing(picked), !picked),
      btn('Duplicate', 'copy', () => createRing(picked), !picked),
      btn('Delete', 'trash-2', () => deleteRing(picked), !picked || picked.isDefault),
      picked ? null : el('span', { class: 'muted small' }, 'Pick a ring to move, pause, copy or delete it.'),
    ].filter(Boolean) : [el('span', { class: 'muted small' }, 'Only admins can change update rings.')]));
    $('rings').replaceChildren(...rings.map((r) => clickableRow(el('tr', { class: r.id === ringPick ? 'picked' : null },
      el('td', { class: 'pick' }, admin ? el('input', { type: 'radio', name: 'ring-pick', 'aria-label': `Pick ${r.name}`, checked: r.id === ringPick ? '' : null,
        onchange: () => { ringPick = r.id; renderRings(); } }) : null),
      el('td', {}, r.order),
      el('td', {}, el('a', { href: `#ring/${r.id}`, class: 'name' }, r.name), r.settings.paused ? [' ', el('span', { class: 'pill paused' }, 'Paused')] : null,
        r.isDefault ? el('span', { class: 'sub-line' }, 'For every PC no other ring covers') : null),
      el('td', {}, ringAssignedCell(r)),
      el('td', {}, ...ringWindowsCell(r, rings)),
      el('td', {}, { auto: 'Automatic', never: 'Off' }[r.settings.drivers] ?? 'You approve', el('span', { class: 'sub-line' }, `BIOS: ${({ auto: 'automatic', never: 'off' }[r.settings.firmware] ?? 'you approve')}`)),
      el('td', {}, ringAppsText(r.settings)),
      el('td', {}, ringWindowText(r.settings.window) ?? 'Any time'),
      el('td', {}, r.pcs)), () => { location.hash = `ring/${r.id}`; })));
  }

  async function createRing(from) {
    const name = await askText(from ? `Copy ${from.name}` : 'Create an update ring', 'Name', from ? `${from.name} copy` : '');
    if (!name) return;
    const r = await api('update-rings', { method: 'POST', body: JSON.stringify({ name, copyFrom: from?.id ?? null }) });
    toast(`Made ${r.ring.name}. Assign it to groups or PCs on its Assigned to tab.`, 'ok');
    location.hash = `ring/${r.ring.id}`;
  }

  async function moveRing(r, direction) {
    await api(`update-rings/${r.id}/move`, { method: 'POST', body: JSON.stringify({ direction }) });
    loadRings();
  }

  async function pauseRing(r) {
    const paused = !r.settings.paused;
    if (paused && !await ask(`Pause ${r.name}?`, 'It stops approving updates by itself (virus definitions still install). Updates already approved still install. Rings waiting for it wait too.', { ok: 'Pause ring' })) return;
    await api(`update-rings/${r.id}/pause`, { method: 'POST', body: JSON.stringify({ paused }) });
    toast(paused ? `${r.name} is paused.` : `${r.name} approves updates again.`, 'ok');
    if (!$('view-rings').hidden) loadRings(); else loadRingPage(r.id);
  }

  async function deleteRing(r) {
    if (!await ask(`Delete the ${r.name} ring?`, `${r.pcs ? `Its ${plural(r.pcs, 'PC')} move to the next ring that covers them (Everyone if none). ` : ''}Rings that waited for it wait for what it waited for.`, { ok: 'Delete ring', danger: true })) return;
    await api(`update-rings/${r.id}`, { method: 'DELETE' });
    toast(`Deleted ${r.name}.`, 'ok');
    if (location.hash !== '#rings') location.hash = 'rings'; else loadRings();
  }

  // ----- One ring -----

  const ringClone = (r) => ({
    name: r.name, settings: JSON.parse(JSON.stringify(r.settings)),
    assigned: r.assigned.map((t) => ({ kind: t.kind, target: t.target, excluded: !!t.excluded, name: t.name, path: t.path, pcs: t.pcs })),
  });
  const ringKey = (d) => JSON.stringify({ n: d.name, s: d.settings, a: d.assigned.map((t) => [t.kind, t.target, t.excluded]) });
  const ringDirty = () => !!ringPage && ringKey(ringPage.draft) !== ringKey(ringClone(ringPage.saved));

  function ringLeaving(newHash) {
    if (!ringDirty()) return false;
    return newHash.replace(/^#/, '') !== `ring/${ringPage.id}`;
  }

  async function renderRingPage(arg) {
    const id = Number(arg);
    if (!id) { location.hash = 'rings'; return; }
    if (ringPage?.id !== id) ringPage = { id, tab: 'windows' };
    await loadRingPage(id);
  }

  async function loadRingPage(id) {
    let data;
    try { [data, ringsData] = await Promise.all([api(`update-rings/${id}`), api('update-rings')]); } catch { location.hash = 'rings'; return; }
    if (ringPage?.id !== id || $('view-ring').hidden) return;
    ringPage.saved = data.ring;
    ringPage.history = data.history;
    ringPage.draft = ringClone(data.ring);
    drawRingPage();
  }

  function drawRingPage() {
    const r = ringPage.saved;
    const rings = ringsData.rings;
    document.title = `${r.name} | DeviceHaven`;
    const crumbs = [el('a', { href: '#overview' }, 'Home'), el('a', { href: '#rings' }, 'Updates'), el('a', { href: '#rings' }, 'Update rings'), el('span', {}, r.name)];
    $('crumbs').replaceChildren(...crumbs.flatMap((x, i) => (i ? [el('span', { class: 'sep', 'aria-hidden': 'true' }, '›'), x] : [x])));
    $('ring-name').replaceChildren(...[ringPage.draft.name, el('span', { class: 'muted thin' }, ' | Update ring'), r.settings.paused ? el('span', { class: 'pill paused' }, 'Paused') : null].filter(Boolean));
    $('ring-sub').textContent = `Ring ${r.order} of ${rings.length}. ${r.description ?? (r.isDefault ? 'Every PC that no other ring covers, including new PCs.' : '')}`;
    $('ring-tabs').replaceChildren(...RING_TABS.map(([k, label]) => el('button', { type: 'button', role: 'tab', 'aria-selected': String(ringPage.tab === k),
      onclick: () => { ringPage.tab = k; drawRingPage(); } }, label)));
    drawRingBar();
    $('ring-pane').replaceChildren(({ windows: ringWindowsPane, drivers: ringDriversPane, apps: ringAppsPane, linux: ringLinuxPane, macos: ringMacPane, installs: ringInstallsPane, assigned: ringAssignedPane, history: ringHistoryPane })[ringPage.tab]());
  }

  function drawRingBar() {
    const r = ringPage.saved;
    const gate = ringsData.rings.find((x) => x.id === ringPage.draft.settings.gateRingId);
    const admin = isFullAdmin();
    const dirty = ringDirty();
    $('ring-bar').replaceChildren(...[icon('info', 'sm'),
      el('span', { class: 'grow' }, 'Ring ', el('strong', {}, r.order), ' · ', el('strong', {}, ringPage.draft.name), ` · ${plural(r.pcs, 'PC')} · `,
        gate ? ['starts after ', el('strong', {}, gate.name)] : 'starts right away',
        dirty ? el('span', { class: 'warn-text' }, ' · changes not saved') : null),
      admin ? el('button', { type: 'button', class: 'btn subtle', onclick: async () => {
        const name = await askText('Rename this ring', 'Name', ringPage.draft.name);
        if (name) { ringPage.draft.name = name; drawRingPage(); }
      } }, icon('pencil'), 'Rename') : null,
      admin ? el('button', { type: 'button', class: 'btn subtle', onclick: () => pauseRing(r) }, icon(r.settings.paused ? 'play' : 'pause'), r.settings.paused ? 'Start again' : 'Pause') : null,
      admin && dirty ? el('button', { type: 'button', class: 'btn', onclick: () => { ringPage.draft = ringClone(r); drawRingPage(); } }, 'Discard') : null,
      admin ? el('button', { type: 'button', class: 'btn primary', disabled: dirty ? null : '', onclick: reviewRing }, 'Review and save') : null].filter(Boolean));
  }

  /** A changed setting: redraw the bar, and the pane too when asked (for choices that show or hide things). */
  function ringChanged(redraw = false) {
    if (redraw) drawRingPage(); else drawRingBar();
  }

  const ringSec = (ico, title, note, ...rows) => el('div', { class: 'card ring-sec' },
    el('div', { class: 'ring-sec-head' }, icon(ico), el('h2', {}, title), note ? el('span', { class: 'muted small' }, note) : null), ...rows);
  const ringRow = (title, note, ...control) => el('div', { class: 'ring-row' },
    el('div', { class: 'ring-row-label' }, el('strong', {}, title), note ? el('span', { class: 'muted small' }, note) : null), el('div', { class: 'ring-row-control' }, ...control));

  function ringRadios(name, options, value, onpick) {
    const ro = !isFullAdmin();
    return el('div', { class: 'radio-list' }, ...options.map((o) => el('label', { class: 'radio' },
      el('input', { type: 'radio', name, value: o.key, checked: o.key === value ? '' : null, disabled: ro ? '' : null, onchange: () => onpick(o.key) }),
      el('span', {}, el('span', {}, o.title), o.text ? el('span', { class: 'muted small' }, o.text) : null))));
  }

  function ringNumber(value, min, max, onset, disabled) {
    const input = el('input', { type: 'number', class: 'num', min, max, value, disabled: disabled || !isFullAdmin() ? '' : null });
    input.addEventListener('input', () => {
      const n = Math.round(Number(input.value));
      if (input.value !== '' && Number.isFinite(n) && n >= min && n <= max) { onset(n); ringChanged(); }
    });
    return input;
  }

  function ringSelect(options, value, onset) {
    const s = el('select', { disabled: isFullAdmin() ? null : '' }, ...options.map(([v, label]) => el('option', { value: v, selected: String(v) === String(value ?? '') ? '' : null }, label)));
    s.addEventListener('change', () => onset(s.value));
    return s;
  }

  function ringWindowsPane() {
    const s = ringPage.draft.settings;
    const off = s.quality === 'approve';
    const deadlines = [['', 'No deadline'], ...[1, 2, 3, 5, 7, 10, 14, 21, 30].map((n) => [n, `${plural(n, 'day')} after it's approved`])];
    if (s.qualityDeadlineDays && !deadlines.some(([v]) => v === s.qualityDeadlineDays)) deadlines.push([s.qualityDeadlineDays, `${plural(s.qualityDeadlineDays, 'day')} after it's approved`]);
    return el('div', {},
      ringSec('shield-check', 'Monthly security and quality updates', 'The cumulative update every second Tuesday, plus .NET and other fixes',
        ringRow('Install automatically', 'Which updates go in without you approving each one',
          ringRadios('rq', RING_QUALITY, s.quality, (k) => { s.quality = k; ringChanged(true); })),
        ringRow('Wait after release', 'Gives the rings before this one time to find problems',
          el('div', { class: 'inline' }, ringNumber(s.qualityDelayDays, 0, 60, (n) => { s.qualityDelayDays = n; $('ring-timeline')?.replaceWith(ringTimeline(s)); }, off), el('span', {}, 'days after Microsoft releases it')),
          off ? el('small', { class: 'muted' }, 'Not used: you approve each update.') : null),
        ringRow('Deadline', 'When an approved update must be installed by',
          ringSelect(deadlines, s.qualityDeadlineDays, (v) => { s.qualityDeadlineDays = v ? Number(v) : null; ringChanged(true); }),
          el('small', { class: 'muted' }, 'Installs happen in the maintenance window first. At the deadline they install at the PC\'s next check-in, window or not. Restarts are never forced: people get reminders.')),
        off ? null : ringRow(`Timeline for ${new Date().toLocaleDateString([], { month: 'long' })}'s update`, null, ringTimeline(s))),
      ringSec('monitor', 'New Windows versions', 'Feature updates such as Windows 11 25H2, once a year',
        ringRow('Keep PCs on', 'Older PCs move to it. None go past it',
          ringSelect([['', 'The version they have'], ...['26H2', '25H2', '24H2'].concat(s.windowsVersion && !['26H2', '25H2', '24H2'].includes(s.windowsVersion) ? [s.windowsVersion] : []).map((v) => [v, `Windows 11 ${v}`])],
            s.windowsVersion, (v) => { s.windowsVersion = v || null; ringChanged(true); }),
          el('small', { class: 'muted' }, s.windowsVersion ? `After the same wait as monthly updates, PCs on older versions, Windows 10 included, install ${s.windowsVersion}. ` : 'PCs only move when you approve an upgrade on Updates waiting. ',
            el('a', { href: '#featureupdates' }, 'See which PCs are ready')))),
      el('div', { class: 'callout info' }, icon('info', 'sm'), el('span', {}, el('strong', {}, 'Defender virus definitions'), ' always install as soon as PCs find them, in every ring, even a paused one. They never need a restart.')));
  }

  function ringTimeline(s) {
    const now = new Date();
    const first = new Date(now.getFullYear(), now.getMonth(), 1);
    const release = new Date(first);
    release.setDate(1 + ((2 - first.getDay() + 7) % 7) + 7);       // the second Tuesday
    const offered = new Date(release);
    offered.setDate(release.getDate() + s.qualityDelayDays);
    const gate = ringsData.rings.find((x) => x.id === s.gateRingId);
    const d = (x) => x.toLocaleDateString([], { month: 'short', day: 'numeric' });
    const points = [[d(release), 'Microsoft releases it', ''],
      [d(offered), 'Approved for these PCs', [s.qualityDelayDays ? plural(s.qualityDelayDays, 'day') : 'Right away', gate ? `, once ${gate.name} has it on ${s.gatePercent}%` : ''].join('')]];
    if (s.qualityDeadlineDays) {
      const due = new Date(offered);
      due.setDate(offered.getDate() + s.qualityDeadlineDays);
      points.push([d(due), 'Deadline to install', `${plural(s.qualityDeadlineDays, 'day')} after approval`]);
    }
    return el('div', { class: 'timeline', id: 'ring-timeline' }, ...points.map(([when, what, note], i) => el('div', { class: `tl-point${i === points.length - 1 && i > 0 ? ' end' : ''}` },
      el('span', { class: 'tl-dot' }), el('strong', {}, when), el('span', {}, what), note ? el('span', { class: 'muted small' }, note) : null)));
  }

  function ringDriversPane() {
    const s = ringPage.draft.settings;
    const auto = s.drivers === 'auto' || s.firmware === 'auto';
    const gate = ringsData.rings.find((x) => x.id === s.gateRingId);
    const modes = (what) => [
      { key: 'auto', title: 'Automatic', text: `After the wait below${gate ? `, once ${gate.name} has ${what} working` : ''}` },
      { key: 'off', title: 'Only the ones I approve', text: 'They wait for you on Drivers and firmware' },
      { key: 'never', title: 'Off', text: 'Listed, but never installed or waiting for you' },
    ];
    return el('div', {},
      ringSec('cpu', 'Drivers', 'Graphics, network, chipset and others, from Windows Update and Dell\'s or HP\'s tool',
        ringRow('Install automatically', null, ringRadios('rd', modes('them'), s.drivers, (k) => { s.drivers = k; ringChanged(true); })),
        s.drivers === 'auto' && s.quality === 'approve' ? el('div', { class: 'callout warn' }, icon('triangle-alert', 'sm'), 'Monthly updates in this ring wait for you, but drivers install by themselves.') : null),
      ringSec('hard-drive', 'BIOS and firmware', 'A bad BIOS update is hard to undo, so approving each one is the safe choice',
        ringRow('Install automatically', null, ringRadios('rf', modes('it'), s.firmware, (k) => { s.firmware = k; ringChanged(true); }))),
      ringSec('clock', 'When', null,
        ringRow('Wait after release', 'Counted from when one of your PCs first saw it',
          el('div', { class: 'inline' }, ringNumber(s.driverDelayDays ?? s.qualityDelayDays, 0, 60, (n) => { s.driverDelayDays = n; }, !auto), 'days'))),
      el('div', { class: 'callout info' }, icon('info', 'sm'), 'BIOS and firmware install only on mains power, suspend BitLocker for one restart, and finish when the person restarts.'));
  }

  const APP_RULES = { now: 'Update right away', approve: 'Only versions I approve', wait: 'Wait' };
  const appRuleText = (x) => x.mode === 'wait' ? `Wait ${plural(x.days, 'day')}` : APP_RULES[x.mode];
  const ringAppName = (id) => (state.updates ?? []).find((u) => u.kind === 'app' && u.key === id)?.title ?? id;

  function ringExceptions(s) {
    const admin = isFullAdmin();
    const rules = s.appExceptions ?? [];
    return el('div', {},
      rules.length ? el('div', { class: 'table-wrap' }, el('table', { class: 'ring-apps' },
        el('thead', {}, el('tr', {}, el('th', {}, 'App'), el('th', {}, 'In this ring'), el('th', {}, el('span', { class: 'sr' }, 'Actions')))),
        el('tbody', {}, ...rules.map((x) => el('tr', {},
          el('td', {}, el('strong', { class: 'name' }, ringAppName(x.id)), ringAppName(x.id) === x.id ? null : el('span', { class: 'sub-line' }, x.id)),
          el('td', {}, appRuleText(x), x.note ? el('span', { class: 'sub-line' }, x.note) : null),
          el('td', { class: 'row-links' }, admin ? [el('button', { type: 'button', class: 'link-btn', onclick: () => editAppRule(s, x) }, 'Edit'), ' ',
            el('button', { type: 'button', class: 'link-btn', 'aria-label': `Remove the exception for ${ringAppName(x.id)}`, onclick: () => { s.appExceptions = rules.filter((r) => r !== x); ringChanged(true); } }, 'Remove')] : '')))))) : null,
      admin ? el('button', { type: 'button', class: 'link-btn', onclick: () => editAppRule(s) }, icon('plus', 'sm'), 'Add an exception') : rules.length ? null : el('span', { class: 'muted' }, 'None'));
  }

  async function editAppRule(s, rule) {
    const known = [...new Map((state.updates ?? []).filter((u) => u.kind === 'app').map((u) => [u.key, u.title]))];
    const id = el('input', { type: 'text', maxlength: 128, spellcheck: 'false', list: 'rule-apps', placeholder: 'Zoom.Zoom', value: rule?.id ?? '', readonly: rule ? '' : null });
    const mode = el('select', {}, ...Object.entries(APP_RULES).map(([k, label]) => el('option', { value: k, selected: (rule?.mode ?? 'now') === k ? '' : null }, k === 'wait' ? 'Wait a number of days' : label)));
    const days = el('input', { type: 'number', class: 'num', min: 0, max: 60, value: rule?.days || 7 });
    const daysRow = el('label', { class: 'field' }, el('span', {}, 'Days to wait'), days);
    const note = el('input', { type: 'text', maxlength: 120, placeholder: 'Why (optional)', value: rule?.note ?? '' });
    const show = () => { daysRow.hidden = mode.value !== 'wait'; };
    mode.addEventListener('change', show);
    show();
    const ok = await askWith(rule ? `Exception for ${ringAppName(rule.id)}` : 'Add an exception', el('div', { class: 'ask-form' },
      el('label', { class: 'field' }, el('span', {}, 'App (its ID)'), id), el('datalist', { id: 'rule-apps' }, ...known.map(([k, t]) => el('option', { value: k }, t))),
      el('label', { class: 'field' }, el('span', {}, 'In this ring'), mode), daysRow, el('label', { class: 'field' }, el('span', {}, 'Note'), note)), { ok: rule ? 'Change' : 'Add' });
    if (!ok) return;
    const key = id.value.trim();
    if (!/^[A-Za-z0-9][A-Za-z0-9.\-_+]{0,127}$/.test(key)) { toast('That isn\'t an app ID. They look like Zoom.Zoom, or cask.zoom on a Mac.', 'error'); return; }
    const made = { id: key, mode: mode.value, days: mode.value === 'wait' ? Math.min(60, Math.max(0, Number(days.value) || 0)) : 0, note: note.value.trim() || null };
    s.appExceptions = [...(s.appExceptions ?? []).filter((x) => x.id.toLowerCase() !== key.toLowerCase()), made].sort((a, b) => a.id.localeCompare(b.id));
    ringChanged(true);
  }

  /** What's happening with app updates in this ring now, by the saved settings. */
  function ringRecentApps() {
    const body = el('tbody', {}, el('tr', {}, el('td', { colspan: 3, class: 'muted' }, 'Loading…')));
    const status = (a) => {
      const of = `${a.updated} of ${a.total} updated`;
      switch (a.state) {
        case 'done': return ['ok', of];
        case 'failed': return ['bad', `${a.failed} failed`, `${of}. ${a.detail ?? ''}`];
        case 'open': return ['paused', `Open on ${plural(a.open, 'PC')}`, `${of}. The rest update once people close it.`];
        case 'installing': return ['', 'Installing', of];
        case 'after': return ['', `After ${a.detail}`, 'Waits until it works there'];
        case 'approve': return ['paused', 'Waits for you', null, '#updates'];
        case 'paused': return ['paused', 'Ring paused'];
        default: return ['', a.starts && new Date(a.starts) > new Date() ? `Starts ${monthDay(a.starts)}` : 'Starts at the next check-in', of];
      }
    };
    api(`update-rings/${ringPage.id}/apps`).then((rows) => body.replaceChildren(...(rows.length ? rows.map((a) => {
      const [cls, text, sub, href] = status(a);
      return el('tr', {}, el('td', {}, el('div', { class: 'inline' }, appIcon(a), el('strong', { class: 'name' }, a.name))),
        el('td', {}, [a.from, a.version].filter(Boolean).join(' → ') || '–'),
        el('td', {}, href ? el('a', { href }, text) : el('span', { class: `pill ${cls}` }, text), sub ? el('span', { class: 'sub-line' }, sub) : null));
    }) : [el('tr', {}, el('td', { colspan: 3, class: 'muted' }, 'No app updates in the last 30 days.'))]))).catch(() => body.replaceChildren(el('tr', {}, el('td', { colspan: 3 }, 'Couldn\'t load them.'))));
    return ringSec('history', 'Recent app updates in this ring', 'Last 30 days',
      el('div', { class: 'table-wrap' }, el('table', { class: 'ring-apps' }, el('thead', {}, el('tr', {}, el('th', {}, 'App'), el('th', {}, 'Version'), el('th', {}, 'Status in this ring'))), body)));
  }

  function ringAppsPane() {
    const s = ringPage.draft.settings;
    const list = el('textarea', { rows: '6', spellcheck: 'false', placeholder: 'Google.Chrome\nMozilla.Firefox\ncask.google-chrome', disabled: isFullAdmin() ? null : '' });
    list.value = (s.appAllowList ?? []).join('\n');
    list.addEventListener('input', () => { s.appAllowList = list.value.split(/[\s,]+/).map((x) => x.trim()).filter(Boolean); ringChanged(); });
    const waiting = [...new Set((state.updates ?? []).filter((u) => u.kind === 'app').map((u) => u.key))];
    return el('div', {},
      ringSec('app-window', 'App updates', 'New versions of installed apps, from winget on Windows PCs and from Homebrew\'s list on Macs',
        ringRow('Install automatically', null, ringRadios('ra', [
          { key: 'off', title: 'Only the ones I approve', text: 'They wait for you on Updates waiting' },
          { key: 'listed', title: 'Only the apps I list', text: 'Others wait for you' },
          { key: 'all', title: 'All apps', text: 'Every app there\'s a newer version of' },
        ], s.appsAuto, (k) => { s.appsAuto = k; ringChanged(true); })),
        s.appsAuto === 'listed' ? ringRow('Apps to keep up to date', 'App IDs, one per line. Mac apps start with cask.', list,
          waiting.length ? el('small', { class: 'muted' }, `Apps with updates waiting right now: ${waiting.slice(0, 12).join(', ')}`) : null) : null,
        s.appsAuto === 'off' ? null : ringRow('Wait after release', null,
          el('div', { class: 'inline' }, ringNumber(s.appDelayDays, 0, 60, (n) => { s.appDelayDays = n; }), el('span', {}, 'days after the new version appears'))),
        ringRow('If the app is open', 'Also for updates you approve yourself', ringRadios('rao', [
          { key: 'wait', title: 'Wait until it\'s closed, then update quietly', text: 'Checks about once an hour. After 7 days, people are asked to close it' },
          { key: 'ask', title: 'Ask the person to close it', text: 'A notice once a day. It updates by itself once it\'s closed' },
          { key: 'close', title: 'Close it and update', text: 'Unsaved work is lost. Only for apps people don\'t keep work open in' },
        ], s.ifAppOpen ?? 'wait', (k) => { s.ifAppOpen = k; ringChanged(true); })),
        ringRow('Exceptions', 'Apps this ring treats differently', ringExceptions(s))),
      ringRecentApps(),
      el('div', { class: 'callout info' }, icon('info', 'sm'), 'Apps set to Always latest on the Apps page keep updating as they do now.'));
  }

  /** "Security: automatic, others: you approve", for the review and the list of rings. */
  function ringLinuxText(s) {
    const one = (auto, days) => (auto ? days ? `after ${plural(days, 'day')}` : 'automatic' : 'you approve');
    return `Security fixes: ${one(s.linuxSecurityAuto, s.linuxSecurityDelayDays)}, other updates: ${one(s.linuxOtherAuto, s.linuxOtherDelayDays)}`;
  }

  function ringLinuxPane() {
    const s = ringPage.draft.settings;
    const gate = ringsData.rings.find((x) => x.id === s.gateRingId);
    const when = ringWindowText(s.window);
    return el('div', {},
      ringSec('shield-check', 'Security fixes', 'Packages the distribution marks as security updates',
        ringRow('Install', null, ringRadios('rls', [
          { key: 'auto', title: 'Automatically', text: 'They never wait for another ring' },
          { key: 'approve', title: 'Only the ones I approve', text: 'They wait for you on Updates waiting and on the computer\'s page' },
        ], s.linuxSecurityAuto ? 'auto' : 'approve', (k) => { s.linuxSecurityAuto = k === 'auto'; ringChanged(true); })),
        s.linuxSecurityAuto ? ringRow('Wait first', 'Counted from when one of your computers first saw the version',
          el('div', { class: 'inline' }, ringNumber(s.linuxSecurityDelayDays ?? 0, 0, 60, (n) => { s.linuxSecurityDelayDays = n; }), 'days')) : null),
      ringSec('package', 'Other updates', 'Everything else from apt, dnf, zypper or apk',
        ringRow('Install', null, ringRadios('rlo', [
          { key: 'auto', title: 'Automatically', text: `After the wait below${gate ? `, once ${gate.name} has them working` : ''}` },
          { key: 'approve', title: 'Only the ones I approve' },
        ], s.linuxOtherAuto ? 'auto' : 'approve', (k) => { s.linuxOtherAuto = k === 'auto'; ringChanged(true); })),
        s.linuxOtherAuto ? ringRow('Wait first', 'Gives you time to hear about problems',
          el('div', { class: 'inline' }, ringNumber(s.linuxOtherDelayDays ?? 7, 0, 60, (n) => { s.linuxOtherDelayDays = n; }), 'days')) : null),
      ringSec('rotate-ccw', 'Restarts', 'A new kernel or system library is only used after a restart',
        ringRow('When updates need a restart', null, ringRadios('rlr', [
          { key: 'tell', title: 'Only tell me', text: 'It shows under Restarts, and you pick the time' },
          { key: 'window', title: 'Restart it', text: when ? `In the maintenance window (${when}), with a 15-minute warning to anyone signed in` : 'Straight after the updates, with a 15-minute warning. This ring has no maintenance window' },
        ], s.linuxRestart ? 'window' : 'tell', (k) => { s.linuxRestart = k === 'window'; ringChanged(true); })),
        s.linuxRestart ? el('div', { class: 'callout warn' }, icon('triangle-alert', 'sm'), 'Restarting a Proxmox host restarts every VM and container on it. Put hosts in a ring that only tells you, unless that\'s fine.') : null),
      el('div', { class: 'callout info' }, icon('info', 'sm'), el('span', {}, 'Alpine and Proxmox\'s own packages don\'t say which updates are security fixes, so they follow Other updates. ',
        'An update that would remove another package is never installed by itself. Installs keep to the maintenance window on the Installs and restarts tab.')));
  }

  function ringMacText(s) {
    const one = (auto, days, how) => (auto ? `${how}${days ? ` after ${plural(days, 'day')}` : ''}` : 'you approve');
    return `Without a restart: ${one(s.macQuietAuto, s.macQuietDelayDays, 'automatic')}, with a restart: ${one(s.macSystemAuto, s.macSystemDelayDays, 'ask the person')}, macOS's own automatic updates: ${s.macAutomatic ? 'kept on' : 'left as they are'}`;
  }

  function ringMacPane() {
    const s = ringPage.draft.settings;
    const wait = (key, fallback) => ringRow('Wait first', 'Counted from when one of your Macs first saw it',
      el('div', { class: 'inline' }, ringNumber(s[key] ?? fallback, 0, 60, (n) => { s[key] = n; }), 'days'));
    return el('div', {},
      ringSec('shield-check', 'macOS\'s own automatic updates', 'Apple\'s switches in System Settings, General, Software Update',
        ringRow('On Macs in this ring', null, ringRadios('rma', [
          { key: 'on', title: 'Keep them on', text: 'macOS checks, downloads and installs its updates and security fixes, usually at night. Someone may still have to enter a password' },
          { key: 'leave', title: 'Leave them as they are', text: 'Each Mac keeps what\'s set on it' },
        ], s.macAutomatic ? 'on' : 'leave', (k) => { s.macAutomatic = k === 'on'; ringChanged(true); }))),
      ringSec('refresh-cw', 'Updates without a restart', 'Safari and other parts of macOS',
        ringRow('Install', null, ringRadios('rmq', [
          { key: 'auto', title: 'Automatically', text: 'Nobody at the Mac has to do anything' },
          { key: 'approve', title: 'Only the ones I approve', text: 'They wait for you on Updates waiting and on the Mac\'s page' },
        ], s.macQuietAuto ? 'auto' : 'approve', (k) => { s.macQuietAuto = k === 'auto'; ringChanged(true); })),
        s.macQuietAuto ? wait('macQuietDelayDays', 0) : null),
      ringSec('rotate-ccw', 'macOS updates with a restart', 'Such as 26.1 to 26.2',
        ringRow('Start them', null, ringRadios('rms', [
          { key: 'auto', title: 'Download it and ask the person at the Mac', text: 'A notice once a day with a button that opens Software Update, until it\'s installed' },
          { key: 'approve', title: 'Only the ones I approve', text: 'Approving one does the same: it downloads, and the person is asked' },
        ], s.macSystemAuto ? 'auto' : 'approve', (k) => { s.macSystemAuto = k === 'auto'; ringChanged(true); })),
        s.macSystemAuto ? wait('macSystemDelayDays', 7) : null),
      el('div', { class: 'callout info' }, icon('info', 'sm'), el('span', {}, 'On Macs with Apple silicon, Apple only lets someone who uses the Mac start these, with their password. ',
        'A new macOS, like 26 to 27, never starts by itself: approve it when you want it. Mac apps follow the Apps tab.')));
  }

  function ringInstallsPane() {
    const s = ringPage.draft.settings;
    const ro = !isFullAdmin();
    const w = s.window;
    const on = el('input', { type: 'checkbox', checked: w ? '' : null, disabled: ro ? '' : null, onchange: (e) => {
      s.window = e.target.checked ? { days: [1, 2, 3, 4, 5], startHour: 22, endHour: 5 } : null;
      ringChanged(true);
    } });
    const hours = (value, set) => ringSelect(Array.from({ length: 24 }, (_, h) => [h, hourName(h)]), value, (v) => { set(Number(v)); ringChanged(); });
    return el('div', {},
      ringSec('clock', 'Maintenance window', 'When approved updates install',
        ringRow('Install during set hours', 'Outside them, approved updates wait (until the deadline)',
          el('label', { class: 'check' }, on, ' Only install updates and restart PCs during set hours'),
          w ? el('div', { class: 'window-pick' },
            el('div', { class: 'days' }, ...dayNames.map((name, i) => el('label', {}, el('input', { type: 'checkbox', checked: w.days.includes(i) ? '' : null, disabled: ro ? '' : null,
              onchange: (e) => { w.days = e.target.checked ? [...w.days, i].sort() : w.days.filter((x) => x !== i); ringChanged(); } }), name))),
            el('div', { class: 'hours' }, el('label', {}, 'From ', hours(w.startHour, (h) => { w.startHour = h; })), el('label', {}, 'To ', hours(w.endHour, (h) => { w.endHour = h; }))),
            el('small', { class: 'hint' }, 'In the server\'s time zone. Messages, scans and restart reminders still happen any time.')) : null)),
      ringRestartsSec(s, ro));
  }

  /** Restart rules for the ring, and what people on its PCs see. */
  function ringRestartsSec(s, ro) {
    const r = s.restarts ?? (s.restarts = { whenNobodySignedIn: true, forceAtDeadline: false, reminderHours: 4 });
    const box = (key, label) => el('label', { class: 'check' }, el('input', { type: 'checkbox', checked: r[key] ? '' : null, disabled: ro ? '' : null,
      onchange: (e) => { r[key] = e.target.checked; ringChanged(true); } }), label);
    const deadlines = [['', 'Same as Agent settings'], ...[4, 8, 24, 48, 72, 120, 168].map((h) => [h, h < 24 ? plural(h, 'hour') : plural(h / 24, 'day')])];
    if (s.restartDeadlineHours && !deadlines.some(([v]) => v === s.restartDeadlineHours)) deadlines.push([s.restartDeadlineHours, plural(s.restartDeadlineHours, 'hour')]);
    const reminders = [1, 2, 3, 4, 6, 8, 12].map((h) => [h, h === 1 ? 'Every hour' : `Every ${h} hours`]);
    return el('div', {},
      ringSec('rotate-ccw', 'Restarts', 'People choose when, up to the deadline',
        ringRow('Restart deadline', 'How long people have to restart after updates install',
          ringSelect(deadlines, s.restartDeadlineHours, (v) => { s.restartDeadlineHours = v ? Number(v) : null; ringChanged(true); }),
          el('small', { class: 'muted' }, 'People pick a time in the DeviceHaven app: now, after work, tonight, tomorrow morning, or a time of their own before the deadline.')),
        ringRow('When nobody is signed in', 'Finish updates on PCs nobody is using',
          box('whenNobodySignedIn', ' Restart PCs nobody is signed in to'),
          el('small', { class: 'muted' }, s.window ? 'Only during the maintenance window above.' : 'Any time, as no maintenance window is set.')),
        ringRow('Reminders', 'On the last day before the deadline',
          ringSelect(reminders, r.reminderHours, (v) => { r.reminderHours = Number(v); ringChanged(true); }),
          el('small', { class: 'muted' }, 'One notice when updates install, these reminders on the last day, then every hour once it\'s overdue. Reminders can be turned off for everyone in Agent settings.')),
        ringRow('At the deadline', 'What happens if someone still hasn\'t restarted',
          box('forceAtDeadline', ` Restart anyway after a ${15}-minute warning`),
          r.forceAtDeadline
            ? el('div', { class: 'callout warn' }, icon('triangle-alert', 'sm'), el('span', {}, 'Someone in the middle of their work gets 15 minutes to save it. Use this for PCs that must stay patched, like shared or front-desk PCs.'))
            : el('small', { class: 'muted' }, 'Off: the PC shows as overdue and keeps reminding. It never restarts while someone is signed in.'))),
      el('div', { class: 'callout info' }, icon('info', 'sm'), el('span', {}, el('strong', {}, 'Windows doesn\'t restart PCs by itself. '),
        'On PCs where DeviceHaven controls Windows Update, Windows\' own automatic restarts are turned off, so restarts only happen the way this ring says.')),
      ringSec('monitor', 'What people see', null, ringPreview(s, r)));
  }

  /** A short, plain run-through of a restart on this ring's PCs. */
  function ringPreview(s, r) {
    const hours = s.restartDeadlineHours;
    const by = hours ? (hours < 24 ? plural(hours, 'hour') : plural(hours / 24, 'day')) : 'the Agent settings deadline';
    const steps = [
      ['bell', 'Updates installed', `A notice says a restart is needed within ${by}, with a button to pick a time.`],
      ['calendar-clock', 'They pick a time', 'Restart now, after work, tonight, tomorrow morning, or a time of their own. The PC restarts then, after a 2-minute warning.'],
      ['clock', 'Last day', `A reminder ${r.reminderHours === 1 ? 'every hour' : `every ${r.reminderHours} hours`} if they haven't restarted or picked a time.`],
      r.forceAtDeadline
        ? ['triangle-alert', 'Deadline', `A 15-minute warning, then the PC restarts${s.window ? ' (in the maintenance window)' : ''}.`]
        : ['triangle-alert', 'Deadline passes', 'The PC shows as overdue here and they get a reminder every hour. It still waits for them.'],
    ];
    if (r.whenNobodySignedIn) steps.splice(1, 0, ['log-out', 'Nobody signed in', `The PC restarts by itself${s.window ? ' in the maintenance window' : ''}, so most PCs are done before anyone notices.`]);
    return el('ol', { class: 'restart-preview' }, ...steps.map(([ico, title, text]) => el('li', {}, icon(ico, 'sm'), el('div', {}, el('strong', {}, title), el('span', { class: 'muted small' }, text)))));
  }

  function ringAssignedPane() {
    const d = ringPage.draft;
    const s = d.settings;
    const r = ringPage.saved;
    const admin = isFullAdmin();
    const rows = [];
    if (r.isDefault) rows.push(el('tr', {}, el('td', {}, el('span', { class: 'who-in' }, icon('layers'), el('strong', {}, 'Every PC'))),
      el('td', {}, el('span', { class: 'pill info' }, 'Included')), el('td', {}, ''), el('td', { class: 'muted small' }, 'PCs no other ring covers land here, including new PCs'), el('td', {})));
    for (const t of d.assigned) {
      rows.push(el('tr', {},
        el('td', {}, el('span', { class: 'who-in' }, icon(ASSIGN_KIND_ICON[t.kind] ?? 'monitor'), el('strong', {}, t.name ?? t.target),
          t.path && t.path !== t.name ? el('span', { class: 'muted small' }, ` ${t.path}`) : null)),
        el('td', {}, admin ? ringSelect([['in', 'Included'], ['out', 'Excluded']], t.excluded ? 'out' : 'in', (v) => { t.excluded = v === 'out'; ringChanged(true); })
          : el('span', { class: `pill ${t.excluded ? 'failed' : 'info'}` }, t.excluded ? 'Excluded' : 'Included')),
        el('td', {}, t.pcs == null ? el('span', { class: 'muted small' }, 'New') : t.kind === 'device' ? '1' : t.pcs),
        el('td', { class: 'muted small' }, t.excluded ? 'These PCs go to the next ring that covers them' : ''),
        el('td', { class: 'x' }, admin ? el('button', { type: 'button', class: 'btn icon', title: `Remove ${t.name}`, 'aria-label': `Remove ${t.name}`,
          onclick: () => { d.assigned = d.assigned.filter((x) => x !== t); ringChanged(true); } }, icon('x')) : null)));
    }
    const addRow = admin ? el('div', { class: 'assign-add ring-add' }, el('button', { type: 'button', class: 'link-btn add-link', onclick: async (e) => {
      await loadAssignTargets();
      e.target.closest('.assign-add').replaceWith(ringAddPicker());
    } }, icon('plus'), 'Add group, smart group or PC')) : null;

    const above = ringsData.rings.filter((x) => x.order < r.order);
    const gateOptions = [['', 'No: start right away'], ...above.map((x) => [x.id, `${x.order} · ${x.name}`])];
    const gate = ringsData.rings.find((x) => x.id === s.gateRingId);
    const pct = [[50, '50%'], [80, '80%'], [90, '90%'], [100, '100%']];
    if (!pct.some(([v]) => v === s.gatePercent)) pct.push([s.gatePercent, `${s.gatePercent}%`]);
    return el('div', {},
      ringSec('users', 'Assigned to', 'Groups (with the groups inside them), smart groups or single PCs',
        rows.length ? el('div', { class: 'table-wrap' }, el('table', { class: 'dense ring-assigned' },
          el('thead', {}, el('tr', {}, el('th', {}, 'Group, smart group or PC'), el('th', {}, ''), el('th', {}, 'PCs'), el('th', {}, 'Note'), el('th', {}))),
          el('tbody', {}, ...rows))) : el('p', { class: 'empty' }, 'Not assigned to anyone yet, so no PC is in this ring.'),
        addRow),
      el('div', { class: 'callout info' }, icon('info', 'sm'), el('span', {}, el('strong', {}, 'Each PC is in one ring.'),
        ' If two rings include it, the closer assignment wins (a PC beats its smart groups and group, a group beats the groups above it); if they\'re equally close, the ring higher in the list wins. Excluded always wins. A PC\'s Updates tab shows its ring and why.')),
      ringSec('layers', 'When this ring starts', null,
        ringRow('Wait for a ring above', 'A bad update stops before it reaches everyone',
          above.length ? el('div', { class: 'inline wrap' },
            ringSelect(gateOptions, s.gateRingId, (v) => { s.gateRingId = v ? Number(v) : null; ringChanged(true); }),
            gate ? [el('span', {}, 'has it installed on at least'), ringSelect(pct, s.gatePercent, (v) => { s.gatePercent = Number(v); ringChanged(true); }), el('span', {}, 'of its PCs that tried it')] : null)
            : el('p', { class: 'small muted' }, 'This is the first ring, so it starts right away. Move it down to have it wait for another ring.'),
          gate ? el('small', { class: 'muted' }, `Only for updates this ring approves by itself. Until ${gate.name} gets there, those updates wait here; you can still approve them by hand.`) : null),
        ringRow('In order', null, ringChain(r))));
  }

  function ringAddPicker() {
    const t = assignTargets;
    const d = ringPage.draft;
    const used = new Set(d.assigned.map((x) => `${x.kind}:${x.target}`));
    const opt = (value, label) => el('option', { value, disabled: used.has(value) ? '' : null }, label + (used.has(value) ? ' (already listed)' : ''));
    const pick = el('select', { 'aria-label': 'Who to add' },
      el('option', { value: '' }, 'Pick a group, smart group or PC…'),
      t.groups.length ? el('optgroup', { label: 'Groups (with the groups inside them)' }, ...groupsInOrder(t.groups).map(({ g, depth }) => opt(`group:${g.id}`, `${'\u00a0\u00a0\u00a0'.repeat(depth)}${g.name}`))) : null,
      t.smart.length ? el('optgroup', { label: 'Smart groups' }, ...t.smart.map((g) => opt(`smart:${g.id}`, g.name))) : null,
      t.devices.length ? el('optgroup', { label: 'PCs' }, ...[...t.devices].filter((x) => !x.revoked).sort((x, y) => x.hostname.localeCompare(y.hostname)).map((x) => opt(`device:${x.id}`, x.hostname))) : null);
    const add = (excluded) => {
      if (!pick.value) { pick.focus(); return; }
      const [kind, target] = pick.value.split(':');
      d.assigned.push({ kind, target, excluded, name: pick.selectedOptions[0].textContent.trim(), pcs: null });
      ringChanged(true);
    };
    setTimeout(() => pick.focus(), 0);
    return el('div', { class: 'assign-add ring-add picking' }, pick,
      el('button', { type: 'button', class: 'btn small', onclick: () => add(false) }, 'Include'),
      el('button', { type: 'button', class: 'btn small', onclick: () => add(true) }, 'Exclude'),
      el('button', { type: 'button', class: 'btn small subtle', onclick: () => ringChanged(true) }, 'Cancel'));
  }

  function ringChain(current) {
    const rings = ringsData.rings;
    return el('div', { class: 'ring-chain' }, ...rings.flatMap((x, i) => {
      const s = x.id === current.id ? ringPage.draft.settings : x.settings;
      const gate = rings.find((y) => y.id === s.gateRingId);
      const card = el('a', { href: `#ring/${x.id}`, class: `ring-card${x.id === current.id ? ' here' : ''}` },
        el('span', { class: 'ring-card-head' }, el('span', { class: 'ring-num' }, x.order), el('strong', {}, x.id === current.id ? ringPage.draft.name : x.name)),
        el('span', { class: 'muted small' }, plural(x.pcs, 'PC')),
        el('span', { class: 'small' }, s.paused ? 'Paused' : s.quality === 'approve' ? 'You approve' : gate ? `After ${gate.name} reaches ${s.gatePercent}%` : 'Starts right away'));
      return i ? [el('span', { class: 'ring-arrow', 'aria-hidden': 'true' }, '›'), card] : [card];
    }));
  }

  function ringHistoryPane() {
    const h = ringPage.history ?? [];
    return el('div', { class: 'card' }, h.length
      ? simpleTable(['When', 'Who', 'What', 'Details'], h.map((x) => el('tr', {},
        el('td', { class: 'small', title: new Date(x.at).toLocaleString() }, new Date(x.at).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' })),
        el('td', {}, x.actor), el('td', {}, RING_ACTIONS[x.action] ?? x.action), el('td', { class: 'small' }, x.detail ?? ''))))
      : el('p', { class: 'empty' }, 'No changes yet.'));
  }

  /** The changes, in words, for the review before saving. */
  function ringChanges() {
    const a = ringClone(ringPage.saved);
    const b = ringPage.draft;
    const out = [];
    const sa = a.settings;
    const sb = b.settings;
    const ringName = (id) => ringsData.rings.find((x) => x.id === id)?.name ?? 'a ring that\'s gone';
    if (a.name !== b.name) out.push(`Name: ${a.name} → ${b.name}`);
    if (sa.quality !== sb.quality) out.push(`Install automatically: ${RING_QUALITY.find((q) => q.key === sb.quality).title}`);
    if (sa.qualityDelayDays !== sb.qualityDelayDays) out.push(`Wait after release: ${plural(sa.qualityDelayDays, 'day')} → ${plural(sb.qualityDelayDays, 'day')}`);
    if (sa.qualityDeadlineDays !== sb.qualityDeadlineDays) out.push(`Deadline: ${sb.qualityDeadlineDays ? plural(sb.qualityDeadlineDays, 'day') : 'none'}`);
    if ((sa.windowsVersion ?? null) !== (sb.windowsVersion ?? null)) out.push(sb.windowsVersion ? `Windows version: PCs move to Windows 11 ${sb.windowsVersion} and stay there` : 'Windows version: PCs stay on the one they have');
    if (sa.drivers !== sb.drivers) out.push(`Drivers: ${DRIVER_MODES[sb.drivers].toLowerCase()}`);
    if (sa.firmware !== sb.firmware) out.push(`BIOS and firmware: ${DRIVER_MODES[sb.firmware].toLowerCase()}`);
    if ((sa.driverDelayDays ?? sa.qualityDelayDays) !== (sb.driverDelayDays ?? sb.qualityDelayDays)) out.push(`Drivers and firmware wait: ${plural(sb.driverDelayDays ?? sb.qualityDelayDays, 'day')}`);
    if (sa.appsAuto !== sb.appsAuto || sa.appDelayDays !== sb.appDelayDays || JSON.stringify(sa.appAllowList ?? []) !== JSON.stringify(sb.appAllowList ?? [])) out.push(`App updates: ${ringAppsText(sb).toLowerCase()}`);
    if ((sa.ifAppOpen ?? 'wait') !== (sb.ifAppOpen ?? 'wait')) out.push(`If an app is open: ${{ wait: 'wait until it\'s closed', ask: 'ask the person to close it', close: 'close it and update' }[sb.ifAppOpen]}`);
    if (JSON.stringify(sa.appExceptions ?? []) !== JSON.stringify(sb.appExceptions ?? [])) out.push(`App exceptions: ${(sb.appExceptions ?? []).map((x) => `${ringAppName(x.id)} (${appRuleText(x).toLowerCase()})`).join(', ') || 'none'}`);
    if (ringLinuxText(sa) !== ringLinuxText(sb)) out.push(`Linux. ${ringLinuxText(sb)}`);
    if (ringMacText(sa) !== ringMacText(sb)) out.push(`macOS. ${ringMacText(sb)}`);
    if (!!sa.linuxRestart !== !!sb.linuxRestart) out.push(sb.linuxRestart ? 'Linux computers restart when updates need it' : 'Linux computers aren\'t restarted: you\'re told instead');
    if (ringWindowText(sa.window) !== ringWindowText(sb.window)) out.push(`Maintenance window: ${ringWindowText(sb.window) ?? 'any time'}`);
    if (sa.restartDeadlineHours !== sb.restartDeadlineHours) out.push(`Restart deadline: ${sb.restartDeadlineHours ? plural(sb.restartDeadlineHours, 'hour') : 'same as Agent settings'}`);
    const ra = sa.restarts ?? {}, rb = sb.restarts ?? {};
    if (ra.whenNobodySignedIn !== rb.whenNobodySignedIn) out.push(rb.whenNobodySignedIn ? 'Restart PCs nobody is signed in to' : 'Don\'t restart PCs nobody is signed in to');
    if (ra.reminderHours !== rb.reminderHours) out.push(`Restart reminders: every ${plural(rb.reminderHours, 'hour')} on the last day`);
    if (ra.forceAtDeadline !== rb.forceAtDeadline) out.push(rb.forceAtDeadline ? 'At the deadline: restart anyway after a 15-minute warning' : 'At the deadline: keep waiting for people');
    if (sa.gateRingId !== sb.gateRingId || (sb.gateRingId && sa.gatePercent !== sb.gatePercent))
      out.push(sb.gateRingId ? `Starts once ${ringName(sb.gateRingId)} has it on ${sb.gatePercent}% of its PCs` : 'Starts right away');
    const key = (t) => `${t.kind}:${t.target}`;
    for (const t of b.assigned) {
      const was = a.assigned.find((x) => key(x) === key(t));
      if (!was) out.push(`${t.excluded ? 'Exclude' : 'Include'} ${t.name}`);
      else if (was.excluded !== t.excluded) out.push(`${t.name}: ${t.excluded ? 'excluded' : 'included'}`);
    }
    for (const t of a.assigned) if (!b.assigned.some((x) => key(x) === key(t))) out.push(`Remove ${t.name}`);
    return out;
  }

  async function reviewRing() {
    const d = ringPage.draft;
    if (d.settings.window && d.settings.window.days.length === 0) { toast('Pick at least one day for the maintenance window.', 'error'); return; }
    const changes = ringChanges();
    const done = ask(`Save ${d.name}?`, '', { ok: 'Save' });
    $('cf-text').replaceWith(el('div', { id: 'cf-text' }, el('ul', { class: 'change-list' }, ...changes.map((c) => el('li', {}, c))),
      el('p', { class: 'muted small' }, 'PCs pick up the changes at their next check-in. Updates already approved stay approved.')));
    const ok = await done;
    $('cf-text').replaceWith(el('p', { id: 'cf-text' }));
    if (!ok) return;
    await api(`update-rings/${ringPage.id}`, { method: 'PUT', body: JSON.stringify({
      name: d.name, description: ringPage.saved.description, settings: d.settings,
      assigned: d.assigned.map((t) => ({ kind: t.kind, target: t.target, excluded: t.excluded })),
    }) });
    toast(`Saved ${d.name}.`, 'ok');
    loadRingPage(ringPage.id);
  }

  // ---------- Groups ----------

  const dayNames = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'];
  const hourName = (h) => (h % 24 === 0 ? 'Midnight' : h === 12 ? 'Noon' : h < 12 ? `${h} am` : `${h - 12} pm`);

  async function loadGroups() {
    [state.groups, state.configurations, ringsData] = await Promise.all([api('groups'), api('configurations').catch(() => state.configurations ?? []),
      api('update-rings').catch(() => ringsData)]);
    loadSmartGroups();
    const admin = isFullAdmin();
    $('groups').replaceChildren(...state.groups.map((g) => {
      const policies = (g.policy.settings?.length ?? 0) + (g.policy.registry?.length ?? 0);
      const extras = [g.policy.adminPassword?.enabled ? 'Admin password' : null, g.policy.remoteUnattended ? 'Unattended remote' : null,
        g.policy.blockedApps?.length ? `${g.policy.blockedApps.length} blocked` : null,
        g.policy.browser ? 'Browsers' : null,
        g.policy.adminRights?.enabled ? 'Admins locked' : null,
        g.policy.printers?.length ? plural(g.policy.printers.length, 'printer') : null, g.policy.wifi?.length ? 'Wi-Fi' : null,
        g.policy.certificates?.length ? plural(g.policy.certificates.length, 'certificate') : null].filter(Boolean);
      return clickableRow(el('tr', {},
        el('td', {}, el('span', { class: 'name' }, g.name), g.isDefault ? el('span', { class: 'sub-line' }, 'New PCs join this group') : null),
        el('td', {}, g.deviceCount),
        el('td', {}, (() => {
          const m = ringsData?.groups.find((x) => x.id === g.id);
          return m?.ringId ? el('a', { href: `#ring/${m.ringId}` }, m.ring) : el('span', { class: 'muted' }, 'None: you approve');
        })()),
        el('td', {}, (() => {
          const n = (state.configurations ?? []).filter((c) => !c.paused && c.targets.some((t) => t.kind === 'group' && String(t.id) === String(g.id) && !t.exclude)).length;
          return n ? el('span', { class: 'pill ok' }, plural(n, 'configuration')) : el('span', { class: 'muted' }, 'None');
        })()),
        el('td', { class: 'actions-cell' }, moreMenu([
          { label: admin ? 'Edit' : 'View', icon: admin ? 'pencil' : 'eye', onclick: () => editGroup(g) },
          { label: 'Show its PCs', icon: 'monitor', onclick: () => { $('dv-group').value = g.id; location.hash = 'devices'; } },
          admin && !g.isDefault ? '-' : null,
          admin && !g.isDefault ? { label: 'Delete group', icon: 'trash-2', danger: true, onclick: () => deleteGroup(g) } : null,
        ], `Actions for ${g.name}`))), () => editGroup(g));
    }));
  }

  async function deleteGroup(g) {
    if (!await ask(`Delete the ${g.name} group?`, g.deviceCount ? `Its ${plural(g.deviceCount, 'PC')} move to Everyone, and it leaves any update ring it was assigned to.` : '', { ok: 'Delete group', danger: true })) return;
    await api(`groups/${g.id}`, { method: 'DELETE' });
    if (inDrawer($('group-form'))) closeDrawer();
    toast(`Deleted ${g.name}.`, 'ok');
    loadGroups();
    loadDevices();
  }


  // ---------- Smart groups ----------
  // PCs chosen by rules. The server works out who's in each; the console edits the rules and shows a live preview.

  let smartFields = null;
  async function loadSmartFields() {
    smartFields ??= await api('smart-groups/fields').catch(() => []);
    return smartFields;
  }
  const smartOpNames = {
    is: 'is', 'is-not': 'is not', contains: 'contains', 'not-contains': "doesn't contain", 'starts-with': 'starts with',
    below: 'is below', 'at-least': 'is at least', above: 'is above', has: 'has', 'has-not': "doesn't have",
    'in-range': 'is in range', installed: 'is installed', 'not-installed': "isn't installed",
  };
  const smartHints = {
    build: 'e.g. 26200 or 26100.4946', agent: 'e.g. 0.13.0', ip: 'e.g. 10.0.20.0/24', app: 'Part of the name, e.g. Zoom',
    memory: 'GB', disk: '%', exploited: 'e.g. 0', 'offline-days': 'Days', tag: 'Tag name',
  };
  function smartRuleText(r) {
    const f = (smartFields ?? []).find((x) => x.key === r.field);
    const label = f?.label ?? r.field;
    if (f?.kind === 'bool') return `${label}: ${r.value}`;
    if (r.field === 'app') return `${r.value} ${smartOpNames[r.op]}`;
    if (r.field === 'tag') return `${r.op === 'has' ? 'Tagged' : 'Not tagged'} ${r.value}`;
    return `${label} ${smartOpNames[r.op] ?? r.op} ${r.value}`;
  }
  function smartRulesText(g) {
    const parts = g.rules.map(smartRuleText);
    return parts.length <= 1 ? parts.join('') : parts.join(g.match === 'any' ? ' or ' : ' and ');
  }

  async function loadSmartGroups() {
    await loadSmartFields();
    state.smartGroups = await api('smart-groups').catch(() => []);
    const admin = isFullAdmin();
    $('no-smart-groups').hidden = state.smartGroups.length > 0;
    $('smart-groups').replaceChildren(...state.smartGroups.map((g) => clickableRow(el('tr', {},
      el('td', {}, el('span', { class: 'name' }, g.name)),
      el('td', { class: 'wrap-cell' }, el('span', { class: 'small' }, smartRulesText(g))),
      el('td', {}, el('a', { href: '#', onclick: (e) => { e.preventDefault(); e.stopPropagation(); showSmartMembers(g); } }, String(g.devices))),
      el('td', {}, g.configurations.length ? el('span', { class: 'pill ok', title: g.configurations.join(', ') }, plural(g.configurations.length, 'configuration')) : el('span', { class: 'muted' }, 'None')),
      el('td', { class: 'actions-cell' }, moreMenu([
        { label: admin ? 'Edit' : 'View rules', icon: admin ? 'pencil' : 'eye', onclick: () => editSmartGroup(g) },
        { label: 'Show its PCs', icon: 'monitor', onclick: () => showSmartMembers(g) },
        admin ? { label: 'Deploy a configuration to it', icon: 'sliders', onclick: () => { location.hash = 'configurations'; setTimeout(() => openConfig(null, null, { smart: g.id }), 300); } } : null,
        admin ? '-' : null,
        admin ? { label: 'Delete smart group', icon: 'trash-2', danger: true, onclick: () => deleteSmartGroup(g) } : null,
      ], `Actions for ${g.name}`))), () => editSmartGroup(g))));
  }

  let editingSmart = null;
  function smartRuleRow(rule) {
    const fields = smartFields ?? [];
    const fieldSel = el('select', { class: 'sg-field', 'aria-label': 'What to check' }, ...fields.map((f) => el('option', { value: f.key }, f.label)));
    const opSel = el('select', { class: 'sg-op', 'aria-label': 'How to compare' });
    const valueWrap = el('span', { class: 'sg-value-wrap' });
    const remove = el('button', { type: 'button', class: 'btn icon ghost', 'aria-label': 'Remove this rule', onclick: () => { row.remove(); smartPreviewSoon(); } }, icon('x'));
    const row = el('div', { class: 'rule-row' }, fieldSel, opSel, valueWrap, remove);
    function sync(keepValue) {
      const f = fields.find((x) => x.key === fieldSel.value) ?? fields[0];
      const prevOp = opSel.value;
      opSel.replaceChildren(...f.ops.map((o) => el('option', { value: o }, smartOpNames[o] ?? o)));
      if (f.ops.includes(prevOp)) opSel.value = prevOp;
      const old = valueWrap.querySelector('.sg-value')?.value;
      const input = f.kind === 'bool'
        ? el('select', { class: 'sg-value', 'aria-label': 'Value' }, el('option', { value: 'yes' }, 'Yes'), el('option', { value: 'no' }, 'No'))
        : el('input', { class: 'sg-value', 'aria-label': 'Value', required: '', maxlength: '200',
          type: f.kind === 'number' ? 'number' : 'text', step: f.kind === 'number' ? 'any' : null, placeholder: smartHints[f.key] ?? '' });
      if (keepValue && old != null) input.value = old;
      valueWrap.replaceChildren(input);
    }
    fieldSel.addEventListener('change', () => { sync(false); smartPreviewSoon(); });
    opSel.addEventListener('change', smartPreviewSoon);
    valueWrap.addEventListener('input', smartPreviewSoon);
    valueWrap.addEventListener('change', smartPreviewSoon);
    if (rule) fieldSel.value = rule.field;
    sync(false);
    if (rule) { opSel.value = rule.op; valueWrap.querySelector('.sg-value').value = rule.value ?? ''; }
    return row;
  }
  function smartRulesFromForm() {
    return [...$('sg-rules').querySelectorAll('.rule-row')].map((r) => ({
      field: r.querySelector('.sg-field').value, op: r.querySelector('.sg-op').value, value: r.querySelector('.sg-value').value.trim(),
    }));
  }

  let smartPreviewTimer = null;
  function smartPreviewSoon() {
    clearTimeout(smartPreviewTimer);
    smartPreviewTimer = setTimeout(smartPreview, 350);
  }
  async function smartPreview() {
    const box = $('sg-preview');
    const rules = smartRulesFromForm();
    if (!rules.length) { box.className = 'callout'; box.textContent = 'Add at least one rule.'; return; }
    if (rules.some((r) => !r.value)) { box.className = 'callout'; box.textContent = 'Fill in every rule to see which PCs match.'; return; }
    // Quiet request: a half-typed rule isn't worth an error toast.
    const res = await fetch('/api/admin/smart-groups/preview', {
      method: 'POST', headers: { 'Content-Type': 'application/json', 'X-DeviceHaven': '1' },
      body: JSON.stringify({ match: $('sg-match').value, rules }),
    }).catch(() => null);
    if (!res) return;
    const body = await res.json().catch(() => ({}));
    if (!res.ok) { box.className = 'callout warn'; box.textContent = body.message ?? 'These rules need fixing.'; return; }
    box.className = body.count ? 'callout ok' : 'callout';
    const names = body.devices.slice(0, 6).map((d) => d.hostname);
    box.textContent = body.count
      ? `${plural(body.count, 'PC')} match right now: ${names.join(', ')}${body.count > names.length ? ` and ${body.count - names.length} more` : ''}.`
      : 'No PCs match right now. PCs join as soon as they do.';
  }

  async function editSmartGroup(g) {
    await loadSmartFields();
    editingSmart = g;
    $('sg-name').value = g?.name ?? '';
    $('sg-match').value = g?.match ?? 'all';
    $('sg-rules').replaceChildren(...(g?.rules ?? [{ field: 'model', op: 'contains', value: '' }]).map(smartRuleRow));
    const readOnly = !isFullAdmin();
    $('smart-form').querySelectorAll('input, select, button').forEach((x) => { x.disabled = readOnly && x.id !== 'sg-close'; });
    $('sg-save').hidden = readOnly;
    $('sg-add-rule').hidden = readOnly;
    openDrawer($('smart-form'), g ? g.name : 'New smart group', { wide: true });
    smartPreview();
  }
  $('smart-add').addEventListener('click', () => editSmartGroup(null));
  $('sg-add-rule').addEventListener('click', () => {
    if ($('sg-rules').children.length >= 20) { showNotice('A smart group can have up to 20 rules.'); return; }
    const row = smartRuleRow(null);
    $('sg-rules').append(row);
    row.querySelector('select').focus();
  });
  $('sg-match').addEventListener('change', smartPreviewSoon);
  $('sg-close').addEventListener('click', () => closeDrawer());
  $('smart-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const body = { name: $('sg-name').value.trim(), match: $('sg-match').value, rules: smartRulesFromForm() };
    await api(editingSmart ? `smart-groups/${editingSmart.id}` : 'smart-groups', { method: editingSmart ? 'PUT' : 'POST', body: JSON.stringify(body) });
    toast(`Saved ${body.name}.`, 'ok');
    closeDrawer();
    loadSmartGroups();
  });

  async function showSmartMembers(g) {
    const list = await api(`smart-groups/${g.id}/devices`);
    $('sm-empty').hidden = list.length > 0;
    $('sm-rows').replaceChildren(...list.map((d) => el('tr', {},
      el('td', {}, el('a', { class: 'name', href: `#device/${d.id}` }, d.hostname)),
      el('td', {}, d.group), el('td', {}, d.osName ?? ''),
      el('td', { class: 'nowrap' }, d.lastSeen ? ago(d.lastSeen) : 'Never'))));
    openDrawer($('smart-members'), `${g.name}: ${plural(list.length, 'PC')}`, { wide: true });
  }

  async function deleteSmartGroup(g) {
    if (g.configurations.length) {
      showNotice(`${g.name} is used by ${g.configurations.join(', ')}. Take it out of ${g.configurations.length === 1 ? 'that configuration' : 'those configurations'} first.`);
      return;
    }
    if (!await ask(`Delete the ${g.name} smart group?`, 'PCs aren\'t changed; only the rules are deleted.', { ok: 'Delete smart group', danger: true })) return;
    await api(`smart-groups/${g.id}`, { method: 'DELETE' });
    if (inDrawer($('smart-form'))) closeDrawer();
    toast(`Deleted ${g.name}.`, 'ok');
    loadSmartGroups();
  }

  let editing = null;
  function syncGroupForm() {
    $('gf-laps-wrap').hidden = !$('gf-laps').checked;
    syncManagedUpdates();
  }
  for (const id of ['gf-laps', 'gf-managed']) $(id).addEventListener('change', syncGroupForm);

  // "Only DeviceHaven installs Windows updates": the Windows Update settings that would hand control back are
  // overruled, and PCs on Windows Home (which ignores update policies) are named.
  const handsBackToWindows = ['wu-auto-mode', 'wu-install-time'];
  function syncManagedUpdates() {
    const on = $('gf-managed').checked;
    for (const id of handsBackToWindows) {
      const item = $('gf-settings').querySelector(`input[type=checkbox][value="${id}"]`)?.closest('.policy-item');
      if (!item) continue;
      item.classList.toggle('overruled', on);
      item.title = on ? 'Overruled: only DeviceHaven installs Windows updates for this group.' : '';
    }
    const scope = configType ? configScope() : editing ? state.devices.filter((d) => d.groupId === editing.id && !d.revoked) : [];
    const home = on ? scope.filter((d) => /\bHome\b/i.test(d.osName ?? '')) : [];
    $('gf-managed-home').hidden = home.length === 0;
    $('gf-managed-home').textContent = home.length
      ? `${home.length === 1 ? `${home[0].hostname} runs` : `${home.length} PCs here run`} Windows Home${home.length > 1 ? ` (${home.slice(0, 5).map((d) => d.hostname).join(', ')}${home.length > 5 ? '…' : ''})` : ''}. Microsoft doesn't officially support these settings on Home. They usually work, but check that Settings has no "Check for updates" button there.`
      : '';
  }
  $('gf-settings-search').addEventListener('input', filterPolicySettings);
  $('gf-settings-on').addEventListener('change', filterPolicySettings);

  let policyCatalog = null;
  /** The group's settings, as "id" or "id=value", shown as a searchable list with a value box where one is needed. */
  async function fillPolicySettings(chosen) {
    policyCatalog ??= await api('policy-catalog');
    const picked = new Map(chosen.map((e) => { const i = e.indexOf('='); return i < 0 ? [e, null] : [e.slice(0, i), e.slice(i + 1)]; }));
    const readOnly = !isFullAdmin();
    const groups = [...new Set(policyCatalog.filter((t) => !t.moved || picked.has(t.id)).map((t) => t.group))];
    $('gf-settings').replaceChildren(...groups.map((g) => {
      // Screen lock, power and Windows Update settings live on the Policies page now: shown here only where already ticked.
      const items = policyCatalog.filter((t) => t.group === g && (!t.moved || picked.has(t.id)));
      const count = items.filter((t) => picked.has(t.id)).length;
      return el('details', { class: 'policy-group', open: count > 0 },
        el('summary', {}, g, el('span', { class: 'muted small policy-count' }, count ? ` · ${count} on` : '')),
        el('div', { class: 'policy-list' }, ...items.map((t) => {
          const box = el('input', { type: 'checkbox', value: t.id, disabled: readOnly });
          box.checked = picked.has(t.id);
          let input = null;
          const p = t.param;
          if (p) {
            const current = picked.get(t.id) ?? p.default;
            if (p.kind === 'choice') {
              input = el('select', { 'data-for': t.id, disabled: readOnly }, ...p.choices.map((c) => el('option', { value: c.value }, c.label)));
              input.value = current;
            } else if (p.kind === 'number') {
              input = el('input', { type: 'number', 'data-for': t.id, min: p.min, max: p.max, value: current, disabled: readOnly });
            } else {
              input = el('input', { type: 'text', 'data-for': t.id, value: current ?? '', placeholder: p.placeholder ?? '', maxlength: 500, disabled: readOnly, ...(p.pattern ? { pattern: p.pattern } : {}) });
            }
            input.addEventListener('input', () => { box.checked = true; });
          }
          return el('div', { class: 'policy-item', 'data-text': `${g} ${t.title} ${t.description}`.toLowerCase() },
            el('label', { class: 'policy-head' }, box, el('span', { class: 'policy-title' }, t.title),
              t.locked ? el('span', { class: 'pill locked', title: 'When ticked, the person at the PC can\'t change it: Windows greys it out and says it\'s managed by your organization' }, '🔒 Locked')
                : el('span', { class: 'pill', title: 'When ticked, it\'s put back if someone changes it (Windows has no lock for this one)' }, 'Enforced')),
            input ? el('label', { class: 'policy-value' }, el('span', { class: 'small muted' }, p.label), input) : null,
            t.description ? el('small', { class: 'muted' }, t.description) : null,
            t.note ? el('small', { class: 'warn-check' }, t.note) : null,
            t.moved ? el('small', { class: 'warn-check' }, 'This setting has moved to Policies. A policy that sets the same thing wins over it on PCs with a current agent.') : null);
        })));
    }));
    filterPolicySettings();
  }

  function filterPolicySettings() {
    const q = ($('gf-settings-search')?.value ?? '').trim().toLowerCase();
    const onlyOn = $('gf-settings-on')?.checked;
    $('gf-settings').querySelectorAll('.policy-group').forEach((group) => {
      let shown = 0;
      group.querySelectorAll('.policy-item').forEach((item) => {
        const on = item.querySelector('input[type=checkbox]').checked;
        const show = (!q || item.dataset.text.includes(q)) && (!onlyOn || on);
        item.hidden = !show;
        if (show) shown++;
      });
      group.hidden = shown === 0;
      if (q && shown) group.open = true;
    });
  }

  /** "id" or "id=value" for every ticked setting. */
  function chosenPolicySettings() {
    return [...$('gf-settings').querySelectorAll('input[type=checkbox]:checked')].map((b) => {
      const input = $('gf-settings').querySelector(`[data-for="${b.value}"]`);
      return input ? `${b.value}=${input.value.trim()}` : b.value;
    });
  }


  // Printers, Wi-Fi and certificates being edited (saved with the group)
  const extras = { printers: [], wifi: [], certificates: [] };
  const certStores = { Root: 'Trusted root certificates', CA: 'Intermediate certificates', TrustedPublisher: 'Trusted publishers', TrustedPeople: 'Trusted people' };
  const wifiNames = { wpa2: 'WPA2-Personal', wpa3: 'WPA3-Personal', open: 'Open' };
  $('gfp-drivers').replaceChildren(...['Microsoft PCL6 Class Driver', 'Microsoft PS Class Driver', 'Microsoft IPP Class Driver', 'Generic / Text Only'].map((x) => el('option', { value: x })));
  $('gfc-store').replaceChildren(...Object.entries(certStores).map(([v, t]) => el('option', { value: v }, t)));

  function extraRow(iconName, title, detail, onRemove, badge = null) {
    const canEdit = isFullAdmin();
    return el('div', { class: 'item-row' },
      el('span', { class: 'item-icon' }, icon(iconName)),
      el('div', { class: 'item-text' }, el('strong', {}, title, badge), el('span', { class: 'muted small' }, detail)),
      canEdit && onRemove ? el('button', { type: 'button', class: 'btn icon ghost small', 'aria-label': `Remove ${title}`, title: 'Remove', onclick: onRemove }, icon('x')) : null);
  }

  function renderExtras() {
    const isShared = (a) => a.startsWith('\\\\');
    $('gf-printers').replaceChildren(...extras.printers.map((p, i) => extraRow('printer', p.name,
      isShared(p.address) ? `Shared printer ${p.address}` : `${p.address}, ${p.driver || 'Microsoft PCL6 Class Driver'}`,
      () => { extras.printers.splice(i, 1); renderExtras(); })));
    $('gf-wifi').replaceChildren(...extras.wifi.map((w, i) => extraRow('wifi', w.ssid,
      `${wifiNames[w.security] ?? w.security}${w.hidden ? ', hidden' : ''}${w.password ? ', new password (saved when you save the group)' : w.security === 'open' ? '' : ', password saved'}`,
      () => { extras.wifi.splice(i, 1); renderExtras(); })));
    const soon = Date.now() + 60 * 86400000;
    $('gf-certs').replaceChildren(...extras.certificates.map((c, i) => extraRow('badge-check', c.subject,
      `${certStores[c.store] ?? c.store}, expires ${new Date(c.notAfter).toLocaleDateString()}, thumbprint ${c.thumbprint.slice(0, 8)}`,
      () => { extras.certificates.splice(i, 1); renderExtras(); },
      new Date(c.notAfter).getTime() < soon ? el('span', { class: `pill tag ${new Date(c.notAfter).getTime() < Date.now() ? 'bad' : 'warn'}` }, new Date(c.notAfter).getTime() < Date.now() ? 'Expired' : 'Expires soon') : null)));
    for (const [id, list, word] of [['gf-printers', extras.printers, 'No printers'], ['gf-wifi', extras.wifi, 'No Wi-Fi networks'], ['gf-certs', extras.certificates, 'No certificates']])
      if (list.length === 0) $(id).replaceChildren(el('p', { class: 'muted small item-empty' }, word));
  }

  // Blocked programs and USB drives. USB maps onto the two USB policies, so both places agree.
  let blockedApps = [];
  const commonBlocked = ['steam.exe', 'EpicGamesLauncher.exe', 'Discord.exe', 'qbittorrent.exe', 'utorrent.exe', 'tor.exe', 'AnyDesk.exe', 'TeamViewer.exe', 'RobloxPlayerBeta.exe', 'Minecraft.exe'];
  $('gfb-common').replaceChildren(...commonBlocked.map((x) => el('option', { value: x })));
  const protectedApps = new Set(['explorer.exe', 'svchost.exe', 'winlogon.exe', 'powershell.exe', 'pwsh.exe', 'cmd.exe', 'msiexec.exe', 'rundll32.exe', 'conhost.exe', 'dwm.exe', 'lsass.exe', 'csrss.exe', 'services.exe', 'netsh.exe', 'winget.exe']);

  function renderBlocked() {
    $('gf-blocked').replaceChildren(...(blockedApps.length ? blockedApps.map((x, i) => extraRow('ban', x, 'Blocked for everyone',
      () => { blockedApps.splice(i, 1); renderBlocked(); })) : [el('p', { class: 'muted small item-empty' }, 'No blocked programs')]));
  }
  $('gfb-add').addEventListener('click', () => {
    let name = $('gfb-name').value.trim().split(/[\\/]/).pop().toLowerCase();
    if (!name) return;
    if (!name.endsWith('.exe')) name += '.exe';
    if (!/^[a-z0-9][a-z0-9 _.()+-]{0,95}\.exe$/.test(name)) { showNotice('Use the program\'s file name, like steam.exe (find it in Task Manager > Details).'); return; }
    if (protectedApps.has(name) || name.startsWith('devicehaven')) { showNotice(`${name} is part of Windows or DeviceHaven, so it can't be blocked.`); return; }
    if (!blockedApps.includes(name)) blockedApps.push(name);
    blockedApps.sort();
    $('gfb-name').value = '';
    renderBlocked();
  });
  const lines = (id) => $(id).value.split(/\r?\n/).map((x) => x.trim()).filter(Boolean);
  $('gfx-only').addEventListener('change', () => { $('gfx-allowed-wrap').hidden = !$('gfx-only').checked; });
  $('gfa-on').addEventListener('change', () => { $('gfa-wrap').hidden = !$('gfa-on').checked; });
  $('gfb-name').addEventListener('keydown', (e) => { if (e.key === 'Enter') { e.preventDefault(); $('gfb-add').click(); } });

  const usbBox = (id) => $('gf-settings').querySelector(`input[type=checkbox][value="${id}"]`);
  function syncUsbSelect() {
    $('gf-usb').value = usbBox('usb-block')?.checked ? 'block' : usbBox('usb-read-only')?.checked ? 'read' : 'allow';
  }
  $('gf-usb').addEventListener('change', () => {
    const v = $('gf-usb').value;
    for (const [id, on] of [['usb-block', v === 'block'], ['usb-read-only', v === 'read']]) {
      const box = usbBox(id);
      if (box && box.checked !== on) { box.checked = on; box.dispatchEvent(new Event('change', { bubbles: true })); }
    }
  });
  $('gf-settings').addEventListener('change', (e) => { if (e.target.value === 'usb-block' || e.target.value === 'usb-read-only') syncUsbSelect(); });

  $('gfp-add').addEventListener('click', () => {
    const name = $('gfp-name').value.trim(), address = $('gfp-address').value.trim().replace(/\//g, '\\'), driver = $('gfp-driver').value.trim();
    if (!name || !address) { showNotice('Give the printer a name and an address.'); return; }
    if (/[\\,"]/.test(name)) { showNotice('Printer names can\'t contain \\, commas or quotes.'); return; }
    if (!/^\\\\[A-Za-z0-9][A-Za-z0-9.-]*\\[^\\]+$/.test(address) && !/^[A-Za-z0-9.:-]+$/.test(address)) { showNotice('Use an IP address, a printer name like printer1.office.lan, or a shared printer like \\\\server\\Office.'); return; }
    if (extras.printers.length >= 20 && !extras.printers.some((p) => p.name.toLowerCase() === name.toLowerCase())) { showNotice('A group can have up to 20 printers.'); return; }
    extras.printers = extras.printers.filter((p) => p.name.toLowerCase() !== name.toLowerCase());
    extras.printers.push({ name, address, driver: address.startsWith('\\\\') ? null : driver || null });
    for (const id of ['gfp-name', 'gfp-address', 'gfp-driver']) $(id).value = '';
    renderExtras();
  });

  const syncWifiAdd = () => { $('gfw-password').disabled = $('gfw-security').value === 'open'; };
  $('gfw-security').addEventListener('change', syncWifiAdd);
  $('gfw-add').addEventListener('click', () => {
    const ssid = $('gfw-ssid').value, security = $('gfw-security').value, password = $('gfw-password').value;
    if (!ssid.trim()) { showNotice('Enter the network name exactly as it appears, capitals included.'); return; }
    if (ssid.includes('"') || new TextEncoder().encode(ssid).length > 32) { showNotice('Wi-Fi names are up to 32 characters, without quotes.'); return; }
    if (security !== 'open' && !(password.length >= 8 && password.length <= 63) && !/^[0-9a-fA-F]{64}$/.test(password)) { showNotice('Wi-Fi passwords are 8 to 63 characters.'); return; }
    if (extras.wifi.length >= 10 && !extras.wifi.some((w) => w.ssid === ssid)) { showNotice('A group can have up to 10 Wi-Fi networks.'); return; }
    extras.wifi = extras.wifi.filter((w) => w.ssid !== ssid);
    extras.wifi.push({ ssid, security, hidden: $('gfw-hidden').checked, autoConnect: true, password: security === 'open' ? null : password });
    $('gfw-ssid').value = ''; $('gfw-password').value = ''; $('gfw-hidden').checked = false;
    renderExtras();
  });

  $('gfc-file').addEventListener('change', async () => {
    const file = $('gfc-file').files[0];
    if (!file) return;
    try {
      const bytes = new Uint8Array(await file.arrayBuffer());
      let binary = '';
      for (const b of bytes) binary += String.fromCharCode(b);
      const cert = await api('certificates/inspect', { method: 'POST', body: JSON.stringify({ store: $('gfc-store').value, file: btoa(binary) }) });
      if (extras.certificates.some((c) => c.thumbprint === cert.thumbprint && c.store === cert.store)) { showNotice(`${cert.subject} is already on the list.`); return; }
      if (extras.certificates.length >= 20) { showNotice('A group can have up to 20 certificates.'); return; }
      extras.certificates.push(cert);
      renderExtras();
    } catch { /* the server said why */ }
    finally { $('gfc-file').value = ''; }
  });

  /** Fills every configuration section's controls from a set of settings (a configuration's). */
  function fillConfigControls(p) {
    extras.printers = structuredClone(p.printers ?? []);
    extras.wifi = (p.wifi ?? []).map((w) => ({ ssid: w.ssid, security: w.security, hidden: w.hidden, autoConnect: w.autoConnect, password: null }));
    extras.certificates = structuredClone(p.certificates ?? []);
    blockedApps = [...(p.blockedApps ?? [])];
    const ar = p.adminRights;
    $('gfa-on').checked = !!ar?.enabled;
    $('gfa-allowed').value = (ar?.allowed ?? []).join('\n');
    $('gfa-entra').checked = ar ? ar.keepEntraRoles !== false : true;
    $('gfa-wrap').hidden = !ar?.enabled;
    const b = p.browser ?? {};
    $('gfx-chrome').value = (b.chromeExtensions ?? []).join('\n');
    $('gfx-edge').value = (b.edgeExtensions ?? []).join('\n');
    $('gfx-only').checked = !!b.onlyListedExtensions;
    $('gfx-allowed').value = (b.allowedExtensions ?? []).join('\n');
    $('gfx-blocked').value = (b.blockedSites ?? []).join('\n');
    $('gfx-allowed-sites').value = (b.allowedSites ?? []).join('\n');
    $('gfx-no-passwords').checked = !!b.noPasswordManager;
    $('gfx-allowed-wrap').hidden = !b.onlyListedExtensions;
    renderBlocked();
    renderExtras();
    syncWifiAdd();
    $('gf-managed').checked = !!p.windowsManaged;
    $('gf-unattended').checked = !!p.remoteUnattended;
    $('gf-signin').checked = !!p.remoteAtSignIn;
    const laps = p.adminPassword ?? { account: 'DHAdmin', length: 20, rotateDays: 30, afterRevealHours: 8 };
    $('gf-laps').checked = !!p.adminPassword?.enabled;
    $('gf-laps-account').value = laps.account;
    $('gf-laps-length').value = laps.length;
    $('gf-laps-days').value = laps.rotateDays;
    $('gf-laps-after').value = laps.afterRevealHours;
    $('gf-laps-wrap').hidden = !$('gf-laps').checked;
    $('gf-registry').value = (p.registry ?? []).map((v) => `${v.hive}\\${v.path} | ${v.name} | ${v.type} | ${v.value}`).join('\n');
    return fillPolicySettings(p.settings ?? []).then(() => { syncManagedUpdates(); syncUsbSelect(); });
  }

  /** Reads every configuration section's controls back into settings. */
  function collectConfigControls() {
    return {
      windowsManaged: $('gf-managed').checked,
      remoteUnattended: $('gf-unattended').checked,
      remoteAtSignIn: $('gf-signin').checked,
      adminPassword: $('gf-laps').checked ? {
        enabled: true, account: $('gf-laps-account').value.trim() || 'DHAdmin', length: Number($('gf-laps-length').value),
        rotateDays: Number($('gf-laps-days').value), afterRevealHours: Number($('gf-laps-after').value),
      } : null,
      settings: chosenPolicySettings(),
      registry: parseRegistry($('gf-registry').value),
      blockedApps,
      adminRights: { enabled: $('gfa-on').checked, allowed: lines('gfa-allowed'), keepEntraRoles: $('gfa-entra').checked },
      browser: {
        chromeExtensions: lines('gfx-chrome'), edgeExtensions: lines('gfx-edge'), onlyListedExtensions: $('gfx-only').checked,
        allowedExtensions: lines('gfx-allowed'), blockedSites: lines('gfx-blocked'), allowedSites: lines('gfx-allowed-sites'),
        noPasswordManager: $('gfx-no-passwords').checked,
      },
      printers: extras.printers,
      wifi: extras.wifi,
      certificates: extras.certificates,
    };
  }

  function editGroup(g) {
    editing = g;
    $('group-saved').hidden = true;
    const p = g.policy;
    $('gf-title').textContent = g.name;
    $('gf-name').value = g.name;
    $('gf-name').disabled = g.isDefault;
    renderGroupConfigs(g);
    const m = ringsData?.groups.find((x) => x.id === g.id);
    $('gf-ring-line').replaceChildren(...(m?.ringId
      ? ['Its PCs get the ', el('a', { href: `#ring/${m.ringId}` }, m.ring), ' update ring: ', m.why, '. A single PC or smart group can be put in another ring.']
      : ['No update ring covers its PCs, so updates wait for you to approve them. ', el('a', { href: '#rings' }, 'Update rings')]));
    const readOnly = !isFullAdmin();
    $('group-form').querySelectorAll('input, select, textarea, button[type=submit]').forEach((x) => { if (readOnly) x.disabled = true; });
    syncGroupForm();
    if (!inDrawer($('group-form'))) openDrawer($('group-form'), g.name, { wide: true, onClose: () => { editing = null; } });
    else drawerTitle(g.name);
  }

  $('gf-cancel').addEventListener('click', () => closeDrawer());
  $('group-add').addEventListener('click', () => { $('ng-name').value = ''; openDrawer($('group-new'), 'New group'); });

  $('group-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    if (!editing) return;
    await api(`groups/${editing.id}`, { method: 'PUT', body: JSON.stringify({ name: $('gf-name').value.trim() }) });
    toast(`Saved ${$('gf-name').value.trim()}. Its PCs pick up the changes at their next check-in.`, 'ok');
    await loadGroups();
    editing = state.groups.find((g) => g.id === editing?.id) ?? null;
    if (editing) { $('gf-title').textContent = editing.name; drawerTitle(editing.name); }
  });

  $('group-new').addEventListener('submit', async (e) => {
    e.preventDefault();
    const r = await api('groups', { method: 'POST', body: JSON.stringify({ name: $('ng-name').value.trim() }) });
    $('ng-name').value = '';
    await loadGroups();
    const g = state.groups.find((x) => x.id === r.id);
    if (g) editGroup(g);
  });

  // ---------- Alerts ----------

  const kindNames = {
    offline: 'PC offline', low_disk: 'Disk almost full', defender_off: 'Virus protection off', bitlocker_off: 'BitLocker off', filevault_off: 'FileVault off',
    drive_problem: 'Drive may be failing', battery_worn: 'Battery worn', update_failed: 'Update failed', restart_overdue: 'Restart overdue',
    threat_found: 'Threat found', defender_outdated: 'Virus definitions out of date', cpu_high: 'CPU busy', memory_high: 'Memory nearly full', service_failed: 'Service failed',
  };
  const destNames = { discord: 'Discord', teams: 'Teams', webhook: 'Webhook', email: 'Email' };
  const destHelp = {
    discord: 'In Discord: Server settings > Integrations > Webhooks > New Webhook > Copy Webhook URL.',
    teams: 'In Teams: open the channel, choose ... > Workflows > "Post to a channel when a webhook request is received", then copy the address it gives you.',
    webhook: 'Home Assistant: make an automation with a Webhook trigger, then paste http://<your HA address>:8123/api/webhook/<webhook ID>. DeviceHaven sends JSON with event, kind, device.hostname, title and message, which you can use in the automation (trigger.json.title, for example).',
    email: 'Gmail and Outlook need an app password, not your normal one. Port 587 with STARTTLS works for most providers.',
  };

  function syncDestForm() {
    const kind = $('dest-kind').value;
    $('dest-help').textContent = destHelp[kind];
    $('dest-email').hidden = kind !== 'email';
    $('dest-url-wrap').hidden = kind === 'email';
    $('dest-url').placeholder = kind === 'discord' ? 'https://discord.com/api/webhooks/...' : kind === 'teams' ? 'https://...' : 'http://homeassistant.local:8123/api/webhook/devicehaven';
  }
  $('dest-kind').addEventListener('change', syncDestForm);
  syncDestForm();

  // ---------- Network discovery ----------

  let disc = null, discTab = 'unmanaged', discTimer = null;
  const DISC_KINDS = {
    windows: ['Windows PC', 'monitor'], linux: ['Linux or SSH', 'square-terminal'], proxmox: ['Proxmox host', 'server'], printer: ['Printer', 'printer'],
    apple: ['Apple', 'smartphone'], network: ['Network gear', 'network'], unknown: ['Unknown', 'circle-dashed'],
  };
  const DISC_PORTS = { 22: 'SSH', 80: 'HTTP', 443: 'HTTPS', 445: 'SMB', 3389: 'RDP', 5900: 'VNC', 8006: 'Proxmox', 9100: 'Printing', 631: 'IPP', 62078: 'iPhone sync' };
  const DISC_TABS = {
    unmanaged: ['Not managed', (d) => d.status === 'unmanaged'],
    new: ['New this week', (d) => d.new && d.status === 'unmanaged'],
    managed: ['Managed', (d) => d.status === 'managed'],
    ignored: ['Ignored', (d) => d.status === 'ignored'],
    all: ['Everything', () => true],
  };
  const discBusy = () => !!disc?.scanning || (disc?.pcScans ?? []).some((j) => j.step !== 'done' && j.step !== 'failed');

  async function loadDiscovery() {
    disc = await api('discovery');
    const kinds = [...new Set(disc.devices.map((d) => d.kind))].sort();
    const sel = $('disc-kind');
    const keep = sel.value;
    sel.replaceChildren(el('option', { value: '' }, 'Kind: any'), ...kinds.map((k) => el('option', { value: k }, DISC_KINDS[k]?.[0] ?? k)));
    sel.value = kinds.includes(keep) ? keep : '';
    renderDiscovery();
    const badge = $('nav-discovery');
    badge.hidden = !disc.counts.newThisWeek;
    badge.textContent = disc.counts.newThisWeek || '';
    clearTimeout(discTimer);
    if (discBusy()) discTimer = setTimeout(() => { if (!$('view-discovery').hidden) loadDiscovery().catch(() => {}); }, 3000);
  }

  function discName(d) { return d.name || d.hostname || d.uniFiName || null; }

  function renderDiscovery() {
    if (!disc) return;
    const admin = isFullAdmin();
    const busy = discBusy();
    $('disc-cmds').replaceChildren(...[
      admin ? el('button', { type: 'button', class: 'btn primary', disabled: disc.scanning ? '' : null, onclick: () => startDiscScan() }, icon('scan-search'), disc.scanning ? 'Scanning…' : 'Scan now') : null,
      admin ? updateCmd('Scan from a PC', 'monitor', () => openPcScan()) : null,
      el('span', { class: 'sep' }),
      updateCmd('Export', 'download', () => exportDiscovery()),
      updateCmd('Refresh', 'refresh-cw', () => loadDiscovery()),
      el('span', { class: 'grow' }),
      updateCmd('Settings', 'settings', () => openDiscSettings()),
    ].filter(Boolean));

    // What's running, or how the last scan went.
    const status = [];
    const s = disc.scanning;
    if (s) {
      const pct = s.total ? Math.round((s.done / s.total) * 100) : 0;
      const bar = el('div', { class: 'disc-bar-fill' });
      bar.style.width = `${pct}%`;
      status.push(el('div', { class: 'callout info disc-progress' },
        el('div', {}, el('strong', {}, `Scanning ${s.networks.join(', ')}`), el('span', { class: 'muted' }, ` · ${s.phase} · ${s.done} of ${s.total} addresses`)),
        el('div', { class: 'disc-bar', role: 'progressbar', 'aria-valuemin': '0', 'aria-valuemax': '100', 'aria-valuenow': String(pct) }, bar)));
    } else if (disc.lastScan) {
      const l = disc.lastScan;
      const when = ago(l.at).replace('Just now', 'just now');
      status.push(el('p', { class: `muted small disc-last${l.error ? ' bad' : ''}` }, icon(l.error ? 'circle-alert' : 'clock', 'sm'),
        l.error ? ` Last scan ${when}: ${l.error}`
          : ` Last scan ${when} by ${l.by}: ${l.networks.join(', ')}, ${plural(l.addresses, 'address', 'addresses')} in ${l.seconds} s, ${plural(l.found, 'device')} found, ${l.new} new.${l.uniFi ? ` UniFi: ${l.uniFi}.` : ''}`,
        disc.settings.schedule !== 'off' ? el('span', {}, ` Scans ${disc.settings.schedule === 'daily' ? 'every day' : 'every 6 hours'}.`) : null));
      if (l.note) status.push(el('div', { class: 'callout warn small' }, icon('triangle-alert', 'sm'), ` ${l.note}`));
    }
    for (const j of disc.pcScans.filter((p) => p.step !== 'done' && p.step !== 'failed' || Date.now() - new Date(p.finishedAt).getTime() < 3600e3)) {
      const cls = j.step === 'failed' ? 'bad' : j.step === 'done' ? 'ok' : 'info';
      status.push(el('p', { class: `small disc-pc ${cls}` }, icon(j.step === 'failed' ? 'circle-x' : j.step === 'done' ? 'circle-check' : 'clock', 'sm'),
        ` ${j.hostname}: `, j.step === 'done' || j.step === 'failed' ? j.message ?? j.step : 'scanning its network. Results come back when it next checks in and finishes (a few minutes).'));
    }
    $('disc-status').replaceChildren(...status);
    $('disc-status').hidden = status.length === 0;

    const c = disc.counts;
    const stat = (value, cls, label, tab) => el('button', { type: 'button', class: `card stat disc-stat${discTab === tab ? ' on' : ''}`, onclick: () => { discTab = tab; renderDiscovery(); } },
      el('div', { class: `value ${cls}` }, String(value)), el('div', { class: 'note' }, label));
    $('disc-stats').replaceChildren(
      stat(c.found, '', 'Devices found', 'all'),
      stat(c.managed, c.managed ? 'ok' : '', 'Managed by DeviceHaven', 'managed'),
      stat(c.unmanaged, c.unmanaged ? 'warn' : '', 'Not managed', 'unmanaged'),
      stat(c.newThisWeek, c.newThisWeek ? 'warn' : '', 'New this week', 'new'));

    $('disc-tabs').replaceChildren(...Object.entries(DISC_TABS).map(([k, [label, match]]) => {
      const n = disc.devices.filter(match).length;
      return el('button', { type: 'button', role: 'tab', 'aria-selected': String(k === discTab), onclick: () => { discTab = k; renderDiscovery(); } },
        label, el('span', { class: 'count' }, ` (${n})`));
    }));

    const text = $('disc-search').value.trim().toLowerCase();
    const kind = $('disc-kind').value;
    const shown = disc.devices.filter((d) => DISC_TABS[discTab][1](d) && (!kind || d.kind === kind)
      && (!text || [discName(d), d.hostname, d.uniFiName, d.ip, d.mac, d.vendor, d.deviceName, DISC_KINDS[d.kind]?.[0]].filter(Boolean).join(' ').toLowerCase().includes(text)))
      .sort((a, b) => ipOrder(a.ip) - ipOrder(b.ip));

    $('disc-rows').replaceChildren(...shown.map((d) => {
      const [kindLabel, kindIcon] = DISC_KINDS[d.kind] ?? DISC_KINDS.unknown;
      const name = discName(d);
      const subs = [d.name && d.hostname && d.hostname !== d.name ? d.hostname : null, d.uplink ? `on ${d.uplink}` : null, d.network?.includes(' via ') ? `found ${d.network.slice(d.network.indexOf(' via '))}` : null].filter(Boolean);
      const state = d.status === 'managed'
        ? el('a', { class: 'pill ok', href: `#device/${d.deviceId}` }, icon('check', 'sm'), ` ${d.deviceName}`)
        : d.status === 'ignored' ? el('span', { class: 'pill paused', title: d.vendorIgnored ? `Every ${d.vendor} device is ignored` : null }, icon('ban', 'sm'), d.vendorIgnored ? ' Maker ignored' : ' Ignored')
        : el('span', { class: 'pill warn' }, 'Not managed');
      const canEnrol = admin && d.status !== 'managed' && !['printer', 'network'].includes(d.kind);
      return el('tr', {},
        el('td', {}, el('strong', { class: 'name' }, name ?? el('span', { class: 'muted' }, 'No name')), d.new && d.status === 'unmanaged' ? el('span', { class: 'pill info disc-new' }, 'New') : null,
          subs.length ? el('span', { class: 'sub-line' }, subs.join(' · ')) : null),
        el('td', { class: 'mono nowrap' }, d.ip, el('span', { class: 'sub-line' }, d.mac ?? 'MAC not seen')),
        el('td', {}, el('span', { class: 'type-chip nowrap' }, icon(kindIcon), kindLabel), el('span', { class: 'sub-line' }, d.vendor ?? 'Maker unknown')),
        el('td', {}, d.ports.length ? el('span', { class: 'disc-ports' }, ...d.ports.map((p) => el('span', { class: 'disc-port', title: DISC_PORTS[p] ?? '' }, String(p)))) : el('span', { class: 'muted' }, 'None')),
        el('td', { class: 'disc-state' }, state, canEnrol ? el('button', { type: 'button', class: 'link-btn disc-enrol-link', onclick: () => openDiscEnrol(d) }, icon('user-plus', 'sm'), 'Enrol') : null),
        el('td', { class: 'nowrap', title: `First seen ${new Date(d.firstSeen).toLocaleString()}` }, ago(d.lastSeen)),
        el('td', { class: 'actions-cell' }, discRowActions(d, admin)));
    }));
    const empty = $('disc-empty');
    empty.hidden = shown.length > 0;
    $('disc-empty-title').textContent = disc.devices.length === 0 ? (disc.scanning ? 'Scanning…' : 'Nothing found yet') : discTab === 'unmanaged' && !text && !kind ? 'Everything found is managed or ignored' : 'Nothing matches';
    $('disc-empty-text').textContent = disc.devices.length === 0
      ? `Scan now looks at ${(disc.settings.networks.length ? disc.settings.networks : disc.defaultNetworks).join(', ') || 'the networks you set in Settings'}.`
      : discTab === 'unmanaged' ? 'Nice. See Everything for the full list.' : 'Try another tab or search.';
    void busy;
  }

  function ipOrder(ip) { return ip.split('.').reduce((n, p) => n * 256 + Number(p), 0); }

  function discRowActions(d, admin) {
    if (!admin) return null;
    return moreMenu([
      d.status !== 'managed' ? { label: 'Enrol in DeviceHaven', icon: 'user-plus', onclick: () => openDiscEnrol(d) } : { label: 'Open the PC', icon: 'external-link', onclick: () => { location.hash = `#device/${d.deviceId}`; } },
      { label: 'Rename', icon: 'pencil', onclick: () => renameDisc(d) },
      d.status === 'managed' ? null : { label: d.status === 'ignored' && !d.vendorIgnored ? 'Stop ignoring' : 'Ignore this device', icon: d.status === 'ignored' && !d.vendorIgnored ? 'eye' : 'ban',
        onclick: () => discIgnore(d, !(d.status === 'ignored' && !d.vendorIgnored)) },
      d.vendor && d.vendor !== 'Private (random) address' ? { label: d.vendorIgnored ? `Stop ignoring ${d.vendor}` : `Ignore everything from ${d.vendor}`, icon: d.vendorIgnored ? 'eye' : 'ban',
        onclick: () => discIgnoreVendor(d.vendor, !d.vendorIgnored) } : null,
      '-',
      { label: 'Forget', icon: 'trash-2', danger: true, onclick: () => forgetDisc(d) },
    ].filter(Boolean), `Actions for ${discName(d) ?? d.ip}`);
  }

  async function startDiscScan() {
    await api('discovery/scan', { method: 'POST', body: '{}' });
    toast('Scanning. Devices appear as they are found.', 'ok');
    await loadDiscovery();
  }

  async function discIgnore(d, ignored) {
    await api(`discovery/devices/${d.id}/ignored`, { method: 'PUT', body: JSON.stringify({ ignored }) });
    toast(ignored ? `${discName(d) ?? d.ip} is ignored. It stays in Everything.` : `${discName(d) ?? d.ip} isn't ignored any more.`, 'ok');
    await loadDiscovery();
  }

  async function discIgnoreVendor(vendor, ignored) {
    if (ignored && !await ask(`Ignore everything from ${vendor}?`, `Every device made by ${vendor}, now and in later scans, is shown as ignored. PCs DeviceHaven manages still show as managed. Undo it in Settings.`, { ok: 'Ignore them' })) return;
    await api('discovery/vendors', { method: 'PUT', body: JSON.stringify({ vendor, ignored }) });
    await loadDiscovery();
  }

  async function forgetDisc(d) {
    if (!await ask(`Forget ${discName(d) ?? d.ip}?`, 'It goes from the list. If it is still on the network, the next scan finds it again as new. To hide it for good, ignore it instead.', { ok: 'Forget', danger: true })) return;
    await api(`discovery/devices/${d.id}`, { method: 'DELETE' });
    await loadDiscovery();
  }

  function renameDisc(d) {
    const input = el('input', { maxlength: '100', value: d.customName ?? '', placeholder: d.hostname ?? d.uniFiName ?? 'e.g. Front desk printer' });
    const form = el('form', { class: 'dest-form' },
      el('label', {}, 'Name', input),
      el('p', { class: 'muted small' }, `Only in DeviceHaven: the device isn't changed. Leave it blank to go back to ${d.hostname ?? d.uniFiName ?? 'no name'}.`),
      el('div', { class: 'row-actions left' }, el('button', { class: 'btn primary', type: 'submit' }, 'Save'), el('button', { class: 'btn', type: 'button', onclick: () => closeDrawer() }, 'Cancel')));
    form.addEventListener('submit', async (e) => {
      e.preventDefault();
      await api(`discovery/devices/${d.id}/name`, { method: 'PUT', body: JSON.stringify({ name: input.value.trim() || null }) });
      closeDrawer();
      await loadDiscovery();
    });
    openDrawer(form, `Rename ${d.ip}`);
  }

  function openDiscEnrol(d) {
    const name = discName(d) ?? d.ip;
    const go = () => {
      closeDrawer();
      location.hash = '#add';
      setTimeout(() => { $('note').value = `For ${name}`.slice(0, 100); $('max-uses').value = '1'; $('note').focus(); }, 150);
    };
    const winSteps = [
      el('p', {}, `To manage ${name}, install the DeviceHaven agent on it with an enrolment code. Make a code for 1 PC on `, el('strong', {}, 'Add devices'),
        ', copy DeviceHaven-Agent.msi to the PC, then run the install command in an admin PowerShell there. It looks like this; the real one, with your code and server filled in, is shown once the code is made:'),
      el('pre', { class: 'wrap' }, 'msiexec /i DeviceHaven-Agent.msi /qn SERVERURL="https://<your server>" ENROLLCODE="<code>" FINGERPRINT="<fingerprint>"'),
      el('p', { class: 'muted small' }, d.ports.includes(3389) ? `Remote Desktop is open on ${d.ip}, so you can sign in to it from here to run the command.` : `You can also push the MSI with your own tools, like Group Policy or Action1.`),
    ];
    const linuxSteps = (intro) => [el('p', {}, intro),
      el('p', {}, `Make a code on `, el('strong', {}, 'Add devices'), ', copy the command under Linux computers, and paste it in a terminal on it. It looks like this; the real one, with your code and server filled in, is shown once the code is made:'),
      el('pre', { class: 'wrap' }, 'curl -fsSk --pinnedpubkey sha256//<key> https://<your server>/api/agent/install/linux.sh | $(command -v sudo) sh -s -- --code <code>'),
      el('p', { class: 'muted small' }, 'Paste it as it is, as root (a Proxmox shell, or pct enter <ID> for a container) or as a user with sudo.')];
    const other = {
      linux: linuxSteps(`${name} looks like a Linux computer (it answers on SSH). Install the DeviceHaven agent for Linux on it with an enrolment code.`),
      proxmox: [el('p', {}, `${name} is a Proxmox host (its web console answers on port 8006, at `, el('a', { href: `https://${d.ip}:8006`, target: '_blank', rel: 'noopener' }, `https://${d.ip}:8006`), ').'),
        ...linuxSteps('Install the DeviceHaven agent for Linux in its Shell (Datacenter > the node > Shell). Containers on it each get their own: pct enter <ID>, then the same command.')],
      apple: [el('p', {}, `${name} looks like an Apple device. iPhones and iPads can't be managed by DeviceHaven, but a Mac with Apple silicon (M1 or newer) can.`),
        el('p', {}, 'Make a code on ', el('strong', {}, 'Add devices'), ', copy the command under Macs, and paste it in Terminal on the Mac.')],
      unknown: [el('p', {}, `DeviceHaven can't tell what ${name} is. If it's a Windows PC, enrol it like any other:`), ...winSteps.slice(1)],
    };
    const body = d.kind === 'windows' ? winSteps : other[d.kind] ?? other.unknown;
    const node = el('div', { class: 'dest-form disc-enrol' },
      el('div', { class: 'kv' }, el('span', {}, 'Address'), el('code', {}, d.ip)),
      d.mac ? el('div', { class: 'kv' }, el('span', {}, 'MAC'), el('code', {}, d.mac)) : null,
      ...body,
      el('div', { class: 'row-actions left' },
        ['windows', 'unknown', 'linux', 'proxmox', 'apple'].includes(d.kind) ? el('button', { type: 'button', class: 'btn primary', onclick: go }, icon('user-plus'), 'Make an enrolment code') : null,
        d.status === 'unmanaged' ? el('button', { type: 'button', class: 'btn', onclick: () => { closeDrawer(); discIgnore(d, true); } }, icon('ban'), 'Ignore it') : null,
        el('button', { type: 'button', class: 'btn', onclick: () => closeDrawer() }, 'Close')));
    openDrawer(node, `Enrol ${name}`, { wide: true });
  }

  async function openPcScan() {
    state.devices = await api('devices');
    const pcs = state.devices.filter((d) => !d.revoked && /windows/i.test(d.osName ?? '')).sort((a, b) => a.hostname.localeCompare(b.hostname));
    const select = el('select', {}, ...pcs.map((d) => el('option', { value: d.id }, `${d.hostname}${isOnline(d) ? '' : ' (offline)'}`)));
    const form = el('form', { class: 'dest-form' },
      el('p', {}, 'A PC scans the network it is on and sends what it finds back here. Use it for networks the server can\'t reach, like another office or a VLAN the server isn\'t on.'),
      pcs.length ? el('label', {}, 'PC', select) : el('p', { class: 'muted' }, 'No Windows PCs yet.'),
      el('p', { class: 'muted small' }, 'It runs as a script, so scripts must be allowed on the PC. It scans at most two of its own networks (a /24 around itself when the network is bigger than a /22) and talks only to DeviceHaven, checking its certificate.'),
      el('div', { class: 'row-actions left' }, pcs.length ? el('button', { class: 'btn primary', type: 'submit' }, icon('scan-search'), 'Scan') : null, el('button', { class: 'btn', type: 'button', onclick: () => closeDrawer() }, 'Cancel')));
    form.addEventListener('submit', async (e) => {
      e.preventDefault();
      await api('discovery/pc-scan', { method: 'POST', body: JSON.stringify({ deviceId: select.value }) });
      closeDrawer();
      toast('Sent. The PC scans when it next checks in.', 'ok');
      await loadDiscovery();
    });
    openDrawer(form, 'Scan from a PC');
  }

  function openDiscSettings() {
    const s = disc.settings;
    $('ds-networks').value = s.networks.join('\n');
    $('ds-networks-help').textContent = `Private networks, at most a /22 each and 8 in all, one per line. Leave it empty to scan the server's own network${disc.defaultNetworks.length ? ` (${disc.defaultNetworks.join(', ')})` : ''}.`;
    $('ds-schedule').value = s.schedule;
    $('ds-alert').checked = s.alertNew;
    $('ds-vendors').value = s.ignoredVendors.join('\n');
    const u = s.unifi;
    $('ds-unifi-url').value = u?.url ?? '';
    $('ds-unifi-site').value = u?.site ?? '';
    $('ds-unifi-key').value = '';
    $('ds-unifi-key').placeholder = u ? 'Saved (leave blank to keep it)' : 'Paste the key';
    $('ds-unifi-remove').hidden = !u;
    const st = $('ds-unifi-state');
    st.hidden = !u;
    if (u) {
      st.replaceChildren(el('strong', {}, 'Connected'), ` · ${u.result ?? ''}${u.checkedAt ? `, ${ago(u.checkedAt)}` : ''}`,
        u.fingerprint ? el('div', { class: 'muted small' }, 'Certificate trusted on first use: ', el('code', { class: 'wrap' }, u.fingerprint.match(/.{1,2}/g).join(':'))) : null);
    }
    const admin = isFullAdmin();
    $('disc-settings').querySelectorAll('input, select, textarea, button[type=submit], #ds-unifi-save, #ds-unifi-remove').forEach((x) => { x.disabled = !admin; });
    openDrawer($('disc-settings'), 'Network discovery settings', { wide: true });
  }

  $('disc-settings').addEventListener('submit', async (e) => {
    e.preventDefault();
    const lines = (id) => $(id).value.split(/[\n,;]+/).map((x) => x.trim()).filter(Boolean);
    await api('discovery/settings', { method: 'PUT', body: JSON.stringify({ networks: lines('ds-networks'), schedule: $('ds-schedule').value, alertNew: $('ds-alert').checked, ignoredVendors: lines('ds-vendors') }) });
    closeDrawer();
    toast('Saved.', 'ok');
    await loadDiscovery();
  });
  $('ds-close').addEventListener('click', () => closeDrawer());
  $('ds-unifi-save').addEventListener('click', async () => {
    const b = $('ds-unifi-save');
    b.disabled = true;
    try {
      const r = await api('discovery/unifi', { method: 'PUT', body: JSON.stringify({ url: $('ds-unifi-url').value.trim(), site: $('ds-unifi-site').value.trim() || null, apiKey: $('ds-unifi-key').value.trim() || null }) });
      toast(r.message, 'ok');
      disc = await api('discovery');
      openDiscSettings();
    } finally { b.disabled = false; }
  });
  $('ds-unifi-remove').addEventListener('click', async () => {
    if (!await ask('Remove UniFi?', 'Scans stop reading the controller. Names already found stay.', { ok: 'Remove', danger: true })) return;
    await api('discovery/unifi', { method: 'DELETE' });
    disc = await api('discovery');
    openDiscSettings();
  });
  $('disc-search').addEventListener('input', () => renderDiscovery());
  $('disc-kind').addEventListener('change', () => renderDiscovery());

  function exportDiscovery() {
    const status = { managed: 'Managed', unmanaged: 'Not managed', ignored: 'Ignored' };
    csvDownload('network-discovery', [['Name', 'Host name', 'UniFi name', 'IP address', 'MAC address', 'Maker', 'Kind', 'Open ports', 'Managed', 'DeviceHaven PC', 'Connected to', 'Network', 'First seen', 'Last seen'],
      ...disc.devices.map((d) => [discName(d) ?? '', d.hostname ?? '', d.uniFiName ?? '', d.ip, d.mac ?? '', d.vendor ?? '', DISC_KINDS[d.kind]?.[0] ?? d.kind, d.ports.join(' '),
        status[d.status], d.deviceName ?? '', d.uplink ?? '', d.network ?? '', d.firstSeen, d.lastSeen])]);
  }

  async function loadAlerts() {
    const a = state.alerts = await api('alerts');
    const admin = isFullAdmin();
    $('problems').replaceChildren(...a.active.map((p) => clickableRow(el('tr', {},
      el('td', {}, el('a', { class: 'name', href: `#device/${p.deviceId}` }, p.hostname)),
      el('td', {}, kindNames[p.kind] ?? p.title),
      el('td', {}, p.message),
      el('td', {}, ago(p.since)),
      el('td', {}, p.alertedAt ? el('span', { class: 'pill approved' }, 'Sent') : el('span', { class: 'pill' }, p.kind === 'restart_overdue' ? 'Waiting' : 'Pending'))), () => openDevice(p.deviceId))));
    $('no-problems').hidden = a.active.length > 0;

    $('destinations').replaceChildren(...a.destinations.map((d) => el('tr', {},
      el('td', { class: 'name' }, d.name),
      el('td', {}, destNames[d.kind] ?? d.kind),
      el('td', {}, el('code', {}, d.target)),
      el('td', {}, d.lastResult ? el('span', { class: /^Sent/.test(d.lastResult) ? 'result-ok' : 'result-bad' }, d.lastResult) : el('span', { class: 'muted' }, 'Nothing sent yet'),
        d.lastSentAt ? el('span', { class: 'sub-line' }, ago(d.lastSentAt)) : null),
      el('td', { class: 'actions-cell' }, d.enabled ? null : el('span', { class: 'pill paused' }, 'Paused'),
        !admin ? null : moreMenu([
          { label: 'Send a test', icon: 'send', onclick: () => testDestination(d) },
          { label: d.enabled ? 'Pause' : 'Resume', icon: d.enabled ? 'pause' : 'play', onclick: () => toggleDestination(d) },
          '-',
          { label: 'Delete', icon: 'trash-2', danger: true, onclick: () => deleteDestination(d) },
        ], `Actions for ${d.name}`)))));
    $('no-destinations').hidden = a.destinations.length > 0;

    const s = a.settings;
    document.querySelectorAll('#alert-rules input[data-kind]').forEach((b) => { b.checked = s.kinds.includes(b.dataset.kind); b.disabled = !admin; });
    $('ar-offline').value = s.offlineHours;
    $('ar-restart').value = s.restartOverdueHours;
    $('ar-resolved').checked = s.notifyResolved;
    $('ar-cpu').value = s.cpuPercent;
    $('ar-cpu-min').value = s.cpuMinutes;
    $('ar-mem').value = s.memoryPercent;
    $('ar-mem-min').value = s.memoryMinutes;
    $('ar-def').value = s.defenderDays;
    for (const id of ['ar-offline', 'ar-restart', 'ar-resolved', 'ar-cpu', 'ar-cpu-min', 'ar-mem', 'ar-mem-min', 'ar-def']) $(id).disabled = !admin;

    $('alert-history').replaceChildren(...a.history.map((h) => el('tr', {},
      el('td', {}, new Date(h.at).toLocaleString()),
      el('td', { class: 'name' }, h.hostname),
      el('td', {}, h.resolved ? el('span', { class: 'pill approved' }, `Fixed: ${kindNames[h.kind] ?? h.title}`) : el('span', { class: 'pill failed' }, kindNames[h.kind] ?? h.title)),
      el('td', {}, h.message),
      el('td', { class: 'small' }, h.delivery ?? ''))));
    $('no-history').hidden = a.history.length > 0;
    renderDevices();
  }

  async function testDestination(d) {
    const r = await api(`alerts/destinations/${d.id}/test`, { method: 'POST', body: '{}' });
    showNotice(r.result);
    loadAlerts();
  }
  async function toggleDestination(d) {
    await api(`alerts/destinations/${d.id}`, { method: 'PUT', body: JSON.stringify({ enabled: !d.enabled }) });
    loadAlerts();
  }
  async function deleteDestination(d) {
    if (!await ask(`Delete ${d.name}?`, 'Alerts stop going there.', { ok: 'Delete', danger: true })) return;
    await api(`alerts/destinations/${d.id}`, { method: 'DELETE' });
    loadAlerts();
  }

  $('dest-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const kind = $('dest-kind').value;
    const config = kind === 'email'
      ? { smtpHost: $('dest-host').value.trim(), smtpPort: Number($('dest-port').value), smtpStartTls: $('dest-tls').checked,
          smtpUser: $('dest-user').value.trim() || null, smtpPassword: $('dest-pass').value || null,
          from: $('dest-from').value.trim(), to: $('dest-to').value.trim() }
      : { url: $('dest-url').value.trim() };
    const r = await api('alerts/destinations', { method: 'POST', body: JSON.stringify({ name: $('dest-name').value.trim(), kind, config }) });
    for (const id of ['dest-name', 'dest-url', 'dest-pass']) $(id).value = '';
    closeDrawer();
    await loadAlerts();
    const added = state.alerts.destinations.find((d) => d.id === r.id);
    if (added) testDestination(added);
  });

  $('alert-rules').addEventListener('submit', async (e) => {
    e.preventDefault();
    const kinds = [...document.querySelectorAll('#alert-rules input[data-kind]:checked')].map((b) => b.dataset.kind);
    await api('alerts/settings', { method: 'PUT', body: JSON.stringify({
      kinds, offlineHours: Number($('ar-offline').value), restartOverdueHours: Number($('ar-restart').value), notifyResolved: $('ar-resolved').checked,
      cpuPercent: Number($('ar-cpu').value), cpuMinutes: Number($('ar-cpu-min').value), memoryPercent: Number($('ar-mem').value),
      memoryMinutes: Number($('ar-mem-min').value), defenderDays: Number($('ar-def').value) }) });
    toast('Alert settings saved.', 'ok');
  });

  $('dest-add').addEventListener('click', () => { syncDestForm(); openDrawer($('dest-form'), 'Add a destination'); });
  $('alert-tabs').addEventListener('click', (e) => {
    const b = e.target.closest('button[data-pane]');
    if (!b) return;
    $('alert-tabs').querySelectorAll('button').forEach((x) => {
      x.setAttribute('aria-selected', String(x === b));
      $(x.dataset.pane).hidden = x !== b;
    });
  });

  // ---------- Reports ----------

  const reportTabs = [['updates', 'Patch status'], ['compliance', 'Compliance'], ['health', 'Health'], ['hardware', 'Hardware'], ['software', 'Installed software'], ['assets', 'Assets']];
  let currentReport = 'updates';
  let report = null;
  let sort = { col: 0, dir: 1 };
  const badWords = /^(Update failed|Security updates missing|Off|Off or another product|Unhealthy|Expired)$|Warning|Unhealthy|read errors|Disk almost full|failing/;
  const warnWords = /^(Updates waiting|Restart needed|Not scanned|Yes|Ends within 90 days)$/;

  $('report-tabs').replaceChildren(...reportTabs.map(([name, title]) =>
    el('button', { type: 'button', role: 'tab', 'aria-selected': String(name === currentReport), 'data-report': name, onclick: () => loadReport(name) }, title)));

  async function loadReport(name) {
    currentReport = name;
    sort = { col: 0, dir: 1 };
    $('report-tabs').querySelectorAll('button').forEach((b) => b.setAttribute('aria-selected', String(b.dataset.report === name)));
    report = await api(`reports/${name}`);
    $('report-title').textContent = report.title;
    $('report-desc').textContent = report.description;
    $('report-when').textContent = `Generated ${new Date(report.generatedAt).toLocaleString()}`;
    $('report-summary').replaceChildren(...report.summary.map((s) => el('span', {}, s)));
    $('report-head').replaceChildren(...report.columns.map((c, i) => el('th', { onclick: () => sortReport(i) }, c)));
    renderReport();
  }

  function sortReport(col) {
    sort = { col, dir: sort.col === col ? -sort.dir : 1 };
    renderReport();
  }

  function visibleRows() {
    const term = $('report-filter').value.trim().toLowerCase();
    const rows = report.rows.filter((r) => !term || r.join(' ').toLowerCase().includes(term));
    const num = (v) => (/^-?\d+(\.\d+)?( GB|%)?/.test(v) ? parseFloat(v) : NaN);
    return rows.sort((a, b) => {
      const x = a[sort.col], y = b[sort.col];
      const nx = num(x), ny = num(y);
      const c = !Number.isNaN(nx) && !Number.isNaN(ny) ? nx - ny : x.localeCompare(y, undefined, { sensitivity: 'base', numeric: true });
      return c * sort.dir;
    });
  }

  function renderReport() {
    if (!report) return;
    $('report-head').querySelectorAll('th').forEach((th, i) => {
      if (i === sort.col) th.setAttribute('aria-sort', sort.dir > 0 ? 'ascending' : 'descending'); else th.removeAttribute('aria-sort');
    });
    const rows = visibleRows();
    $('report-body').replaceChildren(...rows.map((r) => el('tr', {}, ...r.map((v, i) =>
      el('td', { class: i === 0 ? 'name' : badWords.test(v) ? 'bad-cell' : warnWords.test(v) && report.name !== 'hardware' ? 'warn-cell' : '' }, v)))));
    $('report-empty').hidden = report.rows.length > 0;
  }

  $('report-filter').addEventListener('input', renderReport);

  // CSV for Excel. Cells that start with = + - @ are prefixed with ' so Excel never runs them as formulas.
  $('report-csv').addEventListener('click', () => {
    if (!report) return;
    const cell = (v) => {
      let s = String(v ?? '');
      if (/^[=+\-@\t\r]/.test(s)) s = `'${s}`;
      return /[",\n\r]/.test(s) ? `"${s.replace(/"/g, '""')}"` : s;
    };
    const lines = [report.columns, ...visibleRows()].map((r) => r.map(cell).join(','));
    const blob = new Blob(['\ufeff' + lines.join('\r\n')], { type: 'text/csv;charset=utf-8' });
    const a = el('a', { href: URL.createObjectURL(blob), download: `devicehaven-${report.name}-${new Date().toISOString().slice(0, 10)}.csv` });
    document.body.append(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(a.href), 1000);
  });

  $('report-print').addEventListener('click', () => window.print());

  // ---------- Apps ----------

  // The catalog: what the Install or remove form and the suggestions offer.
  async function loadCatalog() {
    const data = state.catalog = await api('catalog');
    const have = new Set(data.apps.map((a) => a.id.toLowerCase()));
    $('cat-suggestions').replaceChildren(...data.suggestions.filter((s) => !have.has(s.id.toLowerCase())).map((s) =>
      el('button', { type: 'button', title: s.id, onclick: () => { $('lib-q').value = s.name; showLibraryApp(s.id); } }, s.name)));
    $('appjob-apps').replaceChildren(...data.apps.map((a) => el('label', {}, el('input', { type: 'checkbox', value: a.id }), a.name, isMacApp(a.id) ? el('span', { class: 'sub' }, 'Mac') : null)));
    refreshAppViews();
    return data;
  }

  // Whichever apps page is showing, read it again.
  function refreshAppViews() {
    if (!$('view-apps').hidden) loadApps();
    if (!$('view-app').hidden && appPage) loadAppPage(false);
  }

  let appsFilter = 'all';
  function appInitials(name) {
    const w = name.replace(/[^A-Za-z0-9 ]/g, ' ').trim().split(/\s+/);
    return ((w[0]?.[0] ?? '?') + (w.length > 1 ? w[1][0] : w[0]?.[1] ?? '')).toUpperCase();
  }
  function appIcon(a, cls = '') {
    let h = 0;
    for (const c of a.name) h = (h * 31 + c.charCodeAt(0)) % 6;
    return el('span', { class: `app-icon c${h} ${cls}`.trim(), 'aria-hidden': 'true' }, appInitials(a.name));
  }
  function keepsPill(a) {
    return a.keepsCurrent === 'latest'
      ? el('span', { class: 'pill ok', title: a.platform === 'macos' ? 'Macs install the newest version from its maker.' : 'PCs install the newest version from the publisher, with winget.' }, 'Always latest')
      : el('span', { class: 'pill', title: 'Your server keeps this installer, and PCs get exactly this version.' }, 'Approved version');
  }
  function targetNames(list) { return list.map((t) => t.name).join(', '); }
  function assignedCell(a) {
    const parts = [];
    if (a.required.length) parts.push(el('div', {}, el('span', { class: 'muted' }, 'Required: '), targetNames(a.required)));
    if (a.available.length) parts.push(el('div', {}, el('span', { class: 'muted' }, 'Available: '), targetNames(a.available)));
    if (a.uninstall?.length) parts.push(el('div', {}, el('span', { class: 'muted' }, 'Uninstall: '), targetNames(a.uninstall)));
    if (a.excluded?.length) parts.push(el('div', {}, el('span', { class: 'muted' }, 'Excluded: '), targetNames(a.excluded)));
    return parts.length ? el('div', { class: 'small' }, ...parts) : el('span', { class: 'muted small' }, 'Not assigned');
  }
  function appStatusCell(c) {
    const total = c.installed + c.failed + c.pending;
    if (!total) return el('span', { class: 'muted small' }, c.removed ? `Removed from ${plural(c.removed, 'PC')}` : 'Not on any PC');
    const seg = (cls, v) => {
      if (!v) return null;
      const x = el('span', { class: `seg ${cls}` });
      x.style.flexGrow = String(v);   // CSP allows CSSOM, not style attributes
      return x;
    };
    const bar = el('div', { class: 'status-bar', role: 'img', 'aria-label': `${c.installed} installed, ${c.pending} pending, ${c.failed} failed` },
      seg('ok', c.installed), seg('wait', c.pending), seg('bad', c.failed));
    const words = [`${c.installed} installed`];
    if (c.pending) words.push(`${c.pending} pending`);
    if (c.failed) words.push(`${c.failed} failed`);
    return el('div', { class: 'status-cell' }, bar, el('span', { class: `small ${c.failed ? 'bad-text' : 'muted'}` }, words.join(' · ')));
  }

  async function loadApps() {
    const data = await api('apps');
    state.apps = data.apps;
    renderApps();
  }

  function renderApps() {
    const apps = state.apps ?? [];
    const t = $('apps-search').value.trim().toLowerCase();
    const counts = { all: apps.length, latest: 0, approved: 0, failed: 0 };
    for (const a of apps) { counts[a.keepsCurrent]++; if (a.counts.failed) counts.failed++; }
    for (const k of Object.keys(counts)) $(`appsc-${k}`).textContent = counts[k] ? String(counts[k]) : '';
    const shown = apps.filter((a) =>
      (appsFilter === 'all' || (appsFilter === 'failed' ? a.counts.failed > 0 : a.keepsCurrent === appsFilter)) &&
      (!t || `${a.name} ${a.publisher ?? ''} ${a.wingetId ?? ''}`.toLowerCase().includes(t)));
    $('apps-list').replaceChildren(...shown.map((a) => clickableRow(el('tr', {},
      el('td', {}, el('div', { class: 'app-cell' }, appIcon(a),
        el('div', {}, el('a', { href: `#app/${a.key}`, class: 'name' }, a.name), a.platform === 'macos' ? el('span', { class: 'pill' }, 'Mac') : null,
          el('div', { class: 'small muted' }, a.publisher ?? a.wingetId ?? '')))),
      el('td', {}, keepsPill(a)),
      el('td', {}, a.version ?? el('span', { class: 'muted' }, a.keepsCurrent === 'latest' ? 'Newest' : '–')),
      el('td', {}, assignedCell(a)),
      el('td', {}, appStatusCell(a.counts))), () => { location.hash = `app/${a.key}`; })));
    $('no-apps').hidden = apps.length > 0;
    $('no-apps-match').hidden = !apps.length || shown.length > 0;
  }

  $('apps-search').addEventListener('input', renderApps);
  $('apps-filter').addEventListener('click', (e) => {
    const b = e.target.closest('button[data-filter]');
    if (!b) return;
    appsFilter = b.dataset.filter;
    $('apps-filter').querySelectorAll('button').forEach((x) => x.setAttribute('aria-selected', String(x === b)));
    renderApps();
  });
  $('apps-upload').addEventListener('click', async () => {
    if (!state.groups.length) { try { state.groups = await api('groups'); } catch { /* shown when signed in */ } }
    $('pkg-new').click();
  });

  // ---------- One app: where it stands on every PC ----------

  let appPage = null;     // { kind, id }
  let appData = null;
  let appTimer = null;
  let appFilter = 'all';

  function renderAppRoute() {
    // The hash is #app/catalog/<winget id> or #app/package/<guid>; a winget ID has dots but no slashes.
    const m = /^#?app\/(catalog|package)\/(.+)$/.exec(location.hash);
    if (!m) { location.hash = 'apps'; return; }
    const next = { kind: m[1], id: decodeURIComponent(m[2]) };
    if (!appPage || appPage.kind !== next.kind || appPage.id !== next.id) { appFilter = 'all'; $('app-search').value = ''; setAppFilterTabs(); appData = null; }
    appPage = next;
    loadAppPage(true);
  }

  function setAppFilterTabs() {
    $('app-filter').querySelectorAll('button').forEach((x) => x.setAttribute('aria-selected', String(x.dataset.filter === appFilter)));
  }

  function appUrl() { return `apps/${appPage.kind}/${encodeURIComponent(appPage.id)}`; }

  async function loadAppPage(first) {
    clearTimeout(appTimer);
    const want = appPage;
    let data;
    try { data = await api(appUrl()); } catch {
      if (first) { toast('That app isn\'t in your list any more.'); location.hash = 'apps'; }
      return;
    }
    if (want !== appPage || $('view-app').hidden) return;
    appData = data;
    renderAppPage();
    rolloutNote('app', data.app.key).then((n) => { if (want === appPage) $('app-rollout').replaceChildren(...(n ? [n] : [])); });
    // While PCs are still getting it, look again every few seconds.
    if (data.devices.some((d) => d.status === 'pending' || d.status === 'working')) appTimer = setTimeout(() => { if (!$('view-app').hidden) loadAppPage(false); }, 5000);
  }

  function appStatusPill(d) {
    const map = {
      installed: ['ok', 'Installed'], failed: ['bad', 'Failed'], pending: ['', 'Pending'], working: ['warn', d.detail?.startsWith('Removing') ? 'Removing' : 'Installing'],
      removed: ['', 'Removed'], 'remove-failed': ['bad', 'Remove failed'],
    };
    const [cls, text] = map[d.status] ?? ['', d.status];
    return el('span', { class: `pill ${cls}`.trim() }, text);
  }

  function renderAppPage() {
    const { app: a, devices } = appData;
    const admin = canAct();
    const isCatalog = a.kind === 'catalog';
    document.title = `${a.name} | DeviceHaven`;
    const crumbs = [el('a', { href: '#overview' }, 'Home'), el('a', { href: '#apps' }, 'Apps'), el('a', { href: '#apps' }, 'All apps'), el('span', {}, a.name)];
    $('crumbs').replaceChildren(...crumbs.flatMap((x, i) => (i ? [el('span', { class: 'sep', 'aria-hidden': 'true' }, '›'), x] : [x])));
    $('app-icon').replaceWith(Object.assign(appIcon(a, 'lg'), { id: 'app-icon' }));
    $('app-name').replaceChildren(a.name, ' ', keepsPill(a));
    $('app-sub').textContent = isCatalog
      ? `${a.publisher ? `${a.publisher} · ` : ''}${a.wingetId} · installs the newest version${a.version ? ` (now ${a.version})` : ''} ${a.platform === 'macos' ? 'from its maker, on Macs' : 'with winget'}`
      : `Version ${a.version} · uploaded ${ago(a.addedAt).toLowerCase()} by ${a.addedBy}`;

    const failed = devices.filter((d) => d.status === 'failed').length;
    const retryAll = async () => {
      const r = await api(`${appUrl()}/retry`, { method: 'POST', body: JSON.stringify({}) });
      toast(r.devices ? `Trying again on ${plural(r.devices, 'PC')}.` : 'Nothing to retry.', r.devices ? 'ok' : undefined);
      loadAppPage(false);
    };
    const btn = (label, ico, onclick, extra = {}) => el('button', { type: 'button', class: 'btn', ...extra, onclick }, icon(ico), label);
    const cmds = [];
    if (isCatalog) {
      if (admin) cmds.push(btn(a.platform === 'macos' ? 'Install on Macs' : 'Install on PCs', 'download', () => openAppJob(null, [a.wingetId])));
      if (admin && failed) cmds.push(btn(`Retry ${plural(failed, 'failed PC')}`, 'rotate-ccw', retryAll));
      if (admin) {
        cmds.push(el('span', { class: 'grow' }));
        cmds.push(btn('Remove from list', 'trash-2', async () => {
          if (!await ask(`Take ${a.name} out of your apps?`, 'It stays installed on PCs that have it.', { ok: 'Remove from list', danger: true })) return;
          await api(`catalog/${encodeURIComponent(a.wingetId)}`, { method: 'DELETE' });
          location.hash = 'apps';
          loadCatalog();
        }, { class: 'btn danger' }));
      }
    } else {
      cmds.push(btn('Package details', 'package', () => showPackage(a.packageId)));
      if (admin && failed) cmds.push(btn(`Retry ${plural(failed, 'failed PC')}`, 'rotate-ccw', retryAll));
      if (admin) {
        cmds.push(btn('Edit settings', 'pencil', async () => {
          if (!state.groups.length) state.groups = await api('groups');
          editPackage((await api(`packages/${a.packageId}`)).package);
        }));
        cmds.push(el('span', { class: 'grow' }));
        cmds.push(btn('Delete', 'trash-2', async () => {
          const p = (await api(`packages/${a.packageId}`)).package;
          if (!await ask(`Delete ${p.name}?`, 'It stays installed on PCs that have it, but you won\'t be able to send it or remove it from here.', { ok: 'Delete package', danger: true })) return;
          await api(`packages/${p.id}`, { method: 'DELETE' });
          location.hash = 'apps';
        }, { class: 'btn danger' }));
      }
    }
    $('app-cmds').replaceChildren(...cmds);
    $('app-cmds').hidden = cmds.length === 0;

    const c = a.counts;
    const stat = (label, value, cls, note) => el('div', { class: 'stat card' },
      el('span', { class: 'label' }, label), el('span', { class: `value ${value && cls ? cls : ''}`.trim() }, String(value)), el('span', { class: 'note' }, note));
    const assigned = [a.required.length ? `Required for ${targetNames(a.required)}` : null, a.available.length ? `Available to ${targetNames(a.available)}` : null,
      a.uninstall?.length ? `Uninstall for ${targetNames(a.uninstall)}` : null].filter(Boolean).join(' · ');
    $('app-stats').replaceChildren(
      stat('Installed', c.installed, 'ok', assigned || 'Not assigned to anyone'),
      stat('Failed', c.failed, 'bad', c.failed ? 'Open a PC below to see why' : ''),
      stat('Pending', c.pending, '', c.pending ? 'PCs pick it up when they check in' : ''),
      stat('Removed', c.removed, '', ''));

    const t = $('app-search').value.trim().toLowerCase();
    const shown = devices.filter((d) =>
      (appFilter === 'all' || (appFilter === 'pending' ? d.status === 'pending' || d.status === 'working' : appFilter === 'failed' ? d.status.endsWith('failed') : d.status === appFilter)) &&
      (!t || `${d.hostname} ${d.user ?? ''}`.toLowerCase().includes(t)));
    $('app-devices').replaceChildren(...shown.map((d) => el('tr', {},
      el('td', {}, el('a', { href: `#device/${d.deviceId}`, class: 'name' }, d.hostname), d.online ? null : el('span', { class: 'small muted' }, ' · offline')),
      el('td', {}, d.user ?? el('span', { class: 'muted' }, '–')),
      el('td', {}, appStatusPill(d)),
      el('td', {}, d.version ?? el('span', { class: 'muted' }, '–')),
      el('td', { class: 'small' }, d.detail ?? ''),
      el('td', { class: 'small muted', title: d.at ? new Date(d.at).toLocaleString() : '' }, d.at ? `${ago(d.at)}${d.by ? ` by ${d.by}` : ''}` : '–'),
      el('td', { class: 'actions-cell' }, admin && d.status === 'failed' ? el('button', { type: 'button', class: 'btn small', onclick: async (e) => {
        e.currentTarget.disabled = true;
        const r = await api(`${appUrl()}/retry`, { method: 'POST', body: JSON.stringify({ deviceIds: [d.deviceId] }) });
        toast(r.devices ? `Trying ${a.name} again on ${d.hostname}.` : 'Nothing to retry.', r.devices ? 'ok' : undefined);
        loadAppPage(false);
      } }, icon('rotate-ccw'), 'Retry now') : null))));
    $('app-none').hidden = devices.length > 0;
    $('app-none-text').textContent = 'Add an assignment above: Required installs it by itself, Available lets people install it from the DeviceHaven app.';
    // The page refreshes itself while PCs are installing; don't redraw under someone picking or typing.
    if (assignFor !== appData.app.key || !$('app-assign-card').contains(document.activeElement)) renderAssignments();
  }

  // ---------- Assignments: Required, Available, Uninstall, Excluded ----------
  const ASSIGN_INTENTS = [
    { key: 'required', title: 'Required', text: 'installs by itself, and again if someone removes it', icon: 'download' },
    { key: 'available', title: 'Available', text: 'shows in the DeviceHaven app on the PC; people install it when they want', icon: 'app-window' },
    { key: 'uninstall', title: 'Uninstall', text: 'removed, and kept off', icon: 'trash-2' },
    { key: 'excluded', title: 'Excluded', text: 'never gets any of the above', icon: 'ban' },
  ];
  const ASSIGN_KIND_ICON = { every: 'layers', group: 'folder', smart: 'filter', device: 'monitor' };
  let assignDraft = null;     // the app's assignments while you change them (null: as saved)
  let assignFor = null;       // the app the draft belongs to
  let assignAdding = null;    // the section with its "add" picker open
  let assignTargets = null;   // groups, smart groups and PCs for the picker

  function savedAssignments(a) {
    return ASSIGN_INTENTS.flatMap((i) => (a[i.key] ?? []).map((t) => ({ intent: i.key, kind: t.kind, target: t.id ?? '', name: t.name, pcs: t.pcs, category: t.category ?? '' })));
  }

  async function loadAssignTargets() {
    if (!assignTargets) {
      const [groups, smart, devices] = await Promise.all([api('groups'), api('smart-groups').catch(() => []), state.devices?.length ? state.devices : api('devices')]);
      assignTargets = { groups, smart, devices };
    }
    return assignTargets;
  }

  // Groups in tree order, each with how deep it is.
  function groupsInOrder(groups) {
    const ids = new Set(groups.map((g) => g.id));
    const out = [];
    const walk = (parent, depth) => groups.filter((g) => (parent === null ? g.parentId == null || !ids.has(g.parentId) : g.parentId === parent))
      .sort((x, y) => (x.sort ?? 0) - (y.sort ?? 0) || x.name.localeCompare(y.name))
      .forEach((g) => { out.push({ g, depth }); walk(g.id, depth + 1); });
    walk(null, 0);
    return out;
  }

  function assignmentsChanged(list) {
    assignDraft = list;
    renderAssignments();
  }

  function renderAssignments() {
    const a = appData.app;
    if (assignFor !== a.key) { assignFor = a.key; assignDraft = null; assignAdding = null; }
    const admin = canAct();
    const list = assignDraft ?? savedAssignments(a);
    // Macs don't have the DeviceHaven app yet, so there's nowhere for people to pick an available one.
    const sections = ASSIGN_INTENTS.filter((i) => i.key !== 'available' || a.platform !== 'macos').map((i) => {
      const rows = list.filter((x) => x.intent === i.key);
      const body = rows.length ? el('table', {}, el('tbody', {}, ...rows.map((x) => el('tr', {},
        el('td', {}, el('span', { class: 'who-in' }, icon(ASSIGN_KIND_ICON[x.kind] ?? 'monitor'), x.name)),
        el('td', { class: 'muted small' }, x.pcs == null ? 'New: saved when you click Save' : x.kind === 'device' ? '1 PC' : plural(x.pcs, 'PC')),
        i.key === 'available' ? el('td', {}, admin ? (() => {
          const input = el('input', { type: 'text', class: 'cat', maxlength: '40', value: x.category ?? '', placeholder: 'Category on the PC (optional)', 'aria-label': `Category for ${x.name}` });
          input.addEventListener('input', () => {
            if (!assignDraft) { assignDraft = list; }
            x.category = input.value;
            renderAssignActions();
          });
          return input;
        })() : el('span', { class: 'small muted' }, x.category || '')) : el('td', {}),
        el('td', { class: 'x' }, admin ? el('button', { type: 'button', class: 'btn icon', title: `Remove ${x.name}`, 'aria-label': `Remove ${x.name}`,
          onclick: () => assignmentsChanged(list.filter((y) => y !== x)) }, icon('x')) : null)))))
        : el('div', { class: 'none' }, 'None');
      return el('div', { class: 'assign-sec', 'data-intent': i.key }, el('h3', {}, icon(i.icon), i.title, el('span', { class: 'muted' }, ` ${i.text}`)), body,
        admin ? assignAddRow(i.key, list) : null);
    });
    $('app-assign').replaceChildren(...sections);
    renderAssignActions();
  }

  function renderAssignActions() {
    const dirty = assignDraft !== null;
    $('app-assign-actions').replaceChildren(...(dirty ? [
      el('button', { type: 'button', class: 'btn', onclick: () => { assignDraft = null; assignAdding = null; renderAssignments(); } }, 'Discard changes'),
      el('button', { type: 'button', class: 'btn primary', id: 'app-assign-save', onclick: saveAssignments }, icon('check'), 'Save assignments'),
    ] : []));
  }

  function assignAddRow(intent, list) {
    if (assignAdding !== intent) {
      return el('div', { class: 'assign-add' }, el('button', { type: 'button', class: 'link-btn add-link', onclick: async () => {
        await loadAssignTargets();
        assignAdding = intent;
        renderAssignments();
        document.querySelector(`.assign-sec[data-intent="${intent}"] select`)?.focus();
      } }, icon('plus'), 'Add group, smart group or PC'));
    }
    const t = assignTargets;
    const scoped = !!state.me?.groups;
    const used = new Set(list.map((x) => `${x.kind}:${x.target}`));
    const opt = (value, label) => el('option', { value, disabled: used.has(value) ? '' : null }, label + (used.has(value) ? ' (already assigned)' : ''));
    const pick = el('select', { 'aria-label': 'Who to assign it to' },
      el('option', { value: '' }, 'Pick a group, smart group or PC…'),
      scoped ? null : el('optgroup', { label: 'Everyone' }, opt('every:', 'Every PC')),
      t.groups.length ? el('optgroup', { label: 'Groups (with the groups inside them)' }, ...groupsInOrder(t.groups).map(({ g, depth }) => opt(`group:${g.id}`, `${'\u00a0\u00a0\u00a0'.repeat(depth)}${g.name}`))) : null,
      !scoped && t.smart.length ? el('optgroup', { label: 'Smart groups' }, ...t.smart.map((g) => opt(`smart:${g.id}`, g.name))) : null,
      t.devices.length ? el('optgroup', { label: 'PCs' }, ...[...t.devices].sort((x, y) => x.hostname.localeCompare(y.hostname)).map((d) => opt(`device:${d.id}`, d.hostname))) : null);
    const add = () => {
      if (!pick.value) { pick.focus(); return; }
      const [kind, target] = [pick.value.slice(0, pick.value.indexOf(':')), pick.value.slice(pick.value.indexOf(':') + 1)];
      const name = pick.selectedOptions[0].textContent.trim();
      assignAdding = null;
      assignmentsChanged([...list, { intent, kind, target, name, pcs: null, category: '' }]);
    };
    pick.addEventListener('keydown', (e) => { if (e.key === 'Enter') { e.preventDefault(); add(); } });
    return el('div', { class: 'assign-add' }, pick,
      el('button', { type: 'button', class: 'btn primary', onclick: add }, 'Add'),
      el('button', { type: 'button', class: 'btn', onclick: () => { assignAdding = null; renderAssignments(); } }, 'Cancel'));
  }

  async function saveAssignments() {
    const list = assignDraft ?? [];
    const save = $('app-assign-save');
    if (save) save.disabled = true;
    try {
      const r = await api(`${appUrl()}/assignments`, { method: 'PUT', body: JSON.stringify({
        assignments: list.map((x) => ({ intent: x.intent, kind: x.kind, target: x.target, category: x.category?.trim() || null })) }) });
      assignDraft = null;
      assignAdding = null;
      toast('Assignments saved. PCs pick up the change at their next check-in.', 'ok');
      if (r?.app) appData.app = r.app;
      loadAppPage(false);
    } catch {
      if (save) save.disabled = false;
    }
  }

  $('app-search').addEventListener('input', () => { if (appData) renderAppPage(); });
  $('app-filter').addEventListener('click', (e) => {
    const b = e.target.closest('button[data-filter]');
    if (!b) return;
    appFilter = b.dataset.filter;
    setAppFilterTabs();
    if (appData) renderAppPage();
  });

  async function openAppJob(ids = null, appIds = []) {
    if (!state.catalog) await loadCatalog();
    if (!state.catalog.apps.length) { toast('Add apps to the catalog first.'); location.hash = 'apps'; return; }
    $('appjob-apps').querySelectorAll('input').forEach((b) => { b.checked = appIds.includes(b.value); });
    await pcCheckboxes('appjob-pcs', ids);
    openDrawer($('appjob-form'), 'Install or remove apps');
  }
  $('appjob-open').addEventListener('click', () => openAppJob());
  // ---------- The app library: type a name, see how it installs, add it ----------

  // A search box with a drop-down of matching apps. onPick(app) gets { id, name, version }.
  function librarySearch(input, list, onPick, status = null) {
    let timer = null;
    let seq = 0;
    let items = [];
    let active = -1;
    const close = () => { list.hidden = true; input.setAttribute('aria-expanded', 'false'); active = -1; };
    const choose = (a) => { close(); onPick(a); };
    const mark = () => [...list.children].forEach((li, n) => li.setAttribute('aria-selected', String(n === active)));
    const run = async () => {
      const q = input.value.trim();
      if (q.length < 2) { close(); return; }
      const mine = ++seq;
      if (status) status.textContent = 'Searching…';
      let data;
      try { data = await api(`library?q=${encodeURIComponent(q)}${lb.platform === 'macos' && list.id === 'lib-results' ? '&platform=macos' : ''}`); } catch { return; }
      if (mine !== seq) return;
      items = data.results;
      if (status) status.textContent = data.problem ? `${data.problem} Searching your catalog and the popular apps instead.`
        : items.length ? `${plural(items.length, 'match', 'matches')}. Pick one to see how it installs.` : `Nothing called "${q}". Try fewer letters, or the maker's name.`;
      list.replaceChildren(...items.map((a, n) => {
        const li = el('li', { role: 'option', id: `${list.id}-${n}` },
          el('span', {}, a.name, a.inCatalog ? el('span', { class: 'meta' }, ' · in your catalog') : null),
          el('span', { class: 'meta' }, [a.version, a.id].filter(Boolean).join(' · ')));
        li.addEventListener('mousedown', (e) => { e.preventDefault(); choose(a); });
        return li;
      }));
      list.hidden = items.length === 0;
      input.setAttribute('aria-expanded', String(!list.hidden));
      active = -1;
    };
    input.addEventListener('input', () => { clearTimeout(timer); timer = setTimeout(run, 250); });
    input.addEventListener('keydown', (e) => {
      if (list.hidden) return;
      if (e.key === 'ArrowDown') { active = Math.min(items.length - 1, active + 1); mark(); e.preventDefault(); }
      else if (e.key === 'ArrowUp') { active = Math.max(0, active - 1); mark(); e.preventDefault(); }
      else if (e.key === 'Enter' && active >= 0) { choose(items[active]); e.preventDefault(); }
      else if (e.key === 'Escape') close();
    });
    input.addEventListener('blur', () => setTimeout(close, 150));
  }

  let libraryApp = null;
  const fileLabel = (name) => { try { return decodeURIComponent(name); } catch { return name; } };
  const libKeep = () => document.querySelector('input[name="lib-keep"]:checked')?.value ?? 'latest';
  function libKeepChanged() {
    const approved = libKeep() === 'approved';
    $('lib-latest-opts').hidden = approved;
    $('lib-approved-opts').hidden = !approved;
    const a = libraryApp;
    const plan = a?.package;
    $('lib-download').replaceChildren(approved && plan ? el('a', { href: plan.url, target: '_blank', rel: 'noopener' }, fileLabel(plan.fileName)) : document.createTextNode(isMacApp(a?.id) ? 'Each Mac downloads it from its maker' : 'Each PC downloads it from the publisher, with winget'));
    $('lib-latest-text').textContent = isMacApp(a?.id) ? 'Macs install the newest version straight from its maker. Later versions follow the Apps tab of each Mac\'s update ring.'
      : 'PCs install the newest version straight from the publisher, with winget, and stay up to date. Nothing is stored on your server.';
    $('lib-type').textContent = plan ? `${plan.installerType.toUpperCase()} (${plan.architecture})` : isMacApp(a?.id) ? 'With Apple\'s own installer' : '–';
    $('lib-switches').textContent = approved && plan ? (plan.kind === 'msi' ? `/qn /norestart${plan.installArgs ? ` ${plan.installArgs}` : ''}` : plan.installArgs ?? '–') : isMacApp(a?.id) ? 'Silent' : 'Silent, set by winget';
    $('lib-detect').textContent = approved && plan ? (plan.detectName ? `Installed programs list: "${plan.detectName}"` : 'Installed programs list, by name') : isMacApp(a?.id) ? 'By its name in the Applications folder' : 'winget checks it is installed';
    $('lib-note').textContent = approved && plan ? plan.switchesNote : a?.note ?? '';
    $('lib-latest-opts').hidden = approved || isMacApp(a?.id);   // nowhere for people to pick it on a Mac yet
    $('lib-add').disabled = !approved && a?.inCatalog;
  }
  document.querySelectorAll('input[name="lib-keep"]').forEach((r) => r.addEventListener('change', libKeepChanged));

  async function showLibraryApp(id) {
    $('lib-card').hidden = true;
    $('lib-status').textContent = 'Reading how it installs…';
    let app;
    try { app = await api(`library/app?id=${encodeURIComponent(id)}`); } catch (err) { $('lib-status').textContent = err.message; return; }
    libraryApp = app;
    $('lib-status').textContent = '';
    $('lib-icon').replaceWith(Object.assign(appIcon(app), { id: 'lib-icon' }));
    $('lib-title').textContent = `${app.name} ${app.version}`;
    $('lib-about').textContent = [app.publisher ?? app.id, app.description].filter(Boolean).join(' · ');
    $('lib-managed').hidden = !app.inCatalog;
    $('lib-managed').replaceChildren('You already manage it as Always the latest. ', el('a', { href: `#app/catalog/${app.id}` }, 'Open it'));
    const plan = app.package;
    const approvedBox = document.querySelector('input[name="lib-keep"][value="approved"]');
    approvedBox.disabled = !plan;
    $('lib-keep-approved').classList.toggle('disabled', !plan);
    $('lib-approved-text').textContent = plan
      ? `Your server downloads ${fileLabel(plan.fileName)}, checks its fingerprint and keeps it. PCs get exactly version ${app.version} until you approve a newer one.`
      : `Not possible for this app: ${app.whyNoPackage ?? 'there is no installer the server can keep.'}`;
    document.querySelector(`input[name="lib-keep"][value="${app.inCatalog && plan ? 'approved' : 'latest'}"]`).checked = true;
    $('cat-self').checked = false;
    if (!state.groups.length) { try { state.groups = await api('groups'); } catch { /* signed out */ } }
    $('lib-groups').replaceChildren(...state.groups.map((g) => el('label', {}, el('input', { type: 'checkbox', value: g.id }), g.name)));
    $('lib-progress').hidden = true;
    $('lib-progress-text').hidden = true;
    libKeepChanged();
    $('lib-card').hidden = false;
  }

  function openLibrary(title = 'Add an app', id = null) {
    $('lib-q').value = '';
    $('lib-card').hidden = true;
    $('lib-status').textContent = lb.platform === 'macos' ? "From Homebrew's public list of about 3,900 Mac apps, updated daily." : "From winget's public list of about 16,000 Windows apps, updated daily.";
    $('lib-popular').hidden = $('lib-by-id').hidden = lb.platform === 'macos';
    openDrawer($('catalog-drawer'), title);
    if (id) showLibraryApp(id); else setTimeout(() => $('lib-q').focus(), 50);
  }
  librarySearch($('lib-q'), $('lib-results'), (a) => { $('lib-q').value = a.name; showLibraryApp(a.id); }, $('lib-status'));
  // These two are about Windows apps; Mac apps are added from the library page.
  const openWindowsLibrary = (title) => { $('lb-platform').querySelector('[data-platform=windows]').click(); openLibrary(title); };
  $('cat-add').addEventListener('click', () => openLibrary());
  $('pkg-library').addEventListener('click', () => openWindowsLibrary('Create a package from the app library'));

  $('lib-add').addEventListener('click', async () => {
    const a = libraryApp;
    $('lib-add').disabled = true;
    try {
      if (libKeep() === 'latest') {
        await api('catalog', { method: 'POST', body: JSON.stringify({ id: a.id, name: a.name, publisher: a.publisher, selfService: $('cat-self').checked }) });
        toast(`Added ${a.name}. ${isMacApp(a.id) ? 'Macs' : 'PCs'} will always get the newest version.`, 'ok');
        closeDrawer();
        location.hash = `app/catalog/${a.id}`;
        loadCatalog();
        return;
      }
      const groupIds = [...$('lib-groups').querySelectorAll('input:checked')].map((b) => Number(b.value));
      let job = await api('library/package', { method: 'POST', body: JSON.stringify({ id: a.id, groupIds }) });
      $('lib-progress').hidden = false;
      $('lib-progress-text').hidden = false;
      $('lib-progress-text').className = 'small';
      while (job.status === 'downloading') {
        $('lib-progress').max = job.total || 1;
        $('lib-progress').value = job.total ? job.received : 0;
        $('lib-progress-text').textContent = `Downloading ${a.name}: ${bytes(job.received)}${job.total ? ` of ${bytes(job.total)}` : ''}`;
        await new Promise((r) => setTimeout(r, 1000));
        job = await api(`library/jobs/${job.id}`);
      }
      if (job.status === 'done') {
        toast(`Added ${a.name} ${a.version}. PCs get exactly this version.`, 'ok');
        closeDrawer();
        if (job.packageId) location.hash = `app/package/${job.packageId}`;
        if (typeof loadPackages === 'function') loadPackages();
      } else {
        $('lib-progress-text').textContent = job.message ?? 'It failed.';
        $('lib-progress-text').className = 'small bad';
      }
    } finally { $('lib-add').disabled = false; }
  });

  // ---------- App library: browse by category and publisher ----------

  const lb = { platform: 'windows', category: '', publisher: '', q: '', skip: 0, apps: [], seq: 0, publishersLoaded: false };
  async function loadLibraryBrowse(more = false) {
    if (!more) { lb.skip = 0; lb.apps = []; }
    const mine = ++lb.seq;
    $('lb-status').textContent = more ? '' : 'Loading…';
    const q = new URLSearchParams({ skip: String(lb.skip), take: '50' });
    if (lb.platform !== 'windows') q.set('platform', lb.platform);
    if (lb.category) q.set('category', lb.category);
    if (lb.publisher) q.set('publisher', lb.publisher);
    if (lb.q) q.set('q', lb.q);
    let data;
    try { data = await api(`library/browse?${q}`); } catch (err) { $('lb-status').textContent = err.message; return; }
    if (mine !== lb.seq) return;
    lb.apps = lb.apps.concat(data.apps);
    lb.skip = lb.apps.length;
    const all = { key: '', name: 'All apps', count: null };
    $('lb-cats').replaceChildren(...[all, ...data.categories.filter((c) => c.count > 0 || c.key === lb.category)].map((c) => el('button', {
      type: 'button', class: c.key === lb.category ? 'active' : '', 'aria-current': c.key === lb.category ? 'true' : 'false',
      onclick: () => { lb.category = c.key; loadLibraryBrowse(); },
    }, el('span', {}, c.name), c.count == null ? null : el('span', { class: 'count' }, String(c.count)))));
    $('lb-status').textContent = data.problem ? data.problem
      : `${plural(data.total, 'app')}${lb.q ? ` matching "${lb.q}"` : ''}${data.updatedAt ? ` · list updated ${ago(data.updatedAt).toLowerCase()}` : ''}`;
    const catName = Object.fromEntries(data.categories.map((c) => [c.key, c.name]));
    $('lb-list').replaceChildren(...lb.apps.map((a) => el('tr', {},
      el('td', {}, el('div', { class: 'app-cell' }, appIcon(a),
        el('div', {}, el('span', { class: 'name' }, a.name), el('div', { class: 'small muted' },
          el('button', { type: 'button', class: 'linklike', title: `Only apps from ${a.publisher}`, onclick: () => { lb.publisher = a.publisher; ensurePublisher(a.publisher); $('lb-pub').value = a.publisher; loadLibraryBrowse(); } }, a.publisher),
          `${a.publisher ? ' · ' : ''}${a.id}`)))),
      el('td', { class: 'ver', title: a.version }, a.version),
      el('td', { class: 'small muted' }, a.categories.map((k) => catName[k]).filter(Boolean).slice(0, 2).join(', ') || '–'),
      el('td', { class: 'actions-cell' }, a.managed
        ? el('a', { class: 'btn small', href: `#app/${a.managed}` }, icon('check'), 'Managed')
        : canAct() ? el('button', { type: 'button', class: 'btn small primary', onclick: () => openLibrary(`Add ${a.name}`, a.id) }, icon('plus'), 'Add') : null))));
    $('lb-none').hidden = lb.apps.length > 0;
    $('lb-more-row').hidden = lb.apps.length >= data.total;
    $('lb-more').textContent = `Show more (${data.total - lb.apps.length} left)`;
    if (!lb.publishersLoaded) loadPublishers();
  }
  function ensurePublisher(name) {
    if (![...$('lb-pub').options].some((o) => o.value === name)) $('lb-pub').append(el('option', { value: name }, name));
  }
  async function loadPublishers() {
    lb.publishersLoaded = true;
    try {
      const data = await api(`library/publishers${lb.platform === 'macos' ? '?platform=macos' : ''}`);
      $('lb-pub').replaceChildren(el('option', { value: '' }, 'All publishers'),
        ...data.publishers.map((p) => el('option', { value: p.name }, `${p.name} (${p.count})`)));
      if (lb.publisher) { ensurePublisher(lb.publisher); $('lb-pub').value = lb.publisher; }
    } catch { lb.publishersLoaded = false; }
  }
  const LIBRARY_ABOUT = {
    windows: ['About 16,000 Windows apps from winget\'s public list, updated daily.', 'Search 16,000 apps by name or publisher'],
    macos: ['About 3,900 Mac apps from Homebrew\'s public list, updated daily. Macs don\'t need Homebrew: each one downloads the app from its maker.', 'Search 3,900 Mac apps by name or website'],
  };
  $('lb-platform').addEventListener('click', (e) => {
    const b = e.target.closest('button[data-platform]');
    if (!b || b.dataset.platform === lb.platform) return;
    Object.assign(lb, { platform: b.dataset.platform, category: '', publisher: '', publishersLoaded: false });
    $('lb-platform').querySelectorAll('button').forEach((x) => x.setAttribute('aria-selected', String(x === b)));
    [$('lb-about').textContent, $('lb-q').placeholder] = LIBRARY_ABOUT[lb.platform];
    loadLibraryBrowse();
  });
  let lbTimer = null;
  $('lb-q').addEventListener('input', () => { clearTimeout(lbTimer); lbTimer = setTimeout(() => { lb.q = $('lb-q').value.trim(); loadLibraryBrowse(); }, 250); });
  $('lb-pub').addEventListener('change', () => { lb.publisher = $('lb-pub').value; loadLibraryBrowse(); });
  $('lb-more').addEventListener('click', () => loadLibraryBrowse(true));

  $('catalog-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    await api('catalog', { method: 'POST', body: JSON.stringify({ id: $('cat-id').value.trim(), name: $('cat-name').value.trim() || null, selfService: $('cat-self').checked }) });
    toast(`Added ${$('cat-name').value.trim() || $('cat-id').value.trim()}.`, 'ok');
    $('cat-id').value = ''; $('cat-name').value = '';
    loadCatalog();
  });

  $('appjob-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const uninstall = e.submitter?.dataset.action === 'uninstall';
    const appIds = [...$('appjob-apps').querySelectorAll('input:checked')].map((b) => b.value);
    if (appIds.length === 0) { showNotice('Pick at least one app.'); return; }
    const deviceIds = chosenDevices('appjob-pcs');
    if (deviceIds && deviceIds.length === 0) { showNotice('Pick at least one PC.'); return; }
    if (uninstall && !await ask(`Remove ${plural(appIds.length, 'app')} from ${deviceIds ? plural(deviceIds.length, 'PC') : 'every PC'}?`, 'Users get a notification when it\'s done.', { ok: 'Remove', danger: true })) return;
    const r = await api('catalog/jobs', { method: 'POST', body: JSON.stringify({ appIds, deviceIds, uninstall }) });
    closeDrawer();
    toast(`${uninstall ? 'Removing' : 'Installing'} on ${plural(r.devices, 'PC')}. Users get a notification when it's done.`, 'ok');
  });

  // ---------- Imaging ----------

  let imaging = null;
  let editingImage = null;
  let imagingTimer = null;

  const gb = (n) => `${(n / 1073741824).toFixed(1)} GB`;

  function imageStatus(i) {
    if (i.status === 'building' || i.status === 'inspecting') {
      return el('div', {}, `${i.step ?? 'Working'}… ${i.percent}%`, el('progress', { class: 'bar', max: 100, value: i.percent }));
    }
    if (i.status === 'failed') return el('span', { class: 'warn', title: i.message ?? '' }, `Failed: ${i.message ?? ''}`);
    if (i.status === 'ready') return el('span', {}, i.settingsChangedSinceBuild ? 'Ready (settings changed since; build again)' : 'Ready');
    return el('span', { class: 'muted' }, 'Not built yet');
  }

  // ---------- Imaging: its own area. The Overview, and which part of the page each menu item shows ----------

  const IMAGING_PAGES = {
    imaging: ['Imaging overview', 'Can you image a PC right now, and how are the ones installing doing?'],
    images: ['Images', 'Windows set up your way: edition, drivers, updates, apps and settings. Built once on a PC with the agent, then installed on as many PCs as you like.'],
    netboot: ['Network boot', 'PCs that start from the network (usually F12 at power-on) install an image from this server. Nothing happens to a PC until you approve it, unless it is pre-staged with an image.'],
    usbdrives: ['USB drives', 'Two kinds of USB drive. Pick by where the PC is.'],
    prestaged: ['Pre-staged PCs', 'PCs you know are coming, by serial number or network address. When one starts, it gets this name, group and image. Like Windows Autopilot, without a Microsoft account.'],
    installs: ['Installs', 'Every install from its first network start to its last step, with what it\'s doing now.'],
    netstarts: ['Network starts', 'Every PC that asked this server for its boot files, and how far it got. Start here when a PC can\'t start from the network.'],
    isos: ['Windows ISOs', 'Windows from Microsoft, to make images and Windows PE from.'],
    drivers: ['Drivers', 'Driver packs from PC makers, added to images, or to each PC for its model as it installs.'],
    winupdates: ['Windows updates', 'Update files to add to images. Images can also fetch the newest one from Microsoft by themselves.'],
    imagefiles: ['Files for images', 'Wallpapers, and files or folders to copy onto every PC.'],
    refpcs: ['Reference PCs', 'PCs set up by hand and captured, to make images from.'],
  };
  let imagingNet = null;

  function showImagingPage(view) {
    const [title, sub] = IMAGING_PAGES[view];
    $('img-title').textContent = title;
    $('img-sub').textContent = sub;
    $('view-imaging').querySelectorAll('[data-img]').forEach((n) => n.classList.toggle('img-off', !n.dataset.img.split(' ').includes(view)));
    if (view === 'netboot') drawNetPage();
    if (view === 'drivers') loadDrivers();
  }

  /** The Patch Tuesday that images should include by now: this month's second Tuesday once it has passed. */
  function lastPatchTuesday(now = new Date()) {
    const second = (y, m) => { const d = new Date(y, m, 1); d.setDate(1 + ((9 - d.getDay()) % 7) + 7); return d; };
    const t = second(now.getFullYear(), now.getMonth());
    return t <= now ? t : second(now.getFullYear(), now.getMonth() - 1);
  }

  /** Why an image needs building again, in words, or null when it doesn't. */
  function imageAttention(i, patch = lastPatchTuesday()) {
    if (i.status === 'building' || i.status === 'inspecting') return null;
    if (i.status === 'failed') return { level: 'bad', title: `${i.name}: the last build failed`, sub: (i.message ?? 'See the build log.').replace(/ \[[0-9a-f]{8}\]$/, '') };
    if (!i.builtAt) return { level: 'warn', title: `${i.name} isn't built yet`, sub: 'Build it on a PC with the agent before installing it.' };
    if (new Date(i.builtAt) < patch) return { level: 'warn', title: `${i.name} is from ${monthDay(i.builtAt)}`, sub: `Built before this month's Windows update (Patch Tuesday, ${monthDay(patch.toISOString())}). New PCs would spend their first hour updating.` };
    if (i.settingsChangedSinceBuild) return { level: 'warn', title: `${i.name} has changes not built yet`, sub: 'Settings inside Windows take effect at the next build.' };
    return null;
  }

  function readyItem(level, title, sub, link) {
    const ic = { ok: 'circle-check', warn: 'triangle-alert', bad: 'circle-x', wait: 'circle-dashed' }[level];
    return el('li', { class: `ready ${level}` }, icon(ic), el('div', {}, el('strong', {}, title), sub ? el('span', { class: 'muted small' }, sub) : null),
      link ? el('a', { href: link[1], class: 'small' }, link[0]) : null);
  }

  /** The USB drives page: the full installer to download for an image, and every image's full installer with its build. */
  function renderUsbImages() {
    const built = imaging.images.filter((i) => i.builtVersion > 0);
    const size = (i) => (i.files ?? []).reduce((n, f) => n + (f.sizeBytes ?? 0), 0);
    const downloads = imaging.usbDownloads ?? {};
    const patch = lastPatchTuesday();
    const status = (i) => {
      if (i.status === 'building' || i.status === 'inspecting') return el('span', { class: 'pill live' }, icon('refresh-cw', 'sm'), `Building · ${i.percent}%`);
      if (!i.builtVersion) return el('span', { class: 'pill' }, 'Not built yet');
      if (i.status === 'failed') return el('span', { class: 'pill bad', title: i.message ?? '' }, icon('x', 'sm'), 'Last build failed');
      if (i.builtAt && new Date(i.builtAt) < patch) return el('span', { class: 'pill warn' }, icon('triangle-alert', 'sm'), `Missing ${patch.toLocaleDateString([], { month: 'short' })} update`);
      return el('span', { class: 'pill ok' }, icon('check', 'sm'), `Ready${size(i) ? ` · ${bytes(size(i))}` : ''}`);
    };
    $('usb-images').replaceChildren(...imaging.images.map((i) => {
      const d = downloads[i.name];
      const build = i.activeVersion || i.builtVersion;
      return el('tr', {},
        el('td', { class: 'name' }, el('a', { href: `#image/${i.id}` }, i.name), el('span', { class: 'sub-line' }, i.editionName)),
        el('td', {}, status(i)),
        el('td', {}, build ? `Build ${build}${i.builtAt ? ` · ${monthDay(i.builtAt)}` : ''}` : '–'),
        el('td', {}, d ? `${monthDay(d.at)} by ${d.actor}` : el('span', { class: 'muted' }, '–')),
        el('td', { class: 'actions-cell' }, build ? el('a', { class: 'btn small', href: `/api/admin/imaging/images/${i.id}/usb`, 'aria-label': `Download the full installer for ${i.name}` }, icon('download'), 'Download') : null));
    }));
    $('usb-none').hidden = imaging.images.length > 0;
    // The picker at the top: built images with their build.
    const pick = $('usb-image');
    const was = pick.value;
    pick.replaceChildren(...(built.length ? built.map((i) => el('option', { value: i.id }, `${i.name} · build ${i.activeVersion || i.builtVersion}`))
      : [el('option', { value: '' }, 'Build an image first')]));
    if (built.some((i) => i.id === was)) pick.value = was;
    pick.disabled = !built.length;
    usbPicked();
  }

  function usbPicked() {
    const i = imaging?.images.find((x) => x.id === $('usb-image').value);
    const total = i ? (i.files ?? []).reduce((n, f) => n + (f.sizeBytes ?? 0), 0) : 0;
    $('usb-size').textContent = total ? `Download is about ${bytes(total)}` : 'A download of several GB for each image';
    const days = i?.settings?.setup?.enrollDays;
    $('usb-days').textContent = i && i.settings?.setup?.enroll === false ? 'PCs installed from it don\'t enrol (Join and enrol tab)'
      : days ? `Its enrolment code lasts ${plural(days, 'day')} (Join and enrol tab)` : 'Its enrolment code lasts as long as the image says (Join and enrol tab)';
    $('usb-download').href = i ? `/api/admin/imaging/images/${i.id}/usb` : '#';
    $('usb-download').classList.toggle('disabled', !i);
  }
  $('usb-image').addEventListener('change', usbPicked);
  $('usb-download').addEventListener('click', (e) => {
    if (!$('usb-image').value) { e.preventDefault(); return; }
    toast('Downloading the full installer. It takes a while: it is several GB.', 'ok');
  });
  $('usb-howto').addEventListener('click', () => openDrawer($('usb-howto-form'), 'Copy a full installer to a USB drive'));

  function renderImagingOverview() {
    if (!imaging) return;
    const installs = imagingInstalls ?? [];
    const net = imagingNet;
    const now = Date.now();
    const running = installs.filter((x) => x.status === 'installing');
    const stopped = installs.filter((x) => x.status === 'failed' || x.status === 'stalled').length;
    const waiting = installs.filter((x) => x.status === 'waiting').length;
    const doneWeek = installs.filter((x) => x.status === 'done' && now - new Date(x.finishedAt) < 7 * 864e5).length;
    const patch = lastPatchTuesday();
    const attention = imaging.images.map((i) => imageAttention(i, patch)).filter(Boolean);
    const stat = (value, cls, label, link, href) => el(href && value ? 'a' : 'div', { class: 'card stat', href: value ? href : null },
      el('div', { class: `value ${value ? cls : ''}` }, String(value)), el('div', { class: 'note' }, label), value && link ? el('div', { class: 'note link' }, link) : null);
    $('img-stats').replaceChildren(
      stat(running.length, '', 'Installing now', 'Watch them', '#installs'),
      stat(doneWeek, 'ok', 'Installed in the last 7 days', 'Installs', '#installs'),
      stat(stopped, 'bad', 'Stopped on a step', 'Fix it', '#installs'),
      stat(waiting, 'warn', 'PCs waiting for you at network start', 'Approve', '#netboot'),
      stat(attention.length, 'warn', attention.length === 1 ? 'Image to build again' : 'Images to build again', 'Images', '#images'));

    const rows = running.map((x) => clickableRow(el('tr', {},
      el('td', { class: 'name' }, el('a', { href: `#install/${x.id}` }, installName(x)), el('span', { class: 'sub-line' }, [pcModel(x), installHow(x)].filter(Boolean).join(' · '))),
      el('td', {}, x.imageName ?? ''),
      el('td', { class: 'stage-cell' }, stageBar(x), installLine(x)),
      el('td', {}, ago(x.startedAt))), () => { location.hash = `install/${x.id}`; }));
    $('img-now').replaceChildren(...rows);
    $('img-now-none').hidden = rows.length > 0;
    const recent = installs.filter((x) => x.status === 'done').slice(0, 5);
    $('img-recent').replaceChildren(...recent.map((x) => clickableRow(el('tr', {},
      el('td', { class: 'name' }, el('a', { href: `#install/${x.id}` }, installName(x))),
      el('td', {}, x.imageName ?? ''),
      el('td', {}, installTook(x)),
      el('td', {}, ago(x.finishedAt))), () => { location.hash = `install/${x.id}`; })));
    $('img-recent-none').hidden = recent.length > 0;

    // Ready to install? Each thing an install needs, checked.
    const items = [];
    if (net) {
      const pe = net.bootSources.find((b) => b.id === net.settings.bootSourceId) ?? net.bootSources[0];
      if (net.bootProblem) items.push(readyItem('bad', 'Network installs can\'t start PCs', net.bootProblem, ['Network boot', '#netboot']));
      else if (net.problem) items.push(readyItem('bad', 'Network boot isn\'t running', net.problem, ['Network boot', '#netboot']));
      else if (!net.settings.enabled) items.push(readyItem('wait', 'Network boot is off', 'Turn it on to install PCs from the network (F12). USB drives work without it.', ['Network boot', '#netboot']));
      else if (pe && pe.status.state !== 'ready') items.push(readyItem(pe.status.state === 'preparing' ? 'wait' : 'bad', `Windows PE from ${pe.name}: ${pe.status.state === 'preparing' ? 'getting ready' : 'not ready'}`, pe.status.message ?? 'Usually a minute or two after the ISO is added.', ['Network boot', '#netboot']));
      else items.push(readyItem('ok', 'Network boot is on', `Windows PE from ${pe?.name ?? 'your ISO'}.`, ['Network boot', '#netboot']));
      if (net.settings.enabled) {
        const attempts = net.attempts ?? [];
        const good = attempts.find((a) => a.state === 'ok');
        const bad = attempts.find((a) => a.state === 'stopped');
        if (good) items.push(readyItem('ok', 'Your router sends PCs here', `${good.ip} got its boot files ${ago(good.lastSeen)}.`, ['Network starts', '#netstarts']));
        else if (bad) items.push(readyItem('warn', 'A PC started from the network but stopped', bad.advice ?? bad.stage, ['Network starts', '#netstarts']));
        else items.push(readyItem('wait', 'No PC has started from the network in the last day', `Your router's Network Boot settings: server ${net.addresses[0] ?? 'this server'}, file ${net.routerFile}.`, ['Network boot', '#netboot']));
      }
    }
    const builders = imaging.builders.filter((b) => b.scriptsAllowed !== false);
    const live = builders.filter((b) => b.live);
    if (live.length) items.push(readyItem('ok', live.length === 1 ? `${live[0].hostname} can build images` : `${live.length} PCs can build images`, `Online now: ${live.map((b) => b.hostname).slice(0, 4).join(', ')}.`));
    else if (builders.length) items.push(readyItem('warn', 'No PC that builds images is online', `Images build on a Windows PC with the agent. ${builders.slice(0, 3).map((b) => b.hostname).join(', ')} ${builders.length === 1 ? 'is' : 'are'} offline.`));
    else items.push(readyItem('bad', 'No PC can build images', 'Images build on a Windows PC with the agent. Enrol one first.', ['Enrolment', '#add']));
    if (!imaging.sources.length) items.push(readyItem('bad', 'No Windows ISO yet', 'Upload one from Microsoft to make images and Windows PE from.', ['Windows ISOs', '#isos']));
    const built = imaging.images.filter((i) => i.builtVersion > 0);
    if (!built.length) items.push(readyItem('warn', 'No image built yet', 'Make an image, then build it.', ['Images', '#images']));
    attention.slice(0, 3).forEach((a) => items.push(readyItem(a.level, a.title, a.sub, ['Images', '#images'])));
    if (built.length && !attention.length) items.push(readyItem('ok', 'Images are up to date', `${plural(built.length, 'image')} built since this month's Windows update, with nothing waiting to build.`));
    const free = imaging.freeBytes;
    items.push(readyItem(free < 30 * 1073741824 ? 'bad' : free < 80 * 1073741824 ? 'warn' : 'ok', 'Server storage', `${gb(free)} free. ISOs, images and drivers need room; an image is usually 5 to 8 GB a build.`, ['Windows ISOs', '#isos']));
    $('img-ready').replaceChildren(...items);
  }

  async function loadImaging() {
    imaging = await api('imaging');
    if (!state.groups.length) state.groups = await api('groups');
    const admin = isFullAdmin();
    $('iso-space').textContent = `${gb(imaging.freeBytes)} free on the server`;
    $('isos').replaceChildren(...imaging.sources.map((s) => el('tr', {},
      el('td', { class: 'name', title: `SHA-256 ${s.sha256}` }, s.name, el('div', { class: 'muted small' }, s.fileName)),
      el('td', {}, s.editions.map((e) => e.name).join(', ')),
      el('td', {}, gb(s.sizeBytes)),
      el('td', { class: 'actions-cell' }, admin ? moreMenu([{ label: 'Delete ISO', icon: 'trash-2', danger: true, onclick: async () => {
        if (!await ask(`Delete ${s.name}?`, 'Images made from it can\'t be built again until you upload it again.', { ok: 'Delete ISO', danger: true })) return;
        await api(`imaging/sources/${s.id}`, { method: 'DELETE' });
        loadImaging();
      } }], `Actions for ${s.name}`) : null))));
    drawDriversPage();
    $('update-packs').replaceChildren(...imaging.updates.map((u) => el('tr', {},
      el('td', { class: 'name', title: `SHA-256 ${u.sha256}` }, u.name, el('div', { class: 'muted small' }, u.fileName)),
      el('td', {}, bytes(u.sizeBytes)),
      el('td', { class: 'actions-cell' }, admin ? moreMenu([{ label: 'Delete update', icon: 'trash-2', danger: true, onclick: async () => {
        if (!await ask(`Delete ${u.name}?`, 'Images already built keep it.', { ok: 'Delete', danger: true })) return;
        await api(`imaging/updates/${u.id}`, { method: 'DELETE' });
        loadImaging();
      } }], `Actions for ${u.name}`) : null))));
    $('no-update-packs').hidden = imaging.updates.length > 0;
    $('image-files').replaceChildren(...imaging.files.map((f) => el('tr', {},
      el('td', { class: 'name', title: `SHA-256 ${f.sha256}` }, f.name, el('div', { class: 'muted small' }, f.fileName)),
      el('td', {}, bytes(f.sizeBytes)),
      el('td', { class: 'actions-cell' }, admin ? moreMenu([{ label: 'Delete file', icon: 'trash-2', danger: true, onclick: async () => {
        if (!await ask(`Delete ${f.name}?`, 'Images already built keep it.', { ok: 'Delete', danger: true })) return;
        await api(`imaging/files/${f.id}`, { method: 'DELETE' });
        loadImaging();
      } }], `Actions for ${f.name}`) : null))));
    $('no-image-files').hidden = imaging.files.length > 0;

    renderPrestaged();
    loadInstalls().catch(() => {});

    // Reference PCs being captured
    const captureText = { preparing: 'Preparing: Sysprep turns it off when done. Then start it from the network.', capturing: 'Capturing', done: 'Captured', failed: 'Failed' };
    $('no-captures').hidden = imaging.captures.length > 0;
    $('captures').replaceChildren(...imaging.captures.map((c) => el('tr', {},
      el('td', { class: 'name' }, c.hostname),
      el('td', { class: c.status === 'failed' ? 'bad' : c.status === 'done' ? 'ok' : '' }, captureText[c.status] ?? c.status,
        c.received && c.status !== 'done' ? el('span', { class: 'sub-line' }, `${bytes(c.received)} received`) : null,
        c.message && c.status === 'failed' ? el('span', { class: 'sub-line' }, c.message) : null),
      el('td', {}, ago(c.createdAt)),
      el('td', { class: 'actions-cell' }, admin ? moreMenu([{ label: c.status === 'done' ? 'Remove from this list' : 'Cancel', icon: 'x', onclick: async () => {
        await api(`imaging/captures/${c.id}`, { method: 'DELETE' });
        loadImaging();
      } }], `Actions for ${c.hostname}`) : null))));

    $('images').replaceChildren(...imaging.images.map((i) => {
      const busy = i.status === 'building' || i.status === 'inspecting';
      const win = imageWindows(i);
      const use = imageUse(i);
      const build = admin && !busy ? el('button', { type: 'button', class: 'btn small', 'aria-haspopup': 'menu' }, icon('play'), i.builtVersion ? 'Build again' : 'Build') : null;
      build?.addEventListener('click', (e) => { e.stopPropagation(); pickImageBuilder(build, i, false); });
      const used = [use.prestaged.length ? `${use.prestaged.length} pre-staged` : null, use.total ? `${use.total} installed` : null].filter(Boolean);
      return clickableRow(el('tr', {},
        el('td', { class: 'name' }, el('a', { href: `#image/${i.id}` }, i.name), el('span', { class: 'sub-line' }, imageSummary(i))),
        el('td', {}, win.name, el('span', { class: 'sub-line' }, win.sub)),
        el('td', {}, i.builtVersion ? `Build ${inUse(i)} · ${monthDay(i.builtAt)}` : el('span', { class: 'muted' }, '–'),
          i.builtVersion ? el('span', { class: 'sub-line' }, gb(wimSize(i.files))) : null),
        el('td', {}, imagePill(i), busy ? el('progress', { class: 'bar', max: 100, value: i.percent }) : null,
          i.builtVersion && !i.builtFeatures && !busy
            ? el('span', { class: 'sub-line', title: 'Its USB drive uses Windows Setup, which asks which disk. Building again gives the DeviceHaven installer, which needs no setup screens.' }, 'Build again for the newer USB installer') : null),
        el('td', {}, used.length ? used.join(' · ') : el('span', { class: 'muted' }, 'Not yet'),
          i.builtVersion ? el('span', { class: 'sub-line' }, imagingNet?.settings?.enabled ? 'Installs by network or USB' : 'Installs by USB') : null),
        el('td', { class: 'actions-cell' }, build,
          moreMenu((b) => [
            { label: 'Open', icon: 'external-link', href: `#image/${i.id}` },
            i.builtVersion ? { label: 'Full USB installer (the whole image, no network needed)', icon: 'download', href: `/api/admin/imaging/images/${i.id}/usb` } : null,
            admin && !busy && !i.inspection ? { label: 'Read its apps', icon: 'scan-search', onclick: () => pickImageBuilder(b, i, true) } : null,
            { label: 'See the answer file', icon: 'scroll-text', href: `/api/admin/imaging/images/${i.id}/autounattend.xml`, target: '_blank' },
            { label: 'Show the build log', icon: 'scroll-text', onclick: () => showImageLog(i) },
            admin ? '-' : null,
            admin ? { label: 'Delete image', icon: 'trash-2', danger: true, onclick: () => deleteImage(i) } : null,
          ], `Actions for ${i.name}`))), () => { location.hash = `image/${i.id}`; });
    }));
    $('no-images').hidden = imaging.images.length > 0;
    renderUsbImages();
    renderImagingOverview();
    if (admin) loadNetwork().catch(() => {});
    if (imagePage && !$('view-image').hidden) await drawImagePage();
    clearTimeout(imagingTimer);
    if (imaging.images.some((i) => i.status === 'building' || i.status === 'inspecting'))
      imagingTimer = setTimeout(() => { if (!$('view-imaging').hidden || !$('view-image').hidden) loadImaging(); }, 5000);
  }

  async function buildImage(i, b, inspect) {
    await api(`imaging/images/${i.id}/build`, { method: 'POST', body: JSON.stringify({ deviceId: b.id, inspect }) });
    toast(inspect ? `${b.hostname} is reading the image's apps. Then open the image to choose which to leave out.`
      : `Building on ${b.hostname}. It takes 20 to 60 minutes and needs about 3 times the ISO's size free on that PC.`, 'ok');
    loadImaging();
  }

  async function showImageLog(i) {
    const r = await fetch(`/api/admin/imaging/images/${i.id}/log`, { headers: { 'X-DeviceHaven': '1' } });
    const text = (await r.text()).trim();
    openDrawer(el('div', { class: 'dest-form' }, text ? el('pre', { class: 'output tall' }, text) : el('p', { class: 'muted' }, 'Nothing logged yet.')), `Build log: ${i.name}`, { wide: true });
  }

  async function deleteImage(i) {
    if (!await ask(`Delete the image "${i.name}"?`, 'USB drives already made still work until their enrolment code runs out.', { ok: 'Delete image', danger: true })) return;
    await api(`imaging/images/${i.id}`, { method: 'DELETE' });
    if (inDrawer($('image-form'))) closeDrawer();
    editingImage = null;
    if (imagePage) { imagePage.dirty = false; location.hash = 'images'; return; }
    loadImaging();
  }

  // ---------- One image's page: its Overview, the editor's tabs, and its builds ----------

  const IMAGE_TABS = [
    ['overview', 'Overview'], ['contents', 'Windows', true], ['oobe', 'Setup and accounts'], ['join', 'Join and enrol'],
    ['look', 'Personalization', true], ['settings', 'Device settings', true], ['steps', 'After install'], ['answer', 'Answer file'], ['builds', 'Builds'],
  ];
  let imagePage = null; // { id, tab, dirty, filled, versions }
  const imageFormHome = { parent: $('image-form').parentNode, next: $('image-form').nextSibling };
  const inUse = (i) => i.activeVersion || i.builtVersion;
  const wimSize = (files) => (files ?? []).filter((f) => f.name === 'install.wim').reduce((a, f) => a + f.sizeBytes, 0);
  const buildMark = () => el('span', { class: 'build-mark', title: 'Takes effect at the next build' }, icon('hammer'), 'build');
  const imageFormOnPage = () => !!imagePage && $('imgp-form').contains($('image-form'));
  const pageImage = () => imaging?.images.find((x) => x.id === imagePage?.id);

  function imageFormToHome() {
    const f = $('image-form');
    if (!$('imgp-form').contains(f)) return;
    f.hidden = true;
    const { parent, next } = imageFormHome;
    parent.insertBefore(f, next && next.parentNode === parent ? next : null);
  }
  function leaveImagePage() {
    if (!imagePage) return;
    imagePage = null;
    editingImage = null;
    imageFormToHome();
  }

  function pickImageBuilder(anchor, i, inspect) {
    if (imagePage?.dirty && imagePage.id === i.id && !inspect) { showNotice('Save your changes first, so the build has them.'); return; }
    const builders = imaging.builders.filter((b) => b.scriptsAllowed !== false);
    if (!builders.length) { toast('Images are built on a Windows PC with the agent (not one installed with ALLOWSCRIPTS=0). Enrol one first.'); return; }
    openMenu(anchor, [{ label: inspect ? 'Read its apps on' : 'Build on' },
      ...builders.map((b) => ({ label: b.hostname, icon: 'monitor', sub: b.live ? 'Online' : 'Offline', onclick: () => buildImage(i, b, inspect) }))]);
  }

  /** The image's state in a word or two. */
  function imageState(i) {
    if (i.status === 'building') return { cls: 'live', ico: 'refresh-cw', text: `Building · ${i.percent}%` };
    if (i.status === 'inspecting') return { cls: 'live', ico: 'scan-search', text: `Reading its apps · ${i.percent}%` };
    if (i.status === 'failed') return { cls: 'bad', ico: 'x', text: i.builtVersion ? 'Last build failed' : 'Build failed' };
    if (!i.builtVersion) return { cls: '', ico: 'circle-dashed', text: 'Not built yet' };
    const patch = lastPatchTuesday();
    if (new Date(i.builtAt) < patch) return { cls: 'warn', ico: 'triangle-alert', text: `Missing ${patch.toLocaleDateString([], { month: 'short' })} update` };
    if (i.settingsChangedSinceBuild) return { cls: 'warn', ico: 'hammer', text: 'Changes not built yet' };
    return { cls: 'ok', ico: 'check', text: 'Ready' };
  }
  const imagePill = (i) => { const st = imageState(i); return el('span', { class: `pill ${st.cls}`.trim(), title: i.status === 'failed' ? (i.message ?? '') : null }, icon(st.ico, 'sm'), st.text); };

  function imageWindows(i) {
    const source = imaging.sources.find((x) => x.id === i.sourceId);
    const ed = source?.editions.find((e) => e.index === i.editionIndex);
    const kb = ed?.build ? imaging.latestUpdates?.[ed.build] : null;
    const sub = !source ? 'ISO deleted' : [ed?.build ? `ISO build ${ed.build}` : source.name,
      i.settings.latestUpdate ? (kb ? `+ newest update (${kb})` : '+ newest update') : null].filter(Boolean).join(' ');
    return { name: i.editionName, sub, source, edition: ed, kb };
  }

  function imageUse(i) {
    const rows = (imaging.usage ?? []).filter((u) => u.imageId === i.id);
    const total = rows.reduce((a, u) => a + u.pcs, 0);
    const current = rows.filter((u) => u.version > 0 && u.version === inUse(i)).reduce((a, u) => a + u.pcs, 0);
    const prestaged = imaging.prestaged.filter((p) => p.imageId === i.id && !p.usedBy);
    return { total, current, prestaged };
  }

  function imageSummary(i) {
    const su = i.settings.setup;
    const steps = i.settings.afterSteps?.length ?? 0;
    return [su.domain?.name ? `Joins ${su.domain.name}` : null,
      su.enroll ? `group ${state.groups.find((g) => g.id === su.groupId)?.name ?? 'Everyone'}` : 'doesn\'t enrol',
      steps ? plural(steps, 'step') : null, su.answerFile ? 'own answer file' : null].filter(Boolean).join(' · ');
  }

  function imageStepTitle(st) {
    const c = imaging.stepChoices;
    const find = (list) => list.find((x) => String(x.id).toLowerCase() === String(st.ref ?? '').toLowerCase())?.name;
    switch (st.kind) {
      case 'app': return find(c.apps) ?? st.ref;
      case 'package': return find(c.packages) ?? 'a deleted package';
      case 'script': return find(c.scripts) ?? 'a deleted script';
      case 'library': return find(c.library) ?? st.ref;
      case 'capability': return c.capabilities.find((x) => x.name === st.ref)?.title ?? st.ref;
      case 'bitlocker': return 'BitLocker';
      case 'restart': return 'restart';
      default: return st.kind;
    }
  }

  /** When the monthly build runs next, or null when it's off. */
  function nextImageBuild(i) {
    const r = i.settings.rebuild;
    if (!r) return null;
    const second = (y, m) => { const d = new Date(y, m, 1); d.setDate(1 + ((9 - d.getDay()) % 7) + 7); return d; };
    const now = new Date();
    const pt = second(now.getFullYear(), now.getMonth());
    const at = (d) => { const x = new Date(d); x.setDate(x.getDate() + r.daysAfterPatchTuesday); x.setHours(3, 0, 0, 0); return x; };
    const builtSince = i.builtAt && new Date(i.builtAt) >= pt;
    if (!builtSince && at(pt) <= now) return { date: at(pt), due: true, month: pt };
    if (!builtSince) return { date: at(pt), month: pt };
    const next = second(now.getFullYear(), now.getMonth() + 1);
    return { date: at(next), month: next };
  }

  async function renderImagePage(id) {
    if (!id) { location.hash = 'images'; return; }
    if (imagePage?.id !== id) { leaveImagePage(); imagePage = { id, tab: 'overview', dirty: false, filled: false, versions: [] }; }
    try { await loadImaging(); } catch { /* shown by api() */ }
  }

  async function drawImagePage() {
    const i = pageImage();
    if (!i) { imagePage = null; location.hash = 'images'; return; }
    const admin = isFullAdmin();
    imagePage.versions = i.builtVersion ? await api(`imaging/images/${i.id}/versions`).catch(() => []) : [];
    if (pageImage() !== i) return; // a newer refresh drew it already
    if (admin && !imagePage.filled) {
      closeDrawer();
      fillImageForm(i);
      $('imgp-form').append($('image-form'));
      $('image-form').hidden = false;
      imagePage.filled = true;
      imagePage.dirty = false;
    } else if (admin && !imagePage.dirty) editingImage = i;
    if (!admin && !['overview', 'builds'].includes(imagePage.tab)) imagePage.tab = 'overview';
    document.title = `${i.name} | DeviceHaven`;
    const crumbs = [el('a', { href: '#overview' }, 'Home'), el('a', { href: '#imaging' }, 'Imaging'), el('a', { href: '#images' }, 'Images'), el('span', {}, i.name)];
    $('crumbs').replaceChildren(...crumbs.flatMap((x, n) => (n ? [el('span', { class: 'sep', 'aria-hidden': 'true' }, '›'), x] : [x])));
    $('imgp-name').replaceChildren(i.name, el('span', { class: 'muted thin' }, ' | Image'));
    const win = imageWindows(i);
    $('imgp-sub').textContent = `${i.editionName}${win.source ? ` from ${win.source.name}` : ' (its ISO was deleted)'}. ${imageSummary(i).replace(/^./, (c) => c.toUpperCase())}.`;
    drawImageBar(i);
    drawImageTabs();
    drawImagePane(i);
  }

  function drawImageBar(i) {
    const admin = isFullAdmin();
    const busy = i.status === 'building' || i.status === 'inspecting';
    const dirty = imagePage.dirty;
    const build = admin && !busy ? el('button', { type: 'button', class: 'btn', 'aria-haspopup': 'menu' }, icon('hammer'), i.builtVersion ? 'Build now' : 'Build it') : null;
    build?.addEventListener('click', () => pickImageBuilder(build, i, false));
    $('imgp-bar').replaceChildren(...[icon('info', 'sm'),
      el('span', { class: 'grow' }, el('strong', {}, i.name), i.builtVersion ? ` · build ${inUse(i)}` : '', ' · ', imageState(i).text,
        dirty ? el('span', { class: 'warn-text' }, ' · changes not saved') : null),
      admin && dirty ? el('button', { type: 'button', class: 'btn', onclick: () => { imagePage.filled = false; imagePage.dirty = false; drawImagePage(); } }, 'Discard') : null,
      admin && dirty ? el('button', { type: 'button', class: 'btn primary', onclick: () => $('image-form').requestSubmit() }, 'Save') : null,
      build,
      i.builtVersion ? el('a', { class: 'btn', href: `/api/admin/imaging/images/${i.id}/usb`, title: 'The whole image on a USB drive: works anywhere, no network needed' }, icon('usb'), 'USB drive') : null,
      moreMenu((b) => [
        admin && !busy && !i.inspection ? { label: 'Read its apps', icon: 'scan-search', onclick: () => pickImageBuilder(b, i, true) } : null,
        { label: 'See the answer file', icon: 'scroll-text', href: `/api/admin/imaging/images/${i.id}/autounattend.xml`, target: '_blank' },
        { label: 'Show the build log', icon: 'scroll-text', onclick: () => showImageLog(i) },
        admin && i.builtVersion ? { label: 'Reinstall a PC with this image', icon: 'disc-3', onclick: () => pickPcThenReinstall(i.id) } : null,
        admin ? '-' : null,
        admin ? { label: 'Delete image', icon: 'trash-2', danger: true, onclick: () => deleteImage(i) } : null,
      ], `More for ${i.name}`)].filter(Boolean));
  }

  function drawImageTabs() {
    const admin = isFullAdmin();
    $('imgp-tabs').replaceChildren(...IMAGE_TABS.filter(([k]) => admin || k === 'overview' || k === 'builds').map(([k, label, build]) =>
      el('button', { type: 'button', role: 'tab', 'aria-selected': String(imagePage.tab === k), onclick: () => selectImageTab(k) }, label, build ? buildMark() : null)));
  }

  function selectImageTab(k) {
    imagePage.tab = k;
    if (k !== 'overview' && imageFormOnPage()) showImagePanel(k);
    drawImageTabs();
    drawImagePane(pageImage());
  }
  /** Show a tab of the editor, on the image's page or in the drawer. */
  const openImagePanel = (k) => (imageFormOnPage() ? selectImageTab(k) : showImagePanel(k));

  function drawImagePane(i) {
    const tab = imagePage.tab;
    $('imgp-form').hidden = tab === 'overview' || !imageFormOnPage();
    if (!$('imgp-form').hidden) showImagePanel(tab);
    $('imgp-pane').hidden = !(tab === 'overview' || tab === 'builds');
    $('imgp-pane').replaceChildren(...(tab === 'overview' ? imageOverview(i) : tab === 'builds' ? [imageBuildsCard(i, false)] : []));
    $('view-image').querySelector('.imgp-legend').hidden = tab === 'builds';
  }

  function imageOverview(i) {
    const s = i.settings, su = s.setup;
    const win = imageWindows(i);
    const appTitle = (n) => imaging.apps.find((a) => a.name === n)?.title ?? n;
    const some = (list, n = 4) => list.slice(0, n).join(', ') + (list.length > n ? '…' : '');
    const removed = s.removeApps ?? [];
    const featuresOff = s.disableFeatures?.length ?? 0;
    const driversIn = imaging.drivers.filter((d) => s.driverIds.includes(d.id)).map((d) => d.name);
    const steps = (s.afterSteps ?? []).map(imageStepTitle);
    const group = state.groups.find((g) => g.id === su.groupId)?.name ?? 'Everyone';
    const tz = imaging.timeZones?.find((z) => z.id === su.timeZone)?.title ?? su.timeZone;
    const locale = imaging.locales?.find((l) => l.id === su.locale)?.title ?? su.locale;
    const row = (label, ...value) => [el('span', {}, label), el('span', {}, ...value)];
    const what = el('div', { class: 'card img-pad' }, el('h2', {}, 'What\'s in it'),
      el('div', { class: 'kv-list imgp-kv' },
        ...row('Windows', `${i.editionName}${win.edition?.build ? `, build ${win.edition.build}` : ''}`,
          s.latestUpdate ? ` with the newest Windows update${win.kb ? ` (${win.kb})` : ''} added at each build` : (s.updateIds?.length ? ` with ${plural(s.updateIds.length, 'update file')}` : ', no updates added')),
        ...row('Removed', removed.length ? `${plural(removed.length, 'built-in app')} (${some(removed.map(appTitle))})` : 'No built-in apps', featuresOff ? ` · ${plural(featuresOff, 'feature')} off` : ''),
        ...row('Drivers', [driversIn.length ? `In the image: ${some(driversIn, 3)}` : null, s.modelDrivers ? 'At install: the pack for each PC\'s model' : null].filter(Boolean).join(' · ') || 'None added: Windows\' own'),
        ...row('Settings', `${plural(s.tweaks.length, 'device setting')}${s.customRegistry?.length ? ` and ${plural(s.customRegistry.length, 'registry value')}` : ''}`),
        ...row('Setup', su.answerFile ? `Your own answer file${su.answerFileName ? ` (${su.answerFileName})` : ''}`
          : [locale, tz, su.computerName ? `PC name ${su.computerName}` : 'PC name chosen by Windows', `local admin ${su.adminName}`].join(' · ')),
        ...row('Joins', [su.domain?.name ? `${su.domain.name}${su.domain.organizationalUnit ? ` (${su.domain.organizationalUnit})` : ''}` : null,
          su.enroll ? `DeviceHaven group ${group}` : null, su.wifiSsid ? `Wi-Fi ${su.wifiSsid}` : null].filter(Boolean).join(' · ') || 'Nothing: a PC on its own, not enrolled'),
        ...row('After install', steps.length ? `${plural(steps.length, 'step')} (${some(steps, 5)})` : 'No steps',
          su.setupCommands?.length ? ` · ${plural(su.setupCommands.length, 'setup command')}` : '', su.firstLogonCommands?.length ? ` · ${plural(su.firstLogonCommands.length, 'first sign-in command')}` : '')));

    const use = imageUse(i);
    const item = (ok, title, sub, link) => el('li', {}, icon(ok ? 'circle-check' : 'circle-dashed', ok ? 'ok' : 'muted'),
      el('div', {}, el('strong', {}, title), sub ? el('span', { class: 'muted small' }, sub) : null),
      link ? el('a', { href: link[1] }, link[0]) : el('span'));
    const names = use.prestaged.map((p) => p.name ?? p.serial ?? p.mac);
    const older = use.total - use.current;
    const items = [
      use.prestaged.length ? item(true, plural(use.prestaged.length, 'pre-staged PC'),
        `${some(names, 3)} ${use.prestaged.length === 1 ? 'installs' : 'install'} it as soon as ${use.prestaged.length === 1 ? 'it starts' : 'they start'} from the network.`, ['See them', '#prestaged']) : null,
      use.total ? item(true, `${plural(use.total, 'PC')} installed with it`,
        [use.current ? `${use.current} on build ${inUse(i)}, the one in use.` : null,
          older > 0 ? `${older} on older builds still work; they get updates like any PC.` : null].filter(Boolean).join(' ')) : null,
      i.builtVersion && imagingNet?.settings?.enabled ? item(true, 'Network boot', 'You can pick it for PCs waiting at network start.', ['Network boot', '#netboot']) : null,
      i.builtVersion ? item(true, 'Full USB installer', 'The whole image on a USB drive, for places with no network.', ['USB drives', '#usbdrives']) : null,
    ].filter(Boolean);
    const where = el('div', { class: 'card img-pad' }, el('h2', {}, 'Where it\'s used'),
      items.length ? el('ul', { class: 'use-list' }, ...items)
        : el('p', { class: 'muted' }, i.builtVersion ? 'Not used yet. Install it from the network or a USB drive.' : 'Not used yet. Build it first, then install it from the network or a USB drive.'));
    return [el('div', { class: 'img-cols imgp-cols' }, el('div', { class: 'imgp-stack' }, what, imageBuildsCard(i, true)), where)];
  }

  /** The builds: the one in use, a build running or failed, and the earlier ones kept. Short on the Overview. */
  function imageBuildsCard(i, short) {
    const admin = isFullAdmin();
    const busy = i.status === 'building' || i.status === 'inspecting';
    const rows = [];
    if (i.status === 'building') rows.push({ version: i.builtVersion + 1, building: true });
    if (i.status === 'failed') rows.push({ version: i.builtVersion + 1, failed: true, message: i.message });
    if (i.builtVersion) rows.push({ version: inUse(i), builtAt: i.builtAt, files: i.files, message: i.message, current: true });
    for (const v of imagePage.versions ?? []) rows.push({ version: v.version, builtAt: v.builtAt, files: v.files, message: v.message });
    rows.sort((a, b) => (b.building || b.failed ? 1 : 0) - (a.building || a.failed ? 1 : 0) || b.version - a.version);
    const shown = short ? rows.slice(0, 3) : rows;
    const actions = (r) => {
      if (r.building) return el('span', { class: 'muted small' }, `${i.step ?? 'Working'}…`);
      if (r.failed || r.current) return el('button', { type: 'button', class: 'link-btn', onclick: () => showImageLog(i) }, 'Log');
      if (!admin) return el('span');
      return el('span', { class: 'row-actions' },
        el('button', { type: 'button', class: 'link-btn', disabled: busy ? '' : null, onclick: async () => {
          if (!await ask(`Use build ${r.version} of ${i.name}?`, 'USB drives you download and network installs use it from now on. The build in use now is kept, so you can switch back.', { ok: 'Use this build' })) return;
          await api(`imaging/images/${i.id}/versions/${r.version}/use`, { method: 'POST' });
          toast(`${i.name} now uses build ${r.version}.`, 'ok');
          loadImaging();
        } }, r.version < inUse(i) ? 'Go back to this' : 'Use this'),
        short ? null : el('button', { type: 'button', class: 'btn icon ghost small', 'aria-label': `Delete build ${r.version}`, onclick: async () => {
          if (!await ask(`Delete build ${r.version}?`, 'You can\'t go back to it after this.', { ok: 'Delete', danger: true })) return;
          await api(`imaging/images/${i.id}/versions/${r.version}`, { method: 'DELETE' });
          loadImaging();
        } }, icon('trash-2')));
    };
    const what = (r) => (r.building ? el('span', {}, el('span', { class: 'pill live' }, icon('refresh-cw', 'sm'), `Building · ${i.percent}%`))
      : r.failed ? el('span', { class: 'bad-text' }, (r.message ?? 'The build failed.').replace(/ \[[0-9a-f]{8}\]$/, ''))
      : el('span', {}, r.message ?? '', r.message ? null : el('span', { class: 'muted' }, '–')));
    const next = nextImageBuild(i);
    const builder = next ? imaging.builders.find((b) => b.id === i.settings.rebuild.builderId)?.hostname ?? 'a PC that\'s no longer enrolled' : null;
    const nextLine = el('div', { class: 'next-build' }, icon('calendar-clock'),
      el('div', {}, next
        ? [el('strong', {}, next.due ? `Next automatic build: due now (from ${monthDay(next.date.toISOString())})` : `Next automatic build: ${next.date.toLocaleDateString([], { weekday: 'short', month: 'short', day: 'numeric' })}`),
          el('span', { class: 'muted small' }, `${plural(i.settings.rebuild.daysAfterPatchTuesday, 'day')} after Patch Tuesday, on ${builder}. New PCs then start with ${next.month.toLocaleDateString([], { month: 'long' })}'s update.`)]
        : [el('strong', {}, 'Automatic monthly build is off'), el('span', { class: 'muted small' }, 'Turn it on so new PCs always start with this month\'s Windows update.')]),
      short && admin ? el('button', { type: 'button', class: 'link-btn', onclick: () => selectImageTab('builds') }, next ? 'Change' : 'Turn on') : el('span'));
    return el('div', { class: 'card img-pad imgp-builds' },
      el('div', { class: 'card-head flush' }, el('h2', {}, short ? 'Builds' : 'Build history'),
        short && rows.length > 3 ? el('button', { type: 'button', class: 'link-btn', onclick: () => selectImageTab('builds') }, `All ${rows.length}`) : null),
      !short ? el('p', { class: 'muted small' }, 'Each build is made on your image builder PC from the saved settings. USB drives you download and network installs use the build in use. Earlier builds kept here can be used again.') : null,
      shown.length ? el('div', { class: 'table-wrap' }, el('table', {},
        el('thead', {}, el('tr', {}, el('th', {}, 'Build'), el('th', {}, 'Built'), short ? null : el('th', {}, 'Size'), el('th', {}, 'Notes'), el('th', {}))),
        el('tbody', {}, ...shown.map((r) => el('tr', {},
          el('td', { class: 'name' }, `${r.version}`, r.current ? el('span', { class: 'pill ok' }, icon('check', 'sm'), 'In use') : null),
          el('td', {}, r.builtAt ? monthDay(r.builtAt) : el('span', { class: 'muted' }, r.building ? 'Now' : '–')),
          short ? null : el('td', {}, r.files ? gb(wimSize(r.files)) : '–'),
          el('td', {}, what(r)),
          el('td', { class: 'actions-cell' }, actions(r)))))))
        : el('p', { class: 'muted' }, 'Not built yet. Build it on a Windows PC with the agent: it takes 20 to 60 minutes.'),
      nextLine);
  }

  // Changes on the page: say so in the bar, and ask before leaving.
  function markImageDirty(e) {
    if (!imageFormOnPage() || imagePage.dirty) return;
    if (e.target.closest('#if-tweak-search, #if-tweak-only, #if-af-check, #if-af-pick')) return;
    if (e.type === 'click' && !e.target.closest('.wiz-panels button')) return;
    imagePage.dirty = true;
    const i = pageImage();
    if (i) drawImageBar(i);
  }
  for (const t of ['input', 'change', 'click']) $('image-form').addEventListener(t, markImageDirty);

  // Installs: one record per PC, from its first network start (or, from a USB drive, its enrolment) to its last step
  const INSTALL_STAGES = ['Network start', 'Windows PE', 'Disk', 'Copy image', 'Drivers', 'Windows setup', 'Enrol', 'Apps and steps'];
  const INSTALL_TABS = {
    installing: ['Installing', (i) => i.status === 'installing'],
    needs: ['Needs you', (i) => ['waiting', 'failed', 'stalled'].includes(i.status)],
    finished: ['Finished', (i) => ['done', 'stopped', 'cancelled'].includes(i.status)],
    all: ['All', () => true],
  };
  let imagingInstalls = null;
  let installsTab = null;
  let installsTimer = null;
  let installPage = null;
  const installActive = (i) => i.status === 'installing' || i.status === 'waiting';

  /** "Dell Latitude 7450": the maker's short name and the model, without the maker twice. */
  function pcModel(i) {
    const maker = (i.manufacturer ?? '').replace(/,? (Inc\.?|Corporation|Corp\.?|Ltd\.?|Co\.,? Ltd\.?)$/i, '').replace(/^LENOVO$/, 'Lenovo').replace(/^Hewlett-Packard$/i, 'HP').trim();
    const model = (i.model ?? '').trim();
    if (!model) return maker || null;
    return maker && !model.toLowerCase().startsWith(maker.toLowerCase()) ? `${maker} ${model}` : model;
  }
  const installName = (i) => i.hostname ?? (i.serial ? `Serial ${i.serial}` : i.ip ?? 'A PC');
  function installHow(i, long = false) {
    if (i.how === 'usb') return long ? 'from a USB drive' : 'USB drive';
    if (i.how === 'earlier') return long ? 'from an image' : 'Image';
    const by = i.approvedBy ? `approved by ${i.approvedBy}` : i.prestaged ? 'pre-staged' : i.status === 'waiting' ? 'waiting for you' : null;
    return long ? 'from the network' : `Network${by ? ` · ${by}` : ''}`;
  }
  function minutesText(ms) {
    const m = Math.max(1, Math.round(ms / 60000));
    return m < 60 ? `${m} min` : `${Math.floor(m / 60)} h${m % 60 ? ` ${m % 60} min` : ''}`;
  }
  const installTook = (i) => minutesText(new Date(i.finishedAt ?? Date.now()) - new Date(i.startedAt));
  /** 9:02 AM today, "Yesterday 3:34 PM", "Mon 9:36 AM" this week, else the date. */
  function whenShort(iso) {
    const d = new Date(iso);
    const time = d.toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
    const days = Math.round((new Date().setHours(0, 0, 0, 0) - new Date(iso).setHours(0, 0, 0, 0)) / 864e5);
    if (days <= 0) return time;
    if (days === 1) return `Yesterday ${time}`;
    if (days < 7) return `${d.toLocaleDateString([], { weekday: 'short' })} ${time}`;
    return monthDay(iso);
  }

  /** The eight stages as one bar: green done, blue where it is, red where it stopped. */
  function stageBar(i, cls = '') {
    const at = i.status === 'done' ? INSTALL_STAGES.length : i.stage;
    const here = { installing: 'now', waiting: 'wait', failed: 'fail', stalled: 'fail', stopped: 'halt', cancelled: 'halt' }[i.status] ?? 'done';
    return el('div', { class: `stage-bar ${cls}`, role: 'img', 'aria-label': i.status === 'done' ? 'All stages done' : `${INSTALL_STAGES[i.stage]}: ${i.detail ?? i.status}` },
      ...INSTALL_STAGES.map((name, n) => el('span', { class: n < at ? 'done' : n === at ? here : null, title: name })));
  }
  function installLine(i) {
    const cls = { done: 'ok', failed: 'bad', stalled: 'bad', waiting: 'warn', stopped: 'muted', cancelled: 'muted' }[i.status] ?? '';
    const skipped = i.detail?.match(/(\d+) steps? skipped/);
    const text = i.status === 'done' ? `Done in ${installTook(i)}${skipped ? ` · ${skipped[1]} step${skipped[1] === '1' ? '' : 's'} skipped` : ''}`
      : i.detail ?? INSTALL_STAGES[i.stage];
    return el('span', { class: `stage-line ${cls}` }, text);
  }

  async function loadInstalls() {
    imagingInstalls = await api('imaging/installs');
    drawInstalls();
    renderImagingOverview();
    clearTimeout(installsTimer);
    if (imagingInstalls.some(installActive)) installsTimer = setTimeout(() => { if (!$('view-imaging').hidden) loadInstalls().catch(() => {}); }, 5000);
  }

  function drawInstalls() {
    const all = imagingInstalls ?? [];
    if (!installsTab) installsTab = all.some((i) => INSTALL_TABS.needs[1](i)) ? 'needs' : all.some(installActive) ? 'installing' : 'all';
    $('inst-tabs').replaceChildren(...Object.entries(INSTALL_TABS).map(([key, [label, match]]) => {
      const n = all.filter(match).length;
      return el('button', { type: 'button', role: 'tab', 'aria-selected': String(key === installsTab), class: key === installsTab ? 'active' : null,
        onclick: () => { installsTab = key; drawInstalls(); } }, label, key !== 'all' && key !== 'finished' && n ? ` (${n})` : '');
    }));
    const list = all.filter(INSTALL_TABS[installsTab][1]);
    $('installs').replaceChildren(...list.map((i) => clickableRow(el('tr', {},
      el('td', { class: 'name' }, el('a', { href: `#install/${i.id}` }, installName(i)), pcModel(i) ? el('span', { class: 'sub-line' }, pcModel(i)) : null),
      el('td', {}, i.imageName ?? el('span', { class: 'muted' }, 'Not chosen yet')),
      el('td', {}, installHow(i)),
      el('td', { class: 'stage-cell' }, stageBar(i), installLine(i)),
      el('td', {}, whenShort(i.startedAt), installActive(i) ? el('span', { class: 'sub-line' }, installTook(i)) : null)), () => { location.hash = `install/${i.id}`; })));
    $('no-installs').hidden = list.length > 0;
    const empty = { installing: ['Nothing is installing', 'PCs show here while they install, from their first network start to their last step.'],
      needs: ['Nothing needs you', 'PCs waiting to be approved at network start, or stopped on a step, show here.'],
      finished: ['No finished installs yet', 'Each PC shows here once its last step is done.'] }[installsTab]
      ?? ['No installs yet', 'Each PC shows here from its first network start (or, from a USB drive, once it enrols) to its last step.'];
    $('no-installs-title').textContent = empty[0];
    $('no-installs-text').textContent = empty[1];
  }

  // One PC's install: its timeline, its steps with Try again / Skip / Stop, and its logs
  function leaveInstallPage() { if (installPage) { clearTimeout(installPage.timer); installPage = null; } }

  async function renderInstallPage(id) {
    if (!id) { location.hash = 'installs'; return; }
    if (installPage?.id !== id) { leaveInstallPage(); installPage = { id, timer: null }; }
    let data;
    try { data = await api(`imaging/installs/${id}`); } catch { if (installPage?.id === id) location.hash = 'installs'; return; }
    if (installPage?.id !== id) return;
    drawInstallPage(data);
    clearTimeout(installPage.timer);
    const i = data.install;
    const waitingForLogs = data.logs && !['done', 'failed'].includes(data.logs.status);
    if (installActive(i) || i.status === 'failed' || waitingForLogs)
      installPage.timer = setTimeout(() => { if (installPage?.id === id && !$('view-install').hidden) renderInstallPage(id); }, 5000);
  }

  async function installAction(i, action) {
    if (action === 'stop' && !await ask(`Stop installing ${installName(i)}?`, 'Steps not done yet won\'t run. What already ran stays, and the PC stays enrolled.', { ok: 'Stop the install', danger: true })) return;
    await api(`imaging/installs/${i.id}/${action}`, { method: 'POST' });
    toast({ retry: 'Trying the step again.', skip: 'Skipped. The next step starts.', stop: 'Stopped.' }[action]);
    renderInstallPage(i.id);
  }

  function drawInstallPage(data) {
    const i = data.install;
    const admin = isFullAdmin();
    const name = installName(i);
    document.title = `${name} | Install | DeviceHaven`;
    const crumbs = [el('a', { href: '#overview' }, 'Home'), el('a', { href: '#imaging' }, 'Imaging'), el('a', { href: '#installs' }, 'Installs'), el('span', {}, name)];
    $('crumbs').replaceChildren(...crumbs.flatMap((x, n) => (n ? [el('span', { class: 'sep', 'aria-hidden': 'true' }, '›'), x] : [x])));
    $('inst-name').replaceChildren(name, el('span', { class: 'muted thin' }, ' | Install'));
    $('inst-sub').textContent = `${i.imageName ?? 'No image chosen yet'}, ${installHow(i, true)}. Started ${whenShort(i.startedAt)}${installActive(i) ? `, ${minutesText(Date.now() - new Date(i.startedAt))} ago` : ''}.`;

    // The bar: where it is, in one line, with what you can do about it.
    const bar = $('inst-bar');
    bar.className = `callout ring-bar inst-bar ${{ done: 'ok', failed: 'bad', stalled: 'bad', waiting: 'warn' }[i.status] ?? 'info'}`;
    bar.replaceChildren(...[stageBar(i, 'wide'), el('span', { class: 'grow' }, installLine(i)),
      i.status === 'waiting' && admin ? el('a', { class: 'btn small primary', href: '#netboot' }, 'Approve on Network boot') : null,
      i.deviceId ? el('a', { class: 'btn small', href: `#device/${i.deviceId}` }, icon('monitor'), 'Open the PC') : null].filter(Boolean));

    // The timeline.
    const stateIcon = { done: 'circle-check', failed: 'circle-x', running: 'refresh-cw', waiting: 'circle-dashed' };
    const lastSteps = i.events.findLastIndex((x) => x.stage === 7);
    const items = i.events.map((e, n) => {
      const next = i.events[n + 1];
      const took = e.state === 'done' && next && e.stage >= 2 && e.stage <= 5 && new Date(next.at) - new Date(e.at) >= 60000 ? minutesText(new Date(next.at) - new Date(e.at)) : null;
      const text = [e.text, took ? `Took ${took}.` : null].filter(Boolean).join(' ');
      const body = [el('strong', {}, e.title), text ? el('span', { class: 'muted' }, text) : null];
      if (e.stage === 7 && data.run && n === lastSteps) body.push(installSteps(i, data.run, admin));
      return el('li', { class: `itl-item ${e.state}` },
        el('time', { datetime: e.at, title: new Date(e.at).toLocaleString() }, new Date(e.at).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' })),
        el('span', { class: 'itl-dot' }, icon(stateIcon[e.state] ?? 'circle-dashed')),
        el('div', { class: 'itl-body' }, ...body));
    });
    const reached = i.stage + 1;
    const ahead = installActive(i) ? INSTALL_STAGES.slice(reached) : [];
    $('inst-timeline').replaceChildren(...[el('h2', {}, 'Timeline'), el('ol', { class: 'inst-tl' }, ...items),
      ahead.length ? el('p', { class: 'muted small itl-ahead' }, `Still to come: ${ahead.join(', ')}.`) : null].filter(Boolean));

    // The PC.
    const kv = (label, value) => (value ? [el('span', {}, label), el('span', {}, value)] : []);
    const d = data.device;
    $('inst-pc').replaceChildren(el('h2', {}, 'PC'), el('div', { class: 'kv-list imgp-kv' },
      ...kv('Name', d ? el('a', { href: `#device/${d.id}` }, d.displayName ?? d.hostname) : i.hostname ? `${i.hostname}, once it enrols` : 'Chosen by Windows'),
      ...kv('Model', pcModel(i)),
      ...kv('Serial', i.serial),
      ...kv('Network address', i.ip),
      ...kv('Disk', i.disk),
      ...kv('Image', i.imageId ? el('a', { href: `#image/${i.imageId}` }, `${i.imageName}${i.imageVersion ? ` · build ${i.imageVersion}` : ''}`) : i.imageName),
      ...kv('Group', d?.group),
      ...kv('Pre-staged', i.prestaged ? (i.prestaged === 'yes' ? 'Yes' : `Yes, as ${i.prestaged}`) : i.how === 'network' ? 'No' : null),
      ...kv('Approved by', i.approvedBy)));

    // Logs.
    const logs = [];
    if (d && admin) {
      const l = data.logs;
      if (l && (l.status === 'done' || l.status === 'failed'))
        logs.push(el('li', {}, icon('download', 'sm'), el('div', {}, el('a', { href: `/api/admin/imaging/installs/${i.id}/setup-logs` }, 'Windows setup logs (setupact.log, setuperr.log)'),
          el('span', { class: 'muted small block' }, `Read ${ago(l.completedAt).toLowerCase()}. `, el('button', { type: 'button', class: 'link-btn small', onclick: () => readSetupLogs(i) }, 'Read them again')))));
      else if (l) logs.push(el('li', {}, icon('clock', 'sm'), el('span', {}, `Windows setup logs: asked the PC ${ago(l.createdAt).toLowerCase()}, waiting for its next check-in.`)));
      else logs.push(el('li', {}, icon('download', 'sm'), el('div', {}, el('button', { type: 'button', class: 'link-btn', onclick: () => readSetupLogs(i) }, 'Get Windows setup logs from the PC'),
        el('span', { class: 'muted small block' }, 'setupact.log and setuperr.log, read from C:\\Windows\\Panther at its next check-in.'))));
    } else if (!d) logs.push(el('li', { class: 'muted small' }, 'Until the PC enrols, its logs stay on the PC: the installer shows what went wrong on its screen, and Windows setup writes C:\\Windows\\Panther\\setuperr.log.'));
    (data.run?.steps ?? []).forEach((s, n) => { if (s.hasOutput) logs.push(el('li', {}, icon('download', 'sm'), el('div', {}, el('a', { href: `/api/admin/imaging/installs/${i.id}/steps/${n}/output` }, `Step ${n + 1} output`), el('span', { class: 'muted small block' }, s.title)))); });
    $('inst-logs').replaceChildren(el('h2', {}, 'Logs'), logs.length ? el('ul', { class: 'inst-logs' }, ...logs) : el('p', { class: 'muted small' }, 'Nothing to download yet.'));
  }

  async function readSetupLogs(i) {
    await api(`imaging/installs/${i.id}/setup-logs`, { method: 'POST' });
    toast('Asked the PC for its setup logs. They arrive with its next check-in, usually within a minute.');
    renderInstallPage(i.id);
  }

  /** The image's after-install steps inside the timeline, with the failed step's output and what you can do. */
  function installSteps(i, run, admin) {
    const kindText = { script: 'script', library: 'script', app: 'app', package: 'package', capability: 'Windows capability', bitlocker: 'BitLocker', restart: 'restart' };
    const ic = { done: 'circle-check', failed: 'circle-x', skipped: 'skip-forward', running: 'refresh-cw', waiting: 'circle-dashed' };
    const rows = run.steps.map((s, n) => el('li', { class: `st-row ${s.status}` }, icon(ic[s.status] ?? 'circle-dashed', 'sm'),
      el('span', { class: 'grow' }, el('span', { class: 'st-title' }, `${n + 1}. ${s.title}`),
        el('span', { class: 'muted' }, ` · ${kindText[s.kind] ?? s.kind} · ${s.continueOnError ? 'carry on if it fails' : 'stop and tell me if it fails'}`)),
      el('span', { class: 'muted small' }, s.status === 'waiting' ? 'waiting' : s.status === 'skipped' ? 'skipped' : s.at ? new Date(s.at).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' }) : '')));
    const failed = run.status === 'failed' ? run.steps[run.current] : null;
    const current = run.steps[run.current];
    const out = failed?.output ?? (run.status === 'running' && current?.status === 'running' ? current.output : null);
    const actions = admin && (run.status === 'failed' || run.status === 'running') ? el('div', { class: 'row-actions left st-actions' },
      run.status === 'failed' ? el('button', { type: 'button', class: 'btn primary', onclick: () => installAction(i, 'retry') }, icon('rotate-ccw'), 'Try again') : null,
      el('button', { type: 'button', class: 'btn', onclick: () => installAction(i, 'skip') }, icon('skip-forward'), 'Skip this step'),
      failed && failed.kind === 'script' ? el('a', { class: 'btn', href: '#scripts' }, icon('pencil'), 'Edit the script') : null,
      el('button', { type: 'button', class: 'btn', onclick: () => installAction(i, 'stop') }, icon('square'), 'Stop the install')) : null;
    const extra = failed?.result && out && out !== failed.result ? `\n${failed.result}` : '';
    return el('div', { class: 'st-box' }, el('ul', { class: 'st-list' }, ...rows),
      out || failed?.message ? el('pre', { class: 'st-out' }, (out ?? failed.message) + extra) : null,
      actions);
  }

  // Pre-staged PCs: live status, add or edit one, import a list from an order, export.
  const PRE_STATE = {
    waiting: ['', 'clock', 'Waiting for it to start'],
    approval: ['warn', 'hand', 'Waiting for you at network start'],
    installing: ['live', 'refresh-cw', 'Installing'],
    stopped: ['bad', 'circle-x', 'Stopped'],
    installed: ['ok', 'check', 'Installed'],
  };
  const preMac = (m) => m.match(/../g).join(':');
  const preGroupName = (id) => state.groups.find((g) => g.id === id)?.name ?? 'Deleted group';

  function preStatus(p) {
    const st = p.status ?? { state: p.usedBy ? 'installed' : 'waiting' };
    const [cls, ico, label] = PRE_STATE[st.state] ?? PRE_STATE.waiting;
    const text = st.state === 'installed' ? `Installed${st.at ? ` ${monthDay(st.at)}` : ''}${st.deviceName ? ` as ${st.deviceName}` : ''}`
      : st.state === 'installing' && st.detail ? `${label} · ${st.detail}`
      : st.state === 'stopped' && st.detail ? `${label}: ${st.detail}`
      : st.detail && st.state === 'waiting' ? `${label} (${st.detail.toLowerCase()})` : label;
    const pill = el('span', { class: `pill ${cls}` }, icon(ico, 'sm'), text);
    if (st.state === 'installed' && st.deviceId) return el('a', { href: `#device/${st.deviceId}`, class: 'pill-link' }, pill);
    if (st.installId) return el('a', { href: `#install/${st.installId}`, class: 'pill-link' }, pill);
    return pill;
  }

  function renderPrestaged() {
    const admin = isFullAdmin();
    const imageName = (id) => imaging.images.find((i) => i.id === id)?.name ?? 'Deleted image';
    $('prestaged').replaceChildren(...imaging.prestaged.map((p) => el('tr', {},
      el('td', { class: 'name mono-ish' }, p.serial ?? preMac(p.mac), p.serial && p.mac ? el('span', { class: 'sub-line' }, preMac(p.mac)) : null),
      el('td', {}, p.name ?? el('span', { class: 'muted' }, "Image's naming")),
      el('td', {}, p.groupId ? preGroupName(p.groupId) : el('span', { class: 'muted' }, "Image's group")),
      el('td', {}, p.imageId ? imageName(p.imageId) : el('span', { class: 'muted' }, '— ask me')),
      el('td', {}, preStatus(p)),
      el('td', { class: 'small' }, p.replaces ? el('div', {}, 'Replaces ', p.replacesName ? el('a', { href: `#device/${p.replaces}` }, p.replacesName) : 'a removed PC') : null,
        p.note ? el('div', { class: p.replaces ? 'muted' : '' }, p.note) : null),
      el('td', { class: 'actions-cell' }, admin ? moreMenu([
        { label: 'Edit', icon: 'pencil', onclick: () => editPrestaged(p) },
        { label: 'Delete', icon: 'trash-2', danger: true, onclick: async () => {
          if (!await ask(`Delete ${p.name ?? p.serial ?? preMac(p.mac)}?`, 'It no longer gets this name, group or image when it starts. PCs already installed stay as they are.', { ok: 'Delete', danger: true })) return;
          await api(`imaging/prestaged/${p.id}`, { method: 'DELETE' });
          loadImaging();
        } },
      ], `Actions for ${p.serial ?? p.mac}`) : null))));
    $('no-prestaged').hidden = imaging.prestaged.length > 0;
    $('pre-export').disabled = !imaging.prestaged.length;
  }

  let editingPrestaged = null;
  async function editPrestaged(p) {
    editingPrestaged = p;
    $('pre-serial').value = p?.serial ?? '';
    $('pre-mac').value = p?.mac ? preMac(p.mac) : '';
    $('pre-name').value = p?.name ?? '';
    $('pre-note').value = p?.note ?? '';
    $('pre-group').replaceChildren(el('option', { value: '' }, "The image's group"), ...state.groups.map((g) => el('option', { value: g.id }, g.name)));
    $('pre-group').value = p?.groupId ?? '';
    $('pre-image').replaceChildren(el('option', { value: '' }, 'None: I approve each install'), ...imaging.images.map((i) => el('option', { value: i.id }, i.name)));
    $('pre-image').value = p?.imageId ?? '';
    // Enrolled PCs this one can take over from.
    const devices = (await api('devices').catch(() => [])).filter((d) => !d.revoked)
      .sort((a, b) => (a.displayName ?? a.hostname).localeCompare(b.displayName ?? b.hostname));
    $('pre-replaces').replaceChildren(el('option', { value: '' }, 'None: a new PC'),
      ...devices.map((d) => el('option', { value: d.id }, `${d.displayName ?? d.hostname}${d.groupName ? ` (${d.groupName})` : ''}`)));
    $('pre-replaces').value = p?.replaces && devices.some((d) => d.id === p.replaces) ? p.replaces : '';
    openDrawer($('pre-form'), p ? `Pre-staged: ${p.name ?? p.serial ?? preMac(p.mac)}` : 'Add a PC');
  }
  $('pre-open').addEventListener('click', () => editPrestaged(null));
  $('pre-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const body = {
      serial: $('pre-serial').value.trim() || null, mac: $('pre-mac').value.trim() || null, name: $('pre-name').value.trim() || null, note: $('pre-note').value.trim() || null,
      groupId: $('pre-group').value ? Number($('pre-group').value) : null, imageId: $('pre-image').value || null, replaces: $('pre-replaces').value || null,
    };
    await api(editingPrestaged ? `imaging/prestaged/${editingPrestaged.id}` : 'imaging/prestaged', { method: editingPrestaged ? 'PUT' : 'POST', body: JSON.stringify(body) });
    toast(editingPrestaged ? 'Saved.' : `Pre-staged ${body.name ?? body.serial ?? body.mac}.`, 'ok');
    closeDrawer();
    loadImaging();
  });

  $('pre-export').addEventListener('click', () => {
    const imageName = (id) => imaging.images.find((i) => i.id === id)?.name ?? '';
    csvDownload('prestaged-pcs', [['Serial', 'MAC address', 'Name', 'Group', 'Image', 'Note', 'Replaces', 'Status'],
      ...imaging.prestaged.map((p) => [p.serial ?? '', p.mac ? preMac(p.mac) : '', p.name ?? '', p.groupId ? preGroupName(p.groupId) : '', p.imageId ? imageName(p.imageId) : '',
        p.note ?? '', p.replacesName ?? '', p.status?.state === 'installed' ? `Installed as ${p.status.deviceName ?? ''}`.trim() : (PRE_STATE[p.status?.state] ?? PRE_STATE.waiting)[2]])]);
  });

  // Import a list: check it first (nothing is added), then add all of it, or only the rows without problems.
  $('pre-import').addEventListener('click', () => {
    $('pre-import-text').value = '';
    $('pre-import-file').value = '';
    $('pre-import-note').value = '';
    $('pre-import-group').replaceChildren(el('option', { value: '' }, "The image's group"), ...state.groups.map((g) => el('option', { value: g.id }, g.name)));
    $('pre-import-image').replaceChildren(el('option', { value: '' }, 'None: I approve each install'), ...imaging.images.map((i) => el('option', { value: i.id }, i.name)));
    $('pre-import-result').replaceChildren();
    openDrawer($('pre-import-form'), 'Import a list of PCs');
  });
  $('pre-import-file').addEventListener('change', async () => {
    const file = $('pre-import-file').files[0];
    if (!file) return;
    if (file.size > 1024 * 1024) { showNotice('That file is too big: a list of PCs is under 1 MB.'); return; }
    $('pre-import-text').value = (await file.text()).replace(/^\ufeff/, '');
    preImport(true);
  });
  $('pre-import-check').addEventListener('click', () => preImport(true));
  $('pre-import-text').addEventListener('input', () => $('pre-import-result').replaceChildren());

  async function preImport(preview, skipBad = false) {
    const body = { text: $('pre-import-text').value, preview, skipBad, groupId: $('pre-import-group').value ? Number($('pre-import-group').value) : null,
      imageId: $('pre-import-image').value || null, note: $('pre-import-note').value.trim() || null };
    const r = await api('imaging/prestaged/import', { method: 'POST', body: JSON.stringify(body) });
    if (!preview) {
      toast(`Pre-staged ${plural(r.added, 'PC')}${r.bad ? `. ${plural(r.bad, 'row')} with problems left out` : ''}.`, 'ok');
      closeDrawer();
      loadImaging();
      return;
    }
    const rows = r.rows.map((x) => el('tr', { class: x.problem ? 'bad-row' : null },
      el('td', { class: 'muted' }, String(x.line)),
      el('td', { class: 'name' }, x.serial ?? x.mac ?? '–', x.serial && x.mac ? el('span', { class: 'sub-line' }, x.mac) : null),
      el('td', {}, x.name ?? el('span', { class: 'muted' }, "Image's naming")),
      el('td', {}, x.group ?? el('span', { class: 'muted' }, "Image's group")),
      el('td', {}, x.image ?? el('span', { class: 'muted' }, 'Ask me')),
      el('td', { class: x.problem ? 'bad' : 'ok' }, x.problem ?? (x.replaces ? `OK, replaces ${x.replaces}` : 'OK'))));
    $('pre-import-result').replaceChildren(
      el('div', { class: `callout ${r.bad ? (r.good ? 'warn' : 'bad') : 'ok'}` }, icon(r.bad ? 'triangle-alert' : 'circle-check', 'sm'),
        el('span', {}, r.bad ? `${plural(r.good, 'PC')} ready to add. ${plural(r.bad, 'row')} ${r.bad === 1 ? 'has a problem' : 'have problems'}: fix ${r.bad === 1 ? 'it' : 'them'} in the list and check again, or add only the PCs without problems.`
          : `${plural(r.good, 'PC')} ready to add. Nothing has been added yet.`)),
      el('div', { class: 'table-wrap' }, el('table', { class: 'pre-import-table' },
        el('thead', {}, el('tr', {}, el('th', {}, 'Line'), el('th', {}, 'Serial or address'), el('th', {}, 'Name'), el('th', {}, 'Group'), el('th', {}, 'Image'), el('th', {}, 'Check'))),
        el('tbody', {}, ...rows))),
      r.good ? el('div', { class: 'row-actions left' },
        el('button', { type: 'button', class: 'btn primary', onclick: () => preImport(false, r.bad > 0) },
          r.bad ? `Add ${plural(r.good, 'PC')} without problems` : `Add ${plural(r.good, 'PC')}`)) : null);
  }

  // Driver packs for particular models
  function editDriverModels(d) {
    const box = el('textarea', { rows: 5, spellcheck: 'false', placeholder: 'Latitude 5440\nOptiPlex 7010\n21JK' }, (d.models ?? []).join('\n'));
    const form = el('form', { class: 'dest-form' },
      el('p', { class: 'muted small' }, "One model per line, as Windows shows it (System Information, System Model). Part of the name is enough: \"Latitude 5440\" matches \"Latitude 5440 2-in-1\". With models set, the pack is added only to those PCs as they install, when the image has that turned on."),
      el('label', {}, 'Models', box),
      el('div', { class: 'row-actions left' }, el('button', { type: 'submit', class: 'btn primary' }, 'Save')));
    form.addEventListener('submit', async (e) => {
      e.preventDefault();
      await api(`imaging/drivers/${d.id}`, { method: 'PUT', body: JSON.stringify({ name: d.name, models: box.value.split('\n').map((m) => m.trim()).filter(Boolean) }) });
      closeDrawer();
      await loadImaging();
      loadDrivers();
    });
    openDrawer(form, `Models for ${d.name}`);
  }

  // After-install steps
  const stepKinds = [
    ['app', 'Install an app'], ['package', 'Install one of your packages'], ['capability', 'Add a Windows extra'],
    ['bitlocker', 'Turn on BitLocker'], ['library', 'Run a ready-made fix'], ['script', 'Run one of your scripts'], ['restart', 'Restart'],
  ];
  // Install an app: type its name, like on the Apps page.
  function appPicker(id) {
    const known = imaging.stepChoices.apps.find((a) => a.id.toLowerCase() === (id ?? '').toLowerCase());
    const ref = el('input', { type: 'hidden', class: 'step-ref', value: id ?? '' });
    const box = el('input', { type: 'search', autocomplete: 'off', spellcheck: 'false', 'aria-label': 'App', placeholder: 'Type an app name, like Chrome',
      value: known?.name ?? id ?? '', role: 'combobox', 'aria-expanded': 'false', required: true });
    const list = el('ul', { class: 'pick-list', role: 'listbox', hidden: true, id: `pick-${Math.random().toString(36).slice(2)}` });
    box.addEventListener('input', () => { ref.value = ''; });
    librarySearch(box, list, (a) => { box.value = a.name; ref.value = a.id; });
    return el('div', { class: 'picker' }, box, list, ref);
  }
  // Which PCs a step is for: every PC, laptops, desktops, PCs with a TPM, some models, or names that start a certain way.
  const STEP_WHEN = [['', 'Every PC'], ['laptop', 'Laptops only'], ['desktop', 'Desktops only'], ['tpm', 'Has a TPM'], ['model', 'Model is…'], ['name', 'Name starts with…']];
  function whenPicker(when) {
    const kind = el('select', { class: 'step-when-kind', 'aria-label': 'Which PCs' }, ...STEP_WHEN.map(([v, t]) => el('option', { value: v, selected: v === (when?.kind ?? '') ? '' : null }, t)));
    const value = el('input', { class: 'step-when-value', 'aria-label': 'Which', maxlength: 200, spellcheck: 'false', value: when?.value ?? '' });
    const fill = () => {
      value.hidden = !['model', 'name'].includes(kind.value);
      value.placeholder = kind.value === 'model' ? 'Latitude 7450, OptiPlex' : 'LAP-, DESK-';
      value.required = !value.hidden;
    };
    kind.addEventListener('change', fill);
    fill();
    return el('div', { class: 'step-when' }, kind, value);
  }
  const readWhen = (row) => {
    const kind = row.querySelector('.step-when-kind').value;
    return kind ? { kind, value: ['model', 'name'].includes(kind) ? row.querySelector('.step-when-value').value.trim() || null : null } : null;
  };
  /** Up, down and remove for a row, and the numbers and empty notes kept right. */
  function rowMoves(row, list) {
    const after = () => renumberPhases();
    return el('div', { class: 'step-moves' },
      el('button', { type: 'button', class: 'btn small ghost', 'aria-label': 'Move up', title: 'Move up', onclick: () => { row.previousElementSibling?.before(row); after(); } }, icon('arrow-up')),
      el('button', { type: 'button', class: 'btn small ghost', 'aria-label': 'Move down', title: 'Move down', onclick: () => { row.nextElementSibling?.after(row); after(); } }, icon('arrow-down')),
      el('button', { type: 'button', class: 'btn small ghost', 'aria-label': 'Remove', title: 'Remove', onclick: () => { row.remove(); after(); } }, icon('x')));
  }
  function renumberPhases() {
    for (const id of ['if-steps', 'if-signin']) [...$(id).children].forEach((r, n) => { const b = r.querySelector('.step-num'); if (b) b.textContent = n + 1; });
    $('if-steps-none').hidden = $('if-steps').children.length > 0;
    $('if-signin-none').hidden = $('if-signin').children.length > 0;
  }
  function stepRow(step = { kind: 'app', ref: null, continueOnError: false }) {
    const kind = el('select', { class: 'step-kind', 'aria-label': 'Step' }, ...stepKinds.map(([v, t]) => el('option', { value: v }, t)));
    kind.value = step.kind;
    const what = el('span', { class: 'step-what' });
    const fill = () => {
      const same = kind.value === step.kind;
      const choices = { package: imaging.stepChoices.packages, script: imaging.stepChoices.scripts, library: imaging.stepChoices.library }[kind.value];
      if (kind.value === 'app') {
        what.replaceChildren(appPicker(same ? step.ref : null));
      } else if (kind.value === 'capability') {
        const caps = imaging.stepChoices.capabilities;
        const pick = el('select', { class: 'step-ref', 'aria-label': 'Which' }, ...caps.map((c) => el('option', { value: c.name }, c.title)));
        if (same && step.ref && !caps.some((c) => c.name === step.ref)) pick.append(el('option', { value: step.ref }, step.ref));
        if (same && step.ref) pick.value = step.ref;
        what.replaceChildren(pick);
      } else if (kind.value === 'bitlocker') {
        what.replaceChildren(el('span', { class: 'muted small' }, 'Encrypts the Windows drive with the TPM; DeviceHaven keeps the recovery key. Pro and above.'));
      } else if (choices) {
        const pick = el('select', { class: 'step-ref', 'aria-label': 'Which' }, ...choices.map((c) => el('option', { value: c.id }, c.name)));
        if (!choices.length) pick.append(el('option', { value: '' }, kind.value === 'package' ? 'No packages yet: make them on the Packages page' : 'None yet'));
        if (step.ref && kind.value === step.kind) pick.value = step.ref;
        what.replaceChildren(pick);
      } else what.replaceChildren(el('span', { class: 'muted small' }, 'Nobody is signed in on a new PC, so it restarts straight away.'));
    };
    kind.addEventListener('change', fill);
    fill();
    const fails = el('select', { class: 'step-continue', 'aria-label': 'If it fails' },
      el('option', { value: 'stop', selected: step.continueOnError ? null : '' }, 'Stop and tell me'),
      el('option', { value: 'go', selected: step.continueOnError ? '' : null }, 'Keep going'));
    const row = el('div', { class: 'phase-row step' }, el('span', { class: 'step-num' }),
      el('div', { class: 'step-main' }, kind, what), whenPicker(step.when), fails);
    row.append(rowMoves(row));
    return row;
  }
  function signInRow(c = { name: '', command: '', when: null }) {
    const name = el('input', { class: 'signin-name', 'aria-label': 'Name', placeholder: 'What it does, like Map the shared drives', maxlength: 100, required: true, value: c.name });
    const command = el('textarea', { class: 'signin-command', 'aria-label': 'PowerShell', rows: 2, spellcheck: 'false', maxlength: 8000, required: true,
      placeholder: 'PowerShell, run as the person: net use S: \\\\files\\shared /persistent:yes' });
    command.value = c.command;
    const row = el('div', { class: 'phase-row signin' }, el('span', { class: 'step-num' }),
      el('div', { class: 'step-main' }, name, command), whenPicker(c.when), el('span', { class: 'muted small' }, 'Keep going'));
    row.append(rowMoves(row));
    return row;
  }
  $('if-step-add').addEventListener('click', () => { $('if-steps').append(stepRow()); renumberPhases(); });
  $('if-signin-add').addEventListener('click', () => { $('if-signin').append(signInRow()); renumberPhases(); });

  /** Phase 1, from the Join and enrol tab as it stands (saved or not), and the apps the image's group adds. */
  function drawAfterInstall() {
    const groupName = $('if-group').selectedOptions[0]?.textContent ?? 'the image\'s group';
    const row = (ico, title, sub, who, fails) => el('div', { class: 'phase-row fixed' }, el('span', { class: 'step-num dot' }),
      el('div', { class: 'step-main' }, el('strong', {}, icon(ico, 'sm'), ` ${title}`), sub ? el('span', { class: 'muted small' }, sub) : null),
      el('span', {}, who), el('span', { class: 'small' }, fails), el('span'));
    const rows = [];
    if ($('if-enroll').checked) rows.push(row('badge-check', 'Install DeviceHaven and enrol', `Into group ${groupName}, so its policies and required apps follow`, 'Every PC', 'Always'));
    if ($('if-domain').checked && $('if-domain-name').value.trim())
      rows.push(row('network', `Join ${$('if-domain-name').value.trim()}`, [$('if-domain-ou').value.trim(), 'needs a network cable or the Wi-Fi below'].filter(Boolean).join(' · '), 'Every PC', 'Setup stops if it fails'));
    if ($('if-wifi').checked && $('if-ssid').value.trim()) rows.push(row('wifi', `Add Wi-Fi ${$('if-ssid').value.trim()}`, `${$('if-wifi-sec').selectedOptions[0]?.textContent ?? ''} · so PCs without a cable can enrol`, 'Every PC', 'Always'));
    $('if-phase1').replaceChildren(...(rows.length ? rows : [el('p', { class: 'muted small phase-empty' }, 'Nothing: Windows sets up with no enrolment, domain or Wi-Fi. Turn those on in Join and enrol.')]));
    if (!$('if-enroll').checked) { $('if-group-apps').hidden = true; return; }
    const groupId = $('if-group').value;
    api(`imaging/group-apps/${groupId}`).then((apps) => {
      if ($('if-group').value !== groupId) return;
      $('if-group-apps').hidden = !apps.length;
      const names = apps.slice(0, 6).map((a) => a.name).join(', ') + (apps.length > 6 ? ` and ${apps.length - 6} more` : '');
      $('if-group-apps').replaceChildren(icon('info', 'sm'), el('span', {}, el('strong', {}, 'Also installed: '),
        `the ${plural(apps.length, 'app')} Required for group ${groupName} (${names}) install as well, like on any PC in the group. `, el('a', { href: '#apps' }, 'Apps')));
    }).catch(() => { $('if-group-apps').hidden = true; });
  }

  // ---------- Network boot: Set up, PCs waiting, Rules ----------
  let netTimer = null;
  let netTab = 'setup';
  // Unsaved rules, so the regular refresh doesn't put the old ones back under you.
  let netRules = null;
  // What you picked for each waiting PC (image, disk, name, group), kept across refreshes.
  const netPicks = {};
  const NET_TABS = [['setup', 'Set up'], ['waiting', 'PCs waiting'], ['rules', 'Rules']];

  async function loadNetwork() {
    const n = await api('imaging/network');
    // A PC keeps a group this page may not have heard of yet.
    if (n.sessions.some((x) => x.suggestedGroupId && !state.groups.some((g) => g.id === x.suggestedGroupId))) state.groups = await api('groups').catch(() => state.groups);
    imagingNet = n;
    const waitingNow = n.sessions.filter((x) => x.status === 'waiting').length;
    $('nav-netwait').textContent = waitingNow;
    $('nav-netwait').hidden = !waitingNow;
    // Every PC that asked for boot files, how far it got, and each file it asked for.
    const attempts = n.attempts ?? [];
    $('net-attempts').replaceChildren(...attempts.map((a) => el('tr', {},
      el('td', { class: 'name' }, a.ip),
      el('td', {}, ago(a.lastSeen)),
      el('td', { class: a.state === 'stopped' ? 'warn' : a.state === 'ok' ? 'ok' : '' }, a.stage,
        a.advice ? el('div', { class: 'muted small' }, a.advice) : null),
      el('td', {}, el('details', {}, el('summary', {}, plural(a.files.length, 'file')),
        el('ul', { class: 'small plain-list' }, ...a.files.map((f) => el('li', {},
          el('code', {}, f.name || '(refused)'), ` ${f.outcome}${f.size ? ` (${(f.size / 1024).toLocaleString(undefined, { maximumFractionDigits: 0 })} KB)` : ''}`))))))));
    $('net-attempts-none').hidden = attempts.length > 0;
    drawNetPage(false);
    renderImagingOverview();
    clearTimeout(netTimer);
    if (n.settings.enabled || n.bootSources.some((b) => b.status.state === 'preparing')) netTimer = setTimeout(() => { if (!$('view-imaging').hidden) loadNetwork().catch(() => {}); }, 4000);
  }

  /** The Network boot page. A refresh leaves alone what you're typing in, and Rules you haven't saved. */
  function drawNetPage(force = true) {
    const n = imagingNet;
    if (!n || $('net-page').classList.contains('img-off') && !force) return;
    const waiting = n.sessions.filter((x) => x.status === 'waiting');
    $('net-tabs').replaceChildren(...NET_TABS.map(([k, label]) => el('button', { type: 'button', role: 'tab', 'aria-selected': String(k === netTab), class: k === netTab ? 'active' : null,
      onclick: () => { netTab = k; if (k === 'rules') netRules = null; drawNetPage(); } },
      k === 'waiting' ? `${label} (${waiting.length})` : label)));
    const pane = $('net-pane');
    if (!force && (pane.contains(document.activeElement) && document.activeElement !== document.body || (netTab === 'rules' && netRules))) return;
    pane.replaceChildren(netTab === 'setup' ? netSetupPane(n) : netTab === 'waiting' ? netWaitingPane(n) : netRulesPane(n));
  }

  // ---------- Drivers by model ----------
  let drvData = null, drvTimer = null, drvDoneCount = -1;
  const DRV_MARK = { Dell: 'DE', HP: 'HP', Lenovo: 'LE', Microsoft: 'MS', virtual: 'VM' };
  const DRV_STEP = { sent: 'Waiting for the PC', downloading: 'Downloading', checking: 'Checking the download', extracting: 'Unpacking', zipping: 'Zipping', uploading: 'Sending to DeviceHaven', done: 'Added', failed: 'Failed' };
  const drvRunning = (j) => j.step !== 'done' && j.step !== 'failed';
  const drvTitle = (vendor, model) => model.toLowerCase().startsWith(`${vendor} `.toLowerCase()) ? model : `${vendor} ${model}`;
  const monthYear = (iso) => iso ? new Date(iso).toLocaleDateString(undefined, { month: 'short', year: 'numeric' }) : '';

  async function loadDrivers() {
    clearTimeout(drvTimer);
    try { drvData = await api('imaging/drivers/models'); } catch { return; }
    const done = drvData.jobs.filter((j) => j.step === 'done').length;
    if (drvDoneCount >= 0 && done !== drvDoneCount && imaging) { imaging = await api('imaging'); }
    drvDoneCount = done;
    drawDriversPage();
    if (drvData.jobs.some(drvRunning) && !$('drv-page').classList.contains('img-off')) drvTimer = setTimeout(loadDrivers, 4000);
  }

  function drvMark(vendor, label) {
    const text = DRV_MARK[vendor] ?? ((label || '?').replace(/[^A-Za-z0-9]/g, '').slice(0, 2).toUpperCase() || '?');
    return el('span', { class: `app-icon drv-mark ${DRV_MARK[vendor] ? `v-${vendor.toLowerCase()}` : 'v-other'}`, 'aria-hidden': 'true' }, text);
  }

  /** Where a pack goes: into images that include it, or onto PCs of its models as they install. */
  function drvAdded(d) {
    const images = imaging?.images ?? [];
    const inImages = images.filter((i) => i.settings.driverIds.includes(d.id)).map((i) => i.name);
    if (inImages.length) return `In the image${inImages.length > 1 ? 's' : ''} ${inImages.join(', ')}`;
    if (!d.models?.length) return 'Not in an image yet';
    return images.some((i) => i.settings.modelDrivers) ? 'At install' : 'At install (turn it on in an image)';
  }

  function drvPackText(d) {
    if (!d) return '—';
    return d.source ? `${d.source.vendor}, ${monthYear(d.source.released)}${d.source.version && !/^\d{4}-/.test(d.source.version) ? ` (${d.source.version})` : ''}`
      : `Uploaded by ${d.addedBy}, ${monthYear(d.addedAt)}`;
  }

  function drvStatus(row, job) {
    const admin = isFullAdmin();
    const get = (label, cls, ico) => admin && row.available
      ? el('button', { type: 'button', class: `pill pill-button ${cls}`, title: `Get ${row.available.vendor}'s pack (${row.available.os}, ${bytes(row.available.sizeBytes)})`, onclick: () => openGetPacks([row.key]) }, icon(ico, 'sm'), label)
      : el('span', { class: `pill ${cls}` }, icon(ico, 'sm'), label);
    if (job && drvRunning(job)) return el('span', { class: 'pill live' }, icon('download', 'sm'), `${DRV_STEP[job.step]}${job.percent != null ? ` ${job.percent}%` : '…'}`);
    switch (row.status) {
      case 'current': return el('span', { class: 'pill ok' }, icon('check', 'sm'), 'Up to date');
      case 'newer': return get(`Newer from ${row.available.vendor} · ${monthYear(row.available.released)}`, 'info', 'download');
      case 'own': return el('span', { class: 'pill' }, icon('info', 'sm'), 'Your own pack');
      case 'available': return get(`Get it from ${row.available.vendor} · ${monthYear(row.available.released)}`, 'info', 'download');
      case 'virtual': return el('span', { class: 'pill' }, icon('info', 'sm'), 'Virtual machine: Windows has its drivers');
      default: return el('span', { class: 'pill warn' }, icon('triangle-alert', 'sm'),
        row.vendor === 'Microsoft' ? 'No pack: get it from Microsoft' : row.vendor ? `No pack in ${row.vendor}'s catalog` : 'No pack');
    }
  }

  function drvRowMenu(packs, row) {
    if (!isFullAdmin()) return null;
    const items = [];
    if (row?.available) items.push({ label: `Get ${row.available.vendor}'s pack`, icon: 'download', onclick: () => openGetPacks([row.key]) });
    for (const d of packs) {
      if (!d.source) items.push({ label: packs.length > 1 ? `Set models: ${d.name}` : 'Set models', icon: 'pencil', onclick: () => editDriverModels(d) });
      items.push({ label: packs.length > 1 ? `Delete ${d.name}` : 'Delete pack', icon: 'trash-2', danger: true, onclick: () => deleteDriverPacks([d]) });
    }
    return items.length ? moreMenu(items, `Actions for ${row?.model ?? packs[0]?.name}`) : null;
  }

  function drawDriversPage() {
    if (!$('drv-page') || !imaging) return;
    const admin = isFullAdmin();
    const data = drvData ?? { models: [], jobs: [], catalogs: [] };
    const packs = imaging.drivers;
    const byId = new Map(packs.map((d) => [d.id, d]));
    const used = new Set(data.models.flatMap((m) => m.packIds));
    const picked = () => [...$('driver-packs').querySelectorAll('input[type=checkbox]:checked')].flatMap((b) => b.value.split(',')).map((id) => byId.get(id)).filter(Boolean);
    const box = (ids, label) => ids.length && admin ? el('input', { type: 'checkbox', value: ids.join(','), 'aria-label': `Select ${label}`, onchange: () => drawCmds() }) : null;
    const needing = data.models.filter((m) => m.status === 'available' || m.status === 'newer');

    const drawCmds = () => $('drv-cmds').replaceChildren(...[
      admin ? updateCmd('Get packs for my models', 'download', () => openGetPacks(), !data.models.some((m) => m.available)) : null,
      admin ? updateCmd('Upload a pack', 'upload', () => openDrawer($('drv-form'), 'Upload a driver pack')) : null,
      el('span', { class: 'sep' }),
      admin ? updateCmd('Check for newer', 'refresh-cw', checkDriverCatalogs) : null,
      admin ? updateCmd('Delete', 'trash-2', () => deleteDriverPacks(picked()), picked().length === 0) : null,
    ].filter(Boolean));

    const rows = data.models.map((m) => {
      const mine = m.packIds.map((id) => byId.get(id)).filter(Boolean);
      const job = data.jobs.find((j) => m.available && j.url === m.available.url && drvRunning(j));
      const maker = m.vendor && m.vendor !== 'virtual' ? m.vendor : (m.manufacturer || '');
      const title = m.vendor === 'Lenovo' && m.available ? drvTitle('Lenovo', m.available.model) : m.vendor === 'virtual' || !maker || m.model.toLowerCase().startsWith(maker.toLowerCase()) ? m.model : `${maker} ${m.model}`;
      const sub = m.vendor === 'Lenovo' && m.available ? m.model : m.vendor === 'virtual' ? m.manufacturer : null;
      return el('tr', {},
        el('td', { class: 'check-col' }, box(mine.map((d) => d.id), title)),
        el('td', {}, el('div', { class: 'app-cell' }, drvMark(m.vendor, maker), el('div', {}, el('span', { class: 'name drv-name' }, title),
          sub ? el('div', { class: 'muted small' }, sub) : null))),
        el('td', {}, plural(m.pcs, 'PC')),
        el('td', {}, mine.length ? mine.map((d, i) => el('div', { class: i ? 'muted small' : null }, drvPackText(d))) : '—'),
        el('td', { class: 'drv-status' }, drvStatus(m, job)),
        el('td', {}, mine.length ? drvAdded(mine[0]) : '—'),
        el('td', { class: 'actions-cell' }, drvRowMenu(mine, m)));
    });
    // Packs for every PC, and packs for models no PC has now.
    for (const d of packs.filter((p) => !used.has(p.id))) {
      rows.push(el('tr', {},
        el('td', { class: 'check-col' }, box([d.id], d.name)),
        el('td', {}, el('div', { class: 'app-cell' }, drvMark(d.source?.vendor, d.name), el('div', {}, el('span', { class: 'name drv-name' }, d.models?.length ? d.name : `${d.name} (every PC)`),
          d.models?.length ? el('div', { class: 'muted small' }, `For ${d.models.slice(0, 3).join(', ')}${d.models.length > 3 ? ` and ${d.models.length - 3} more` : ''}`) : null))),
        el('td', {}, d.models?.length ? 'None now' : 'All'),
        el('td', {}, drvPackText(d)),
        el('td', { class: 'drv-status' }, d.source ? el('span', { class: 'pill' }, icon('info', 'sm'), 'No PC of this model now') : el('span', { class: 'pill' }, icon('info', 'sm'), 'Your own pack')),
        el('td', {}, drvAdded(d)),
        el('td', { class: 'actions-cell' }, drvRowMenu([d], null))));
    }
    if (!rows.length) rows.push(el('tr', {}, el('td', { colspan: 7, class: 'muted empty-cell' },
      'No PC has sent its model yet. Models show here as PCs report in; you can also upload a pack.')));
    $('driver-packs').replaceChildren(...rows);
    $('drv-all').hidden = !admin;
    $('drv-all').checked = false;
    $('drv-all').onchange = () => { $('driver-packs').querySelectorAll('input[type=checkbox]').forEach((b) => { b.checked = $('drv-all').checked; }); drawCmds(); };
    drawCmds();

    // Packs being fetched, and ones that failed lately.
    const jobs = data.jobs.filter((j) => drvRunning(j) || (j.step === 'failed' && Date.now() - new Date(j.finishedAt) < 86400000));
    $('drv-jobs').replaceChildren(...jobs.map((j) => el('div', { class: `drv-job ${j.step === 'failed' ? 'failed' : ''}` },
      icon(j.step === 'failed' ? 'triangle-alert' : 'download', 'sm'),
      el('div', { class: 'drv-job-text' }, el('div', {}, el('strong', {}, drvTitle(j.vendor, j.model)), ` on ${j.hostname}: ${DRV_STEP[j.step]}${j.percent != null ? ` ${j.percent}%` : ''}`),
        j.message && j.step !== 'downloading' ? el('div', { class: 'muted small' }, j.message) : null,
        j.percent != null && drvRunning(j) ? el('progress', { max: 100, value: j.percent }) : null),
      el('span', { class: 'muted small' }, `Started ${ago(j.startedAt).toLowerCase()}`))));

    const checked = data.catalogs.filter((c) => c.checkedAt);
    const problems = data.catalogs.filter((c) => c.problem).map((c) => c.problem);
    $('drv-catalogs').replaceChildren(
      checked.length ? `Dell, HP and Lenovo catalogs checked ${ago(checked.map((c) => c.checkedAt).sort()[0]).toLowerCase()}.` : 'DeviceHaven hasn\'t read the Dell, HP and Lenovo catalogs yet; they\'re fetched once a day.',
      needing.length ? ` ${plural(needing.length, 'model')} can get a pack from the maker.` : '',
      ...problems.map((p) => el('div', { class: 'warn-text' }, p)));
  }

  async function checkDriverCatalogs() {
    toast('Checking Dell, HP and Lenovo for newer packs…');
    try { drvData = await api('imaging/drivers/check', { method: 'POST' }); } catch { return; }
    drawDriversPage();
    const newer = drvData.models.filter((m) => m.status === 'newer').length;
    if (drvData.problems.length) showNotice(drvData.problems.join(' '));
    else toast(newer ? `${plural(newer, 'model')} ${newer === 1 ? 'has' : 'have'} a newer pack.` : 'Every pack is the latest from its maker.', 'ok');
  }

  async function deleteDriverPacks(list) {
    if (!list.length) return;
    const images = imaging.images.filter((i) => list.some((d) => i.settings.driverIds.includes(d.id))).map((i) => i.name);
    if (!await ask(list.length === 1 ? `Delete ${list[0].name}?` : `Delete ${plural(list.length, 'driver pack')}?`,
      images.length ? `Images built with ${list.length === 1 ? 'it' : 'them'} keep their drivers, but ${images.join(', ')} can't be built again until you take ${list.length === 1 ? 'it' : 'them'} out.` : 'PCs of those models then install with Windows\' own drivers until you add a pack again.',
      { ok: 'Delete', danger: true })) return;
    for (const d of list) { try { await api(`imaging/drivers/${d.id}`, { method: 'DELETE' }); } catch { break; } }
    imaging = await api('imaging');
    loadDrivers();
  }

  async function openGetPacks(keys = null) {
    const data = drvData;
    if (!data) return;
    try { state.devices = await api('devices'); } catch { /* keep the list we have */ }
    const fetchers = state.devices.filter((d) => !d.revoked && /windows/i.test(d.osName) && d.scriptsAllowed !== false)
      .sort((a, b) => (isOnline(b) - isOnline(a)) || a.hostname.localeCompare(b.hostname));
    const pick = $('drv-get-pc');
    pick.replaceChildren(...(fetchers.length ? fetchers.map((d) => el('option', { value: d.id }, `${d.displayName || d.hostname}${isOnline(d) ? '' : ` (seen ${ago(d.lastSeen).toLowerCase()})`}`))
      : [el('option', { value: '' }, 'No Windows PC with scripts allowed')]));
    const remembered = localStorage.getItem('dh.driverFetcher');
    if (remembered && fetchers.some((d) => d.id === remembered)) pick.value = remembered;
    const choices = data.models.filter((m) => m.available);
    $('drv-get-list').replaceChildren(...choices.map((m) => {
      const on = keys ? keys.includes(m.key) : m.status === 'available' || m.status === 'newer';
      return el('label', { class: 'check' }, el('input', { type: 'checkbox', value: m.key, checked: on ? '' : null }),
        el('span', {}, drvTitle(m.available.vendor, m.available.model), el('span', { class: 'muted small' },
          ` · ${m.available.os}, ${monthYear(m.available.released)}${m.available.sizeBytes ? `, ${bytes(m.available.sizeBytes)}` : ''}${m.status === 'current' ? ' · you have it' : m.status === 'newer' ? ' · newer than yours' : ''}`)));
    }));
    openDrawer($('drv-get-form'), keys?.length === 1 ? 'Get the maker\'s pack' : 'Get packs for my models');
  }
  $('drv-get-cancel').addEventListener('click', () => closeDrawer());
  $('drv-get-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const models = [...$('drv-get-list').querySelectorAll('input:checked')].map((b) => b.value);
    if (!models.length) { showNotice('Choose at least one pack.'); return; }
    if (!$('drv-get-pc').value) { showNotice('Choose the PC that fetches the packs.'); return; }
    localStorage.setItem('dh.driverFetcher', $('drv-get-pc').value);
    try {
      const jobs = await api('imaging/drivers/fetch', { method: 'POST', body: JSON.stringify({ deviceId: $('drv-get-pc').value, models }) });
      toast(`Sent ${plural(jobs.length, 'pack')} to ${jobs[0].hostname} to fetch.`, 'ok');
      closeDrawer();
      loadDrivers();
    } catch { /* message shown */ }
  });

  const netImages = () => imaging?.images.filter((i) => i.builtVersion > 0) ?? [];

  function copyBox(label, value) {
    return el('div', { class: 'copy-box' }, el('span', { class: 'muted' }, label), el('code', {}, value),
      el('button', { type: 'button', class: 'btn small ghost', 'aria-label': `Copy ${label}`, title: 'Copy', onclick: () => copyText(value, label) }, icon('copy')));
  }

  function netSetupPane(n) {
    const admin = isFullAdmin();
    const peLabel = (b) => b.status.state === 'ready' ? b.name
      : b.status.state === 'preparing' ? `${b.name} (getting ready…)` : `${b.name} (${b.status.state === 'failed' ? 'failed' : 'unavailable'})`;
    const chosen = n.bootSources.find((b) => b.id === n.settings.bootSourceId) ?? n.bootSources[0];
    const pick = el('select', { 'aria-label': 'Windows PE from', disabled: !admin || !n.bootSources.length ? '' : null },
      ...(n.bootSources.length ? n.bootSources.map((b) => el('option', { value: b.id, selected: b.id === chosen?.id ? '' : null }, peLabel(b)))
        : [el('option', { value: '' }, 'Upload a Windows ISO first')]));
    const on = el('input', { type: 'checkbox', class: 'switch', 'aria-label': 'Answer PCs starting from the network', checked: n.settings.enabled ? '' : null, disabled: admin ? null : '' });
    const save = async (enabled) => {
      try {
        const r = await api('imaging/network', { method: 'PUT', body: JSON.stringify({ enabled, bootSourceId: pick.value || null }) });
        const name = pick.selectedOptions[0]?.textContent ?? '';
        toast(!enabled ? 'Network boot is off.' : r.running ? `Network boot is on. PCs get Windows PE from ${name}.`
          : `Saved, but network boot isn't running: ${r.problem ?? 'see Set up.'}`, enabled && !r.running ? 'error' : 'ok');
      } catch { on.checked = n.settings.enabled; }
      loadNetwork();
    };
    on.addEventListener('change', () => save(on.checked));
    pick.addEventListener('change', () => { if (n.settings.enabled) save(true); });
    const addr = n.addresses[0] ?? 'this server\'s address';
    const peNote = n.bootProblem ?? (chosen && chosen.status.state !== 'ready'
      ? (chosen.status.state === 'preparing' ? 'Getting ready, usually a minute or two after the ISO is added.' : (chosen.status.message ?? '').replace(/ \[[0-9a-f]{8}\]$/, '')) : null);
    const onText = n.problem ? `Not running: ${n.problem}`
      : n.settings.enabled ? `This server answers PCs that start from the network (usually F12 at power-on) on ${n.addresses.join(' or ') || addr}.`
      : !n.bootSources.length ? 'Upload a Windows ISO first: PCs start with its Windows PE.' : 'PCs that start from the network get no answer from this server.';

    // Is it working? From the last PC that asked for boot files.
    const last = (n.attempts ?? [])[0];
    const working = !last
      ? readyItem('wait', 'No PC has tried yet', 'Start a PC from the network (usually F12 at power-on). It shows here as soon as it asks for its boot files.', ['Network starts', '#netstarts'])
      : last.state === 'ok' ? readyItem('ok', `Yes: ${last.ip} got all its boot files ${ago(last.lastSeen)}`, 'Every step from the router to Windows PE worked.', ['Network starts', '#netstarts'])
      : last.state === 'stopped' ? readyItem('bad', `${last.ip} stopped ${ago(last.lastSeen)}: ${last.stage}`, last.advice, ['Network starts', '#netstarts'])
      : readyItem('wait', `${last.ip} is starting now: ${last.stage}`, null, ['Network starts', '#netstarts']);

    const rules = n.rules;
    const def = netImages().find((i) => i.id === rules.defaultImageId);
    return el('div', { class: 'net-setup' },
      ringSec('power', '1. Turn it on', null,
        ringRow('Answer PCs starting from the network', null,
          el('label', { class: 'switch-label' }, on, el('strong', {}, n.settings.enabled ? 'On' : 'Off')),
          el('span', { class: `small ${n.problem ? 'warn' : 'muted'}` }, onText)),
        ringRow('Windows PE from', 'The small Windows that starts the install', pick,
          el('span', { class: `small ${peNote && chosen?.status.state !== 'preparing' ? 'warn' : 'muted'}` },
            peNote ?? 'Made from your ISO on this server. It has the network and storage drivers for most PCs; add more under Drivers.'))),
      ringSec('network', '2. Tell your router where to send PCs', null,
        ringRow('DHCP network boot', 'Option 66 and 67',
          copyBox('Server (option 66)', addr),
          copyBox('File (option 67)', n.routerFile),
          el('span', { class: 'small muted' }, el('strong', {}, 'UniFi: '), 'Settings › Networks › your network › DHCP › Network Boot. ',
            `Other routers: the same two values, often called "next server" (or "TFTP server") and "boot file name". Let PCs reach this server on UDP port 69${n.httpPort ? ` and TCP port ${n.httpPort}` : ''}.`)),
        ringRow('Is it working?', null, el('ul', { class: 'ready-list flush' }, working))),
      ringSec('shield-check', '3. Before your first PC', null,
        el('ul', { class: 'ready-list' },
          readyItem('ok', 'PCs start in UEFI mode', 'Legacy (BIOS) start isn\'t supported. Secure Boot can stay on: the start-up file is signed by Microsoft (the PC must allow Microsoft\'s third-party UEFI certificate, as most do).'),
          def ? readyItem('ok', 'A default image is set', `${def.name}. You can pick another for each PC when you install it.`, null)
            : readyItem('warn', 'No default image yet', netImages().length ? 'Pick one under Rules: it is offered first for each PC.' : 'Build an image first: PCs install an image you built.', null),
          readyItem('warn', 'Only your networks', 'PCs on networks that aren\'t allowed to reach the console (Settings › Console networks) are ignored. A guest network usually isn\'t, and that\'s what you want.'))),
    );
  }

  const netMaker = (m) => (m ?? '?').replace(/[^A-Za-z]/g, '').slice(0, 2).toUpperCase() || '?';
  const netGb = (bytes) => bytes ? `${Math.round(bytes / 1e9)} GB` : '';
  const netDisk = (d) => [netGb(d.sizeBytes), d.name].filter(Boolean).join(' ') || `Disk ${d.number}`;

  function netWaitingPane(n) {
    const waiting = n.sessions.filter((x) => x.status === 'waiting');
    const answered = n.sessions.filter((x) => x.status !== 'waiting');
    return el('div', {},
      el('p', { class: 'muted net-intro' }, 'PCs that start from the network wait here with a code on their screen. Nothing happens to a PC until you press ', el('strong', {}, 'Install'),
        '. A PC that was enrolled before is recognised and keeps its name and group.'),
      waiting.length ? el('div', { class: 'net-cards' }, ...waiting.map((s) => netWaitingCard(s)))
        : el('div', { class: 'empty-state' }, icon('network'), el('strong', {}, 'No PC is waiting'),
          el('span', {}, n.settings.enabled ? 'Start a PC from the network (usually F12 at power-on). It shows here with the code on its screen.' : 'Turn network boot on under Set up first.')),
      answered.length ? el('div', { class: 'card net-answered' },
        el('div', { class: 'card-head' }, el('h3', {}, 'Answered in the last few hours')),
        el('div', { class: 'table-wrap' }, el('table', {},
          el('thead', {}, el('tr', {}, el('th', {}, 'Code'), el('th', {}, 'PC'), el('th', {}, 'What happened'))),
          el('tbody', {}, ...answered.map((s) => el('tr', {},
            el('td', { class: 'name' }, s.code),
            el('td', {}, pcModel(s.hello) || 'Unknown PC', el('span', { class: 'sub-line' }, `Serial ${s.hello.serial ?? '?'} · ${s.ip}`)),
            el('td', { class: s.failed ? 'warn' : '' }, s.status === 'rejected' ? (s.message ?? 'Turned away')
              : s.status === 'capture' ? `Capturing: ${s.step ?? 'starting'} ${s.percent}%`
              : el('div', {}, `${s.imageName}: ${s.step ?? 'starting'} ${s.percent}%`, el('progress', { class: 'bar', max: 100, value: s.percent }))))))))) : null);
  }

  function netWaitingCard(s) {
    const h = s.hello;
    const admin = isFullAdmin();
    const images = netImages();
    const p = netPicks[s.id] ??= { imageId: s.suggestedImageId ?? images[0]?.id ?? '', disk: h.disks.find((d) => d.sizeBytes === 0 || d.sizeBytes >= 20e9)?.number ?? h.disks[0]?.number ?? 0,
      name: s.suggestedName ?? '', groupId: s.suggestedGroupId ?? '', nameEdited: false };
    const imagePick = el('select', { 'aria-label': 'Image', disabled: admin ? null : '' },
      ...(images.length ? images.map((i) => el('option', { value: i.id, selected: i.id === p.imageId ? '' : null }, i.name)) : [el('option', { value: '' }, 'Build an image first')]));
    imagePick.addEventListener('change', () => { p.imageId = imagePick.value; });
    const diskPick = h.disks.length > 1 ? el('select', { 'aria-label': 'Disk', disabled: admin ? null : '' },
      ...h.disks.map((d) => el('option', { value: d.number, selected: d.number === p.disk ? '' : null }, `Disk ${d.number}: ${netDisk(d)}`))) : null;
    diskPick?.addEventListener('change', () => { p.disk = Number(diskPick.value); });
    // The name comes from pre-staging or the PC's entry; a name pattern is filled in at Install for the image chosen.
    const fixedName = !!(s.prestagedName || s.known);
    const name = el('input', { 'aria-label': 'Name', value: p.name, maxlength: 15, spellcheck: 'false', placeholder: 'Windows picks one', disabled: admin ? null : '' });
    name.addEventListener('input', () => { p.name = name.value; p.nameEdited = true; });
    const groupPick = el('select', { 'aria-label': 'Group', disabled: admin ? null : '' }, el('option', { value: '' }, 'The image\'s group'),
      ...state.groups.map((g) => el('option', { value: g.id, selected: String(g.id) === String(p.groupId) ? '' : null }, g.name)));
    groupPick.addEventListener('change', () => { p.groupId = groupPick.value; });
    const disk = h.disks.find((d) => d.number === p.disk);
    const k = s.known;
    const thisPc = k
      ? el('span', {}, 'Was ', el('a', { href: `#device/${k.deviceId}` }, k.displayName ?? k.hostname), k.groupName ? ` (${k.groupName})` : '',
        k.lastSeen ? `, last seen ${monthDay(k.lastSeen)}` : '', '. Reinstalling keeps its name and group.')
      : s.prestagedName ? el('span', {}, `Pre-staged as ${s.prestagedName}.`)
      : el('span', {}, 'New: not pre-staged, never enrolled.');
    const install = async () => {
      if (!imagePick.value) { showNotice('Build an image first.'); return; }
      const d = h.disks.find((x) => x.number === p.disk);
      if (!await ask(`Erase ${d ? `disk ${d.number} (${netDisk(d)})` : `disk ${p.disk}`} and install ${imagePick.selectedOptions[0].textContent}?`,
        `On the PC showing code ${s.code}${k ? `, ${k.displayName ?? k.hostname}` : ''}. Everything on that disk is deleted.`, { ok: 'Erase and install', danger: true })) return;
      const body = { imageId: imagePick.value, diskNumber: p.disk, name: fixedName || p.nameEdited ? (p.name.trim() || null) : null, groupId: p.groupId ? Number(p.groupId) : null };
      await api(`imaging/network/${s.id}/approve`, { method: 'POST', body: JSON.stringify(body) });
      delete netPicks[s.id];
      toast(`Installing on the PC showing ${s.code}. Follow it on Installs.`, 'ok');
      loadNetwork();
    };
    const reject = async () => {
      await api(`imaging/network/${s.id}/reject`, { method: 'POST' });
      delete netPicks[s.id];
      toast(`The PC showing ${s.code} starts from its own disk.`, 'ok');
      loadNetwork();
    };
    return el('div', { class: `card net-pc${k ? ' known' : ''}` },
      el('div', { class: 'net-code' }, el('strong', {}, s.code), el('span', { class: 'muted small' }, 'on the PC\'s screen')),
      el('div', { class: 'net-facts' },
        el('div', { class: 'net-model' }, el('span', { class: 'maker' }, netMaker(h.manufacturer)), el('strong', {}, pcModel(h) || 'Unknown PC')),
        el('div', { class: 'kv-list' },
          el('span', {}, 'Serial'), el('span', {}, h.serial || '–'),
          el('span', {}, 'Network'), el('span', {}, [h.macs[0], s.ip].filter(Boolean).join(' · ')),
          el('span', {}, 'Disk'), el('span', {}, h.disks.length ? `${disk ? netDisk(disk) : netDisk(h.disks[0])} · ${plural(h.disks.length, 'disk')}` : 'None found'),
          el('span', {}, 'This PC'), thisPc,
          s.givesUpAt ? el('span', {}, 'Waits until') : null,
          s.givesUpAt ? el('span', { class: 'muted' }, `${new Date(s.givesUpAt).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' })}, then starts from its own disk`) : null)),
      el('div', { class: 'net-form' },
        el('label', {}, el('span', {}, 'Image'), imagePick),
        diskPick ? el('label', {}, el('span', {}, 'Disk'), diskPick) : null,
        el('label', {}, el('span', {}, 'Name'), name),
        el('label', {}, el('span', {}, 'Group'), groupPick),
        el('div', { class: 'callout warn net-erase' }, icon('triangle-alert', 'sm'), el('span', {}, 'Everything on the disk is erased.')),
        admin ? el('div', { class: 'row-actions' },
          el('button', { type: 'button', class: 'btn primary', onclick: install }, 'Install'),
          el('button', { type: 'button', class: 'btn', onclick: reject }, 'Not this PC')) : null));
  }

  function netRulesPane(n) {
    const admin = isFullAdmin();
    const r = netRules ?? { ...n.rules };
    const edit = (change) => { Object.assign(r, change); netRules = r; };
    const radios = (name, options, value, onpick) => el('div', { class: 'radio-list' }, ...options.map(([key, title, text]) => el('label', { class: 'radio' },
      el('input', { type: 'radio', name, value: key, checked: key === value ? '' : null, disabled: admin ? null : '', onchange: () => onpick(key) }),
      el('span', {}, el('span', {}, title), text ? el('span', { class: 'muted small' }, text) : null))));
    const images = netImages();
    const imagePick = el('select', { 'aria-label': 'Default image', disabled: admin ? null : '' }, el('option', { value: '' }, 'None'),
      ...images.map((i) => el('option', { value: i.id, selected: i.id === r.defaultImageId ? '' : null }, i.name)));
    imagePick.addEventListener('change', () => edit({ defaultImageId: imagePick.value || null }));
    const toDisk = el('input', { type: 'checkbox', class: 'switch', checked: r.afterInstallToDisk ? '' : null, disabled: admin ? null : '', 'aria-label': 'Start from the disk after installing' });
    toDisk.addEventListener('change', () => edit({ afterInstallToDisk: toDisk.checked }));
    const wait = el('input', { type: 'number', class: 'num', min: 0, max: 1440, value: r.waitMinutes, disabled: admin ? null : '', 'aria-label': 'Minutes' });
    wait.addEventListener('input', () => edit({ waitMinutes: Math.round(Number(wait.value)) }));
    const save = async () => {
      if (r.otherPcs === 'default' && n.rules.otherPcs !== 'default'
        && !await ask('Install the default image on any PC without asking?', 'Any PC that starts from this network and isn\'t enrolled or pre-staged is erased. Only do this where you trust every PC that can start up.', { ok: 'Save', danger: true })) return;
      try {
        imagingNet.rules = await api('imaging/network/rules', { method: 'PUT', body: JSON.stringify(r) });
        netRules = null;
        toast('Rules saved.', 'ok');
        drawNetPage();
      } catch { /* message shown */ }
    };
    return el('div', {},
      ringSec('list-checks', 'When a PC starts from the network', null,
        ringRow('Pre-staged PCs with an image', 'Matched by serial number or network address',
          radios('nr-pre', [[true, 'Install straight away', 'Nobody needs to press anything. Its name, group and image come from Pre-staged PCs.'], [false, 'Wait for me like any other PC']],
            r.prestagedInstall, (v) => edit({ prestagedInstall: v }))),
        ringRow('PCs DeviceHaven already knows', 'Enrolled before',
          radios('nr-known', [['offer', 'Wait for me, and offer to reinstall with the same name and group'],
            ['disk', 'Start from the disk instead', 'Stops a PC set to start from the network every time from being offered a reinstall.']], r.knownPcs, (v) => edit({ knownPcs: v }))),
        ringRow('Any other PC', null,
          radios('nr-other', [['wait', 'Wait for me to approve it (shows a code)'],
            ['default', 'Install the default image without asking', 'Only on networks where you trust every PC that can start up. Laptops brought from home would be erased.']],
            r.otherPcs, (v) => { edit({ otherPcs: v }); drawNetPage(); })),
        ringRow('Default image', 'Offered first when you install a PC', imagePick,
          r.otherPcs === 'default' && !r.defaultImageId ? el('span', { class: 'small warn' }, 'Choose one: other PCs install it without asking.') : null),
        ringRow('After installing', null,
          el('label', { class: 'switch-label' }, toDisk, el('span', {}, el('strong', {}, 'Start from the disk if the PC tries the network again'),
            el('span', { class: 'muted small block' }, 'PCs often keep the network first in their start order. This stops them reinstalling in a loop (for 2 hours after each install).')))),
        ringRow('Waiting PCs give up after', null,
          el('div', { class: 'inline' }, wait, el('span', {}, 'minutes, then start from the disk')),
          el('span', { class: 'small muted' }, '0 waits until you answer. A PC turned away, or that gave up, starts from its own disk if it tries the network again in the next 15 minutes.'))),
      admin ? el('div', { class: 'row-actions net-save' },
        el('button', { type: 'button', class: 'btn primary', onclick: save }, 'Save rules'),
        el('button', { type: 'button', class: 'btn', onclick: () => { netRules = null; drawNetPage(); } }, 'Undo changes')) : null);
  }

  // The small USB boot stick: Windows PE that connects to this server, like network boot.
  $('img-boot-stick').addEventListener('click', async () => {
    const n = await api('imaging/network');
    const chosen = n.bootSources.find((b) => b.id === n.settings.bootSourceId) ?? n.bootSources[0];
    if (!chosen) { toast('Upload a Windows ISO first: the boot stick starts PCs with its Windows PE.', 'error'); return; }
    if (chosen.status.state !== 'ready') {
      toast(chosen.status.state === 'preparing' ? 'Windows PE is still getting ready. Try again in a minute or two.' : `Windows PE isn't ready: ${chosen.status.message ?? chosen.status.state}`, 'error');
      return;
    }
    location.href = `/api/admin/imaging/boot-stick?sourceId=${chosen.id}`;
    toast('Downloading the boot stick files (under 1 GB). Copy them onto a FAT32 USB drive; the README inside says what to do.', 'ok');
  });

  // Uploads
  async function imagingUpload(fileInput, bar, path, what, extra = {}) {
    const file = $(fileInput).files[0];
    if (!file) { showNotice(`Choose the ${what} first.`); return; }
    $(bar).hidden = false;
    $(bar).value = 0;
    try {
      await upload(`${path}?${new URLSearchParams({ fileName: file.name, ...extra })}`, file, (f) => { $(bar).value = f; });
      toast(`${file.name} uploaded.`, 'ok');
      $(fileInput).value = '';
      closeDrawer();
      loadImaging();
    } catch { /* message shown */ } finally { $(bar).hidden = true; }
  }
  $('iso-upload').addEventListener('click', () => imagingUpload('iso-file', 'iso-progress', 'imaging/sources', 'Windows ISO'));
  $('drv-upload').addEventListener('click', async () => {
    await imagingUpload('drv-file', 'drv-progress', 'imaging/drivers', 'driver ZIP', { models: $('drv-models').value.trim() });
    if (!$('drv-file').value) { $('drv-models').value = ''; loadDrivers(); }
  });
  $('iso-open').addEventListener('click', () => openDrawer($('iso-form'), 'Upload a Windows ISO'));
  $('upd-upload').addEventListener('click', () => imagingUpload('upd-file', 'upd-progress', 'imaging/updates', 'update file'));
  $('upd-open').addEventListener('click', () => openDrawer($('upd-form'), 'Upload a Windows update'));
  $('fil-upload').addEventListener('click', () => imagingUpload('fil-file', 'fil-progress', 'imaging/files', 'file'));
  $('fil-open').addEventListener('click', () => openDrawer($('fil-form'), 'Upload a file for images'));

  // Rows of files to copy in and of extra accounts.
  const pictures = () => imaging.files.filter((f) => /\.(jpe?g|png|bmp)$/i.test(f.fileName));
  function fileRow(copy = { fileId: imaging.files[0]?.id, folder: 'ProgramData\\' }) {
    const pick = el('select', { 'aria-label': 'File', class: 'file-pick' }, ...imaging.files.map((f) => el('option', { value: f.id }, f.name)));
    if (copy.fileId) pick.value = copy.fileId;
    const folder = el('input', { 'aria-label': 'Folder on the PC', class: 'file-folder', value: copy.folder, spellcheck: 'false', maxlength: 200, required: true });
    const row = el('div', { class: 'row-line' }, pick, folder, el('span'),
      el('button', { type: 'button', class: 'btn small', 'aria-label': 'Remove', onclick: () => row.remove() }, icon('x')));
    return row;
  }
  function accountRow(a = { name: '', admin: false }, saved = false) {
    const name = el('input', { 'aria-label': 'Account name', class: 'acct-name', value: a.name, maxlength: 20, required: true, placeholder: 'Account name' });
    const pass = el('input', { 'aria-label': 'Password', class: 'acct-pass', type: 'password', autocomplete: 'new-password', minlength: 8, maxlength: 127,
      placeholder: saved ? 'Unchanged' : 'Password (8 or more)', required: !saved });
    const admin = el('input', { type: 'checkbox', class: 'acct-admin' });
    admin.checked = a.admin;
    const row = el('div', { class: 'row-line' }, name, pass, el('label', { class: 'check' }, admin, 'Admin'),
      el('button', { type: 'button', class: 'btn small', 'aria-label': 'Remove', onclick: () => row.remove() }, icon('x')));
    return row;
  }
  $('if-file-add').addEventListener('click', () => {
    if (!imaging.files.length) { showNotice('Upload the file under Files for images first.'); return; }
    $('if-files').append(fileRow());
  });
  $('if-account-add').addEventListener('click', () => $('if-accounts').append(accountRow()));
  function linkRow(l = { name: '', url: 'https://' }) {
    const name = el('input', { class: 'link-name', 'aria-label': 'Shortcut name', value: l.name, maxlength: 60, required: true, placeholder: 'Name on the desktop, like IT Help Desk' });
    const url = el('input', { class: 'link-url', 'aria-label': 'Web address', type: 'url', value: l.url, maxlength: 500, required: true, placeholder: 'https://' });
    const row = el('div', { class: 'row-line' }, name, url, el('span'),
      el('button', { type: 'button', class: 'btn small', 'aria-label': 'Remove', onclick: () => row.remove() }, icon('x')));
    return row;
  }
  $('if-link-add').addEventListener('click', () => $('if-links').append(linkRow()));
  $('if-domain').addEventListener('change', () => { $('if-domain-wrap').hidden = !$('if-domain').checked; });
  $('if-rebuild').addEventListener('change', () => {
    if ($('if-rebuild').checked && !$('if-rebuild-pc').options.length) { showNotice('Enrol a Windows PC to build on first.'); $('if-rebuild').checked = false; }
    $('if-rebuild-wrap').hidden = !$('if-rebuild').checked;
  });
  function pinBoxes(id, chosen) {
    $(id).replaceChildren(...imaging.pins.map((p) => {
      const box = el('input', { type: 'checkbox', value: p.id });
      box.checked = chosen.includes(p.id);
      return el('label', {}, box, p.title);
    }));
  }

  // The image form
  function fillEditions(selected) {
    const source = imaging.sources.find((s) => s.id === $('if-source').value);
    $('if-edition').replaceChildren(...(source?.editions ?? []).map((e) => el('option', { value: e.index }, [e.name, [e.arch, e.build && `build ${e.build}`].filter(Boolean).join(', ')].filter(Boolean).join(' · '))));
    if (selected) $('if-edition').value = String(selected);
    else {
      const pro = source?.editions.find((e) => e.editionId === 'Professional');
      if (pro) $('if-edition').value = String(pro.index);
    }
  }
  $('if-source').addEventListener('change', () => { fillEditions(); showLatestKb(); fillDisplayLanguages($('if-ui-lang').value); });
  $('if-edition').addEventListener('change', () => { showLatestKb(); fillDisplayLanguages($('if-ui-lang').value); });

  // The newest update Microsoft has published for the chosen edition's build, when the security data knows it.
  function showLatestKb() {
    const source = imaging.sources.find((s) => s.id === $('if-source').value);
    const edition = source?.editions.find((e) => String(e.index) === $('if-edition').value);
    const kb = edition?.build ? imaging.latestUpdates?.[edition.build] : null;
    $('if-latest-kb').textContent = kb ? `(${kb} right now)` : '';
  }

  // Ticked apps stay in the image; unticked ones are removed. (Images store the ones to remove.)
  function fillApps(removed, inspection) {
    const isKept = (name) => imaging.protectedApps.some((p) => name.toLowerCase().startsWith(p.toLowerCase()));
    const known = new Map(imaging.apps.map((a) => [a.name.toLowerCase(), a.title]));
    const list = inspection?.apps?.length
      ? inspection.apps.map((a) => ({ name: a.displayName, title: known.get(a.displayName.toLowerCase()) ?? a.displayName }))
      : imaging.apps.map((a) => ({ name: a.name, title: a.title }));
    $('if-apps-note').textContent = inspection?.apps?.length
      ? `These are the ${inspection.apps.length} apps this edition installs for every user. Greyed-out ones are needed by Windows or DeviceHaven and always stay.`
      : 'These are the apps Windows 11 usually installs for every user; after a first build this shows exactly what your edition has.';
    $('if-apps').replaceChildren(...list.map((a) => {
      const box = el('input', { type: 'checkbox', value: a.name });
      box.checked = isKept(a.name) || !removed.some((c) => c.toLowerCase() === a.name.toLowerCase());
      box.disabled = isKept(a.name);
      return el('label', { class: isKept(a.name) ? 'kept' : '', title: a.name }, box, a.title);
    }));
  }

  // A registry value as it ends up on the PC: SOFTWARE and SYSTEM are HKLM, DEFAULTUSER is every new user's HKCU.
  function registryText(v) {
    const path = v.hive === 'DEFAULTUSER' ? `HKCU\\${v.path}` : `HKLM\\${v.hive}\\${v.path.replace(/^ControlSet001\\/i, 'CurrentControlSet\\')}`;
    const value = v.type === 'SZ' ? `"${v.value}"` : v.value;
    return `${path}\n${v.name || '(Default)'} = ${value} (${v.type === 'SZ' ? 'REG_SZ' : 'REG_DWORD'})${v.hive === 'DEFAULTUSER' ? ', for every new user' : ''}`;
  }

  function fillTweaks(chosen) {
    const groups = [...new Set(imaging.tweaks.map((t) => t.group))];
    $('if-tweaks').replaceChildren(...groups.map((g) => el('div', { class: 'tweak-group' },
      el('h5', {}, g),
      el('div', { class: 'tweak-list' }, ...imaging.tweaks.filter((t) => t.group === g).map((t) => {
        const box = el('input', { type: 'checkbox', value: t.id, onchange: countTweaks });
        box.checked = chosen.includes(t.id);
        return el('div', { class: 'tweak', 'data-search': `${t.title} ${t.description} ${g} ${t.values.map((v) => `${v.path} ${v.name}`).join(' ')}`.toLowerCase() },
          el('label', {}, box, el('span', {}, t.title, t.description ? el('small', {}, t.description) : null)),
          el('details', { class: 'tweak-what' }, el('summary', {}, 'What it changes'),
            el('ul', {}, ...t.values.map((v) => el('li', {}, el('code', {}, registryText(v)))))));
      })))));
    $('if-tweak-search').value = '';
    $('if-tweak-only').checked = false;
    countTweaks();
  }
  function countTweaks() {
    const n = $('if-tweaks').querySelectorAll('input:checked').length;
    $('if-tweak-count').textContent = n ? String(n) : '';
  }
  function filterTweaks() {
    const words = $('if-tweak-search').value.trim().toLowerCase().split(/\s+/).filter(Boolean);
    const only = $('if-tweak-only').checked;
    for (const t of $('if-tweaks').querySelectorAll('.tweak'))
      t.hidden = !words.every((w) => t.dataset.search.includes(w)) || (only && !t.querySelector('input').checked);
    for (const g of $('if-tweaks').querySelectorAll('.tweak-group')) g.hidden = !g.querySelector('.tweak:not([hidden])');
  }
  $('if-tweak-search').addEventListener('input', filterTweaks);
  $('if-tweak-only').addEventListener('change', filterTweaks);

  // The editor's tabs.
  const imagePanels = () => [...$('if-nav').querySelectorAll('[data-panel]')].map((b) => b.dataset.panel);
  function showImagePanel(name) {
    for (const b of $('if-nav').querySelectorAll('[data-panel]')) b.setAttribute('aria-selected', String(b.dataset.panel === name));
    for (const p of $('image-form').querySelectorAll('.wiz-panel')) p.hidden = p.dataset.panel !== name;
    if (name === 'steps') drawAfterInstall();
    const list = imagePanels();
    $('if-next').hidden = list.indexOf(name) === list.length - 1;
    $('image-form').closest('.drawer-body')?.scrollTo({ top: 0 });
  }
  $('if-nav').addEventListener('click', (e) => { const b = e.target.closest('[data-panel]'); if (b) showImagePanel(b.dataset.panel); });
  $('if-next').addEventListener('click', () => {
    const list = imagePanels();
    const now = $('if-nav').querySelector('[aria-selected=true]')?.dataset.panel;
    showImagePanel(list[Math.min(list.indexOf(now) + 1, list.length - 1)]);
  });

  // The answer file tab: built from the tabs, or your own.
  const ownAnswerFile = () => $('image-form').querySelector('input[name=if-af-mode]:checked')?.value === 'own';
  function showAnswerMode() {
    const own = ownAnswerFile();
    $('if-af-own').hidden = !own;
    for (const n of $('image-form').querySelectorAll('.own-file-note')) n.hidden = !own;
    $('if-af-badge').textContent = own ? 'Own' : '';
    $('if-password').required = !own && !editingImage?.hasAdminPassword;
  }
  for (const r of $('image-form').querySelectorAll('input[name=if-af-mode]')) r.addEventListener('change', showAnswerMode);
  $('if-af-pick').addEventListener('click', () => $('if-af-file').click());
  $('if-af-file').addEventListener('change', async () => {
    const f = $('if-af-file').files[0];
    if (!f) return;
    if (f.size > 1_000_000) { showNotice('That answer file is too big (1 MB at most).'); return; }
    $('if-af-xml').value = await f.text();
    $('if-af-name').textContent = f.name;
    $('if-af-xml').dataset.name = f.name;
    $('if-af-file').value = '';
    checkAnswerFile();
  });
  async function checkAnswerFile() {
    const r = await api('imaging/answer-file/check', { method: 'POST', body: JSON.stringify({
      xml: $('if-af-xml').value, sourceId: $('if-source').value || null, editionIndex: Number($('if-edition').value) || 0, setup: currentSetup() }) });
    const icons = { ok: 'circle-check', info: 'info', warn: 'triangle-alert', error: 'circle-x' };
    $('if-af-findings').replaceChildren(...r.findings.map((f) => el('li', { class: `finding ${f.level}` }, icon(icons[f.level] ?? 'info'), el('span', {}, f.text))));
  }
  $('if-af-check').addEventListener('click', () => checkAnswerFile());

  // Display languages: the ones in the chosen edition (or every listed one when the ISO didn't say).
  function fillDisplayLanguages(selected) {
    const source = imaging.sources.find((x) => x.id === $('if-source').value);
    const edition = source?.editions.find((e) => String(e.index) === $('if-edition').value);
    const title = (id) => imaging.locales.find((l) => l.id.toLowerCase() === id.toLowerCase())?.title ?? id;
    const langs = edition?.languages?.length ? edition.languages : imaging.locales.map((l) => l.id);
    $('if-ui-lang').replaceChildren(el('option', { value: '' }, 'Same as the regional format'), ...langs.map((l) => el('option', { value: l }, title(l))));
    $('if-ui-lang').value = selected && langs.some((l) => l.toLowerCase() === selected.toLowerCase()) ? langs.find((l) => l.toLowerCase() === selected.toLowerCase()) : '';
  }

  /** New image: the editor in a drawer. An image you have opens on its own page. */
  function editImage(i) {
    if (i) { location.hash = `image/${i.id}`; return; }
    if (!imaging.sources.length) { toast('Upload a Windows ISO first.'); openDrawer($('iso-form'), 'Upload a Windows ISO'); return; }
    imageFormToHome();
    fillImageForm(null);
    showImagePanel('contents');
    openDrawer($('image-form'), 'New image', { wide: true, onClose: () => { editingImage = null; } });
    drawer?.panel.classList.add('xwide');
  }

  function fillImageForm(i) {
    editingImage = i;
    const s = i?.settings ?? {
      removeApps: imaging.apps.filter((a) => a.suggestRemoving).map((a) => a.name),
      tweaks: ['no-suggested-apps', 'min-telemetry', 'no-ad-id', 'no-tailored', 'no-web-search', 'no-finish-setup', 'file-extensions'],
      customRegistry: [], disableFeatures: [], driverIds: [], updateIds: [], latestUpdate: true, enableFeatures: [], files: [], look: null,
      setup: { adminName: 'Admin', computerName: null, timeZone: 'Mountain Standard Time', locale: 'en-US', productKey: null, enroll: true, groupId: 1, enrollDays: 30,
        wifiSsid: null, wifiSecurity: 'wpa2', wifiHidden: false },
    };
    $('if-title').textContent = i ? `Edit "${i.name}"` : 'New image';
    $('if-name').value = i?.name ?? '';
    $('if-source').replaceChildren(...imaging.sources.map((src) => el('option', { value: src.id }, src.name)));
    $('if-source').value = i?.sourceId ?? imaging.sources[0].id;
    fillEditions(i?.editionIndex);
    fillApps(s.removeApps, i?.inspection);
    fillTweaks(s.tweaks);
    $('if-drivers').replaceChildren(...imaging.drivers.map((d) => {
      const box = el('input', { type: 'checkbox', value: d.id });
      box.checked = s.driverIds.includes(d.id);
      return el('label', {}, box, d.name);
    }));
    $('if-no-drivers').hidden = imaging.drivers.length > 0;
    $('if-latest').checked = !!s.latestUpdate;
    showLatestKb();
    $('if-updates').replaceChildren(...imaging.updates.map((u) => {
      const box = el('input', { type: 'checkbox', value: u.id });
      box.checked = (s.updateIds ?? []).includes(u.id);
      return el('label', { title: u.fileName }, box, u.name);
    }));
    $('if-no-updates').hidden = imaging.updates.length > 0;
    const look = s.look ?? {};
    const known = new Set(imaging.pins.map((p) => p.id));
    pinBoxes('if-start', look.startPins ?? []);
    pinBoxes('if-taskbar', look.taskbarPins ?? []);
    $('if-start-own').value = (look.startPins ?? []).filter((p) => !known.has(p)).join('\n');
    $('if-taskbar-own').value = (look.taskbarPins ?? []).filter((p) => !known.has(p)).join('\n');
    $('if-browser').value = look.browser ?? '';
    $('if-pdf').value = look.pdfApp ?? '';
    $('if-wallpaper').replaceChildren(el('option', { value: '' }, "Windows' own"), ...pictures().map((f) => el('option', { value: f.id }, f.name)));
    $('if-wallpaper').value = look.wallpaperFileId ?? '';
    $('if-wallpaper-note').hidden = pictures().length > 0;
    $('if-sup-name').value = look.supportName ?? '';
    $('if-sup-phone').value = look.supportPhone ?? '';
    $('if-sup-url').value = look.supportUrl ?? '';
    $('if-sup-hours').value = look.supportHours ?? '';
    $('if-defaults-xml').value = look.defaultAppsXml ?? '';
    // Features: known ones as ticks, anything else in the Advanced box.
    const featureBoxes = (id, list, chosen) => $(id).replaceChildren(...list.map((f) => {
      const box = el('input', { type: 'checkbox', value: f.name });
      box.checked = chosen.some((c) => c.toLowerCase() === f.name.toLowerCase());
      return el('label', { title: f.name }, box, el('span', {}, f.title, f.description ? el('small', { class: 'muted' }, f.description) : null));
    }));
    const isKnown = (list, n) => list.some((f) => f.name.toLowerCase() === n.toLowerCase());
    featureBoxes('if-feat-on', imaging.featuresOn, s.enableFeatures ?? []);
    featureBoxes('if-feat-off', imaging.featuresOff, s.disableFeatures ?? []);
    $('if-features-on').value = (s.enableFeatures ?? []).filter((n) => !isKnown(imaging.featuresOn, n)).join('\n');
    $('if-media').value = look.mediaApp ?? '';
    $('if-links').replaceChildren(...(look.desktopLinks ?? []).map((l) => linkRow(l)));
    $('if-files').replaceChildren(...(s.files ?? []).map((f) => fileRow(f)));
    $('if-model-drivers').checked = !!s.modelDrivers;
    $('if-keep').value = String(s.keepBuilds ?? 1);
    const builders = imaging.builders.filter((b) => b.scriptsAllowed !== false);
    $('if-rebuild-pc').replaceChildren(...builders.map((b) => el('option', { value: b.id }, b.hostname)));
    $('if-rebuild').checked = !!s.rebuild;
    $('if-rebuild-wrap').hidden = !s.rebuild;
    if (s.rebuild) $('if-rebuild-pc').value = s.rebuild.builderId;
    $('if-rebuild-days').value = s.rebuild?.daysAfterPatchTuesday ?? 2;
    $('if-steps').replaceChildren(...(s.afterSteps ?? []).map((st) => stepRow(st)));
    $('if-signin').replaceChildren(...(s.firstSignIn ?? []).map((c) => signInRow(c)));
    renumberPhases();
    const domain = s.setup.domain;
    $('if-domain').checked = !!domain;
    $('if-domain-wrap').hidden = !domain;
    $('if-domain-name').value = domain?.name ?? '';
    $('if-domain-user').value = domain?.username ?? '';
    $('if-domain-ou').value = domain?.organizationalUnit ?? '';
    $('if-domain-pass').value = '';
    $('if-domain-pass').placeholder = domain && i ? 'Unchanged' : '';
    $('if-features').value = s.disableFeatures.filter((n) => !isKnown(imaging.featuresOff, n)).join('\n');
    $('if-registry').value = s.customRegistry.map((v) => `${v.hive}\\${v.path} | ${v.name} | ${v.type} | ${v.value}`).join('\n');
    $('if-admin').value = s.setup.adminName;
    $('if-password').value = '';
    $('if-password').placeholder = i?.hasAdminPassword ? 'Unchanged' : 'At least 8 characters';
    $('if-password').required = !i?.hasAdminPassword && !s.setup.answerFile;
    $('if-pcname').value = s.setup.computerName ?? '';
    $('if-tz').replaceChildren(...imaging.timeZones.map((z) => el('option', { value: z.id }, z.title)));
    $('if-tz').value = s.setup.timeZone;
    const locales = imaging.locales.some((l) => l.id === s.setup.locale) ? imaging.locales : [...imaging.locales, { id: s.setup.locale, title: s.setup.locale }];
    $('if-locale').replaceChildren(...locales.map((l) => el('option', { value: l.id }, l.title)));
    $('if-locale').value = s.setup.locale;
    fillDisplayLanguages(s.setup.displayLanguage);
    $('if-keyboard').replaceChildren(el('option', { value: '' }, "The regional format's usual keyboard"), ...imaging.keyboards.map((k) => el('option', { value: k.id }, k.title)));
    $('if-keyboard').value = s.setup.keyboard ?? '';
    $('if-geo').replaceChildren(el('option', { value: '' }, 'From the regional format'), ...imaging.homeLocations.map((h) => el('option', { value: h.id }, h.title)));
    $('if-geo').value = s.setup.homeLocation ?? '';
    $('if-privacy').replaceChildren(...imaging.privacyChoices.map((c) => el('option', { value: c.id }, c.title)));
    $('if-privacy').value = s.setup.privacy ?? 'off';
    $('if-show-accounts').checked = !!s.setup.showAccountScreens;
    $('if-show-network').checked = !!s.setup.showNetworkScreen;
    $('if-org').value = s.setup.organization ?? '';
    $('if-autologon').value = String(Math.min(s.setup.autoLogonCount ?? 0, 3));
    $('if-pw-never').checked = !!s.setup.passwordsNeverExpire;
    $('if-setup-cmds').value = (s.setup.setupCommands ?? []).join('\n');
    $('if-logon-cmds').value = (s.setup.firstLogonCommands ?? []).join('\n');
    const theme = look.theme ?? {};
    $('if-theme-windows').value = theme.windows ?? '';
    $('if-theme-apps').value = theme.apps ?? '';
    $('if-theme-transparency').value = theme.transparency == null ? '' : theme.transparency ? 'on' : 'off';
    $('if-theme-accent-taskbar').checked = !!theme.accentOnTaskbar;
    $('if-theme-accent-titles').checked = !!theme.accentOnTitleBars;
    $('if-af-xml').value = s.setup.answerFile ?? '';
    $('if-af-xml').dataset.name = s.setup.answerFileName ?? '';
    $('if-af-name').textContent = s.setup.answerFileName ?? '';
    $('if-af-findings').replaceChildren();
    $('image-form').querySelector(`input[name=if-af-mode][value=${s.setup.answerFile ? 'own' : 'built'}]`).checked = true;
    $('if-key').value = s.setup.productKey ?? '';
    $('if-enroll').checked = s.setup.enroll;
    $('if-group').replaceChildren(...state.groups.map((g) => el('option', { value: g.id }, g.name)));
    $('if-group').value = String(s.setup.groupId);
    $('if-days').value = s.setup.enrollDays;
    $('if-enroll-wrap').hidden = !s.setup.enroll;
    $('if-keyboards').replaceChildren(...imaging.keyboards.map((k) => {
      const box = el('input', { type: 'checkbox', value: k.id });
      box.checked = (s.setup.keyboards ?? []).includes(k.id);
      return el('label', {}, box, k.title);
    }));
    $('if-accounts').replaceChildren(...(s.setup.accounts ?? []).map((a) => accountRow(a, !!i)));
    $('if-wifi').checked = !!s.setup.wifiSsid;
    $('if-ssid').value = s.setup.wifiSsid ?? '';
    $('if-wifi-sec').value = s.setup.wifiSecurity ?? 'wpa2';
    $('if-wifi-hidden').checked = !!s.setup.wifiHidden;
    $('if-wifi-pass').value = '';
    showWifi(!!(i && s.setup.wifiSsid && s.setup.wifiSecurity !== 'open'));
    $('if-delete').hidden = !i;
    $('if-preview').hidden = !i;
    $('if-preview-note').textContent = i ? 'The exact file Windows gets, as last saved. Passwords and the enrolment code are shown as placeholders.'
      : 'Save the image first, then see the exact file Windows will get. Passwords and the enrolment code are shown as placeholders.';
    if (i) $('if-preview').href = `/api/admin/imaging/images/${i.id}/autounattend.xml`;
    showAnswerMode();
    if (s.setup.answerFile) checkAnswerFile().catch(() => {});
  }

  $('img-new').addEventListener('click', () => editImage(null));
  $('img-reinstall').addEventListener('click', () => pickPcThenReinstall());
  $('if-close').addEventListener('click', () => closeDrawer());
  $('if-enroll').addEventListener('change', () => { $('if-enroll-wrap').hidden = !$('if-enroll').checked; });

  // A saved Wi-Fi password is never sent back: leaving the box empty keeps it.
  function showWifi(hasSaved) {
    const on = $('if-wifi').checked;
    const open = $('if-wifi-sec').value === 'open';
    $('if-wifi-wrap').hidden = !on;
    $('if-ssid').required = on;
    $('if-wifi-pass').disabled = open;
    if (hasSaved !== undefined) $('if-wifi-pass').dataset.saved = hasSaved ? '1' : '';
    const saved = $('if-wifi-pass').dataset.saved === '1';
    $('if-wifi-pass').required = on && !open && !saved;
    $('if-wifi-pass').minLength = open ? 0 : 8;
    $('if-wifi-pass').placeholder = open ? 'Not needed' : saved ? 'Unchanged' : '8 to 63 characters';
  }
  $('if-wifi').addEventListener('change', () => showWifi());
  $('if-wifi-sec').addEventListener('change', () => showWifi());

  function parseRegistry(text) {
    const out = [];
    for (const line of text.split('\n').map((l) => l.trim()).filter(Boolean)) {
      const [where, name, type, ...rest] = line.split('|').map((p) => p.trim());
      const slash = (where ?? '').indexOf('\\');
      if (slash < 0 || !type) throw new Error(`This line needs hive\\path | name | type | value: ${line}`);
      out.push({ hive: where.slice(0, slash).toUpperCase(), path: where.slice(slash + 1), name: name ?? '', type: type.toUpperCase(), value: rest.join('|') });
    }
    return out;
  }

  // The answer-file part of the settings, also sent when checking your own file.
  function currentSetup() {
    const own = ownAnswerFile();
    return {
      adminName: $('if-admin').value.trim(),
      computerName: $('if-pcname').value.trim() || null,
      timeZone: $('if-tz').value,
      locale: $('if-locale').value,
      displayLanguage: $('if-ui-lang').value || null,
      keyboard: $('if-keyboard').value || null,
      homeLocation: $('if-geo').value ? Number($('if-geo').value) : null,
      privacy: $('if-privacy').value || 'off',
      showAccountScreens: $('if-show-accounts').checked,
      showNetworkScreen: $('if-show-network').checked,
      autoLogonCount: Number($('if-autologon').value),
      passwordsNeverExpire: $('if-pw-never').checked,
      organization: $('if-org').value.trim() || null,
      setupCommands: lines('if-setup-cmds'),
      firstLogonCommands: lines('if-logon-cmds'),
      answerFile: own ? $('if-af-xml').value.trim() || null : null,
      answerFileName: own ? $('if-af-xml').dataset.name || null : null,
      productKey: $('if-key').value.trim().toUpperCase() || null,
      enroll: $('if-enroll').checked,
      groupId: Number($('if-group').value),
      enrollDays: Number($('if-days').value),
      wifiSsid: $('if-wifi').checked ? $('if-ssid').value.trim() || null : null,
      wifiSecurity: $('if-wifi-sec').value,
      wifiHidden: $('if-wifi').checked && $('if-wifi-hidden').checked,
      keyboards: [...$('if-keyboards').querySelectorAll('input:checked')].map((b) => b.value),
      accounts: [...$('if-accounts').children].map((r) => ({ name: r.querySelector('.acct-name').value.trim(), admin: r.querySelector('.acct-admin').checked })),
      domain: $('if-domain').checked ? {
        name: $('if-domain-name').value.trim(), username: $('if-domain-user').value.trim(), organizationalUnit: $('if-domain-ou').value.trim() || null,
      } : null,
    };
  }

  $('image-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    // The form checks itself across tabs: show the tab with the first problem.
    const bad = [...$('image-form').elements].find((x) => x.willValidate && !x.checkValidity());
    if (bad) { openImagePanel(bad.closest('.wiz-panel').dataset.panel); bad.reportValidity(); return; }
    if (ownAnswerFile() && !$('if-af-xml').value.trim()) { openImagePanel('answer'); showNotice('Choose or paste your answer file, or build it from the tabs.'); return; }
    let customRegistry;
    try { customRegistry = parseRegistry($('if-registry').value); } catch (err) { showNotice(err.message); return; }
    const body = {
      name: $('if-name').value.trim(),
      sourceId: $('if-source').value,
      editionIndex: Number($('if-edition').value),
      adminPassword: $('if-password').value || null,
      wifiPassword: $('if-wifi').checked && $('if-wifi-sec').value !== 'open' ? ($('if-wifi-pass').value || null) : null,
      domainPassword: $('if-domain').checked ? ($('if-domain-pass').value || null) : null,
      accountPasswords: Object.fromEntries([...$('if-accounts').children].map((r) => [r.querySelector('.acct-name').value.trim(), r.querySelector('.acct-pass').value]).filter(([, p]) => p)),
      settings: {
        removeApps: [...$('if-apps').querySelectorAll('input:not(:checked):not(:disabled)')].map((b) => b.value),
        tweaks: [...$('if-tweaks').querySelectorAll('input:checked')].map((b) => b.value),
        customRegistry,
        disableFeatures: [...[...$('if-feat-off').querySelectorAll('input:checked')].map((b) => b.value), ...lines('if-features')],
        driverIds: [...$('if-drivers').querySelectorAll('input:checked')].map((b) => b.value),
        updateIds: [...$('if-updates').querySelectorAll('input:checked')].map((b) => b.value),
        latestUpdate: $('if-latest').checked,
        enableFeatures: [...[...$('if-feat-on').querySelectorAll('input:checked')].map((b) => b.value), ...lines('if-features-on')],
        modelDrivers: $('if-model-drivers').checked,
        keepBuilds: Number($('if-keep').value),
        rebuild: $('if-rebuild').checked ? { builderId: $('if-rebuild-pc').value, daysAfterPatchTuesday: Number($('if-rebuild-days').value) } : null,
        afterSteps: [...$('if-steps').children].map((r) => ({
          kind: r.querySelector('.step-kind').value,
          ref: r.querySelector('.step-ref')?.value.trim() || null,
          continueOnError: r.querySelector('.step-continue').value === 'go',
          when: readWhen(r),
        })),
        firstSignIn: [...$('if-signin').children].map((r) => ({
          name: r.querySelector('.signin-name').value.trim(), command: r.querySelector('.signin-command').value, when: readWhen(r),
        })),
        files: [...$('if-files').children].map((r) => ({ fileId: r.querySelector('.file-pick').value, folder: r.querySelector('.file-folder').value.trim().replace(/^[A-Za-z]:\\/, '') })),
        look: {
          startPins: [...[...$('if-start').querySelectorAll('input:checked')].map((b) => b.value), ...lines('if-start-own')],
          taskbarPins: [...[...$('if-taskbar').querySelectorAll('input:checked')].map((b) => b.value), ...lines('if-taskbar-own')],
          browser: $('if-browser').value || null,
          pdfApp: $('if-pdf').value || null,
          defaultAppsXml: $('if-defaults-xml').value.trim() || null,
          wallpaperFileId: $('if-wallpaper').value || null,
          supportName: $('if-sup-name').value.trim() || null,
          supportPhone: $('if-sup-phone').value.trim() || null,
          supportUrl: $('if-sup-url').value.trim() || null,
          supportHours: $('if-sup-hours').value.trim() || null,
          mediaApp: $('if-media').value || null,
          desktopLinks: [...$('if-links').children].map((r) => ({ name: r.querySelector('.link-name').value.trim(), url: r.querySelector('.link-url').value.trim() })),
          theme: ($('if-theme-windows').value || $('if-theme-apps').value || $('if-theme-transparency').value || $('if-theme-accent-taskbar').checked || $('if-theme-accent-titles').checked) ? {
            windows: $('if-theme-windows').value || null,
            apps: $('if-theme-apps').value || null,
            transparency: $('if-theme-transparency').value ? $('if-theme-transparency').value === 'on' : null,
            accentOnTaskbar: $('if-theme-accent-taskbar').checked,
            accentOnTitleBars: $('if-theme-accent-titles').checked,
          } : null,
        },
        setup: currentSetup(),
      },
    };
    const saved = editingImage
      ? await api(`imaging/images/${editingImage.id}`, { method: 'PUT', body: JSON.stringify(body) })
      : await api('imaging/images', { method: 'POST', body: JSON.stringify(body) });
    if (imageFormOnPage()) {
      toast(saved.builtVersion && saved.settingsChangedSinceBuild
        ? `Saved ${saved.name}. Changes on tabs marked build take effect at the next build; the rest apply to the next PC that installs.`
        : saved.builtVersion ? `Saved ${saved.name}. It applies to the next PC that installs.` : `Saved ${saved.name}. Build it on a Windows PC to install it.`, 'ok');
      imagePage.filled = false;
      imagePage.dirty = false;
      loadImaging();
      return;
    }
    toast(`Saved ${saved.name}. Build it on a Windows PC to install it.`, 'ok');
    closeDrawer();
    location.hash = `image/${saved.id}`;
  });

  $('if-delete').addEventListener('click', () => { if (editingImage) deleteImage(editingImage); });

  // ---------- Configurations ----------

  const configTypes = {
    policies: { name: 'Windows settings', icon: 'sliders', blurb: 'Any of about 135 Windows settings, applied as local Group Policy, plus your own registry values.' },
    'windows-update': { name: 'Windows Update control', icon: 'refresh-cw', blurb: 'Only DeviceHaven installs Windows updates: Windows stops on its own and Settings loses its update buttons.' },
    printers: { name: 'Printers', icon: 'printer', blurb: 'Network and shared printers, added for everyone who signs in.' },
    wifi: { name: 'Wi-Fi', icon: 'wifi', blurb: 'Wi-Fi networks saved for every user. Passwords are encrypted and never shown again.' },
    certificates: { name: 'Certificates', icon: 'badge-check', blurb: 'Public certificates to trust, such as your own root CA.' },
    browser: { name: 'Chrome and Edge', icon: 'globe', blurb: 'Install or block extensions, block sites, turn off the password manager.' },
    'admin-rights': { name: 'Local administrators', icon: 'shield', blurb: 'Only the accounts you allow stay in the Administrators group.' },
    'programs-usb': { name: 'Programs and USB drives', icon: 'ban', blurb: 'Block programs by file name, and allow, make read-only or block USB drives.' },
    'admin-password': { name: 'Local admin password', icon: 'key-round', blurb: 'A unique password on one admin account per PC, kept here and changed on a schedule.' },
    'remote-access': { name: 'Remote access', icon: 'screen-share', blurb: 'Connect to the remote screen without asking, and at the sign-in screen.' },
  };
  const statusNames = { applied: 'Applied', pending: 'Pending', failed: 'Failed', 'old-agent': 'Agent too old', paused: 'Paused' };
  const statusClass = { applied: 'approved', pending: '', failed: 'failed', 'old-agent': 'failed', paused: 'paused' };
  let configFilter = 'all';
  let editingConfig = null;
  let configType = null;

  const groupById = (id) => state.groups.find((g) => String(g.id) === String(id));
  const deviceById = (id) => state.devices.find((d) => d.id === id);
  function configTargetText(targets) {
    const inc = targets.filter((t) => !t.exclude), exc = targets.filter((t) => t.exclude);
    const groups = [...inc.filter((t) => t.kind === 'group').map((t) => groupById(t.id)?.name ?? 'a deleted group'),
      ...inc.filter((t) => t.kind === 'smart').map((t) => smartById(t.id)?.name ?? 'a deleted smart group')];
    const pcs = inc.filter((t) => t.kind === 'device').length;
    const parts = [...groups.slice(0, 3), groups.length > 3 ? `${groups.length - 3} more groups` : null, pcs ? plural(pcs, 'PC') : null].filter(Boolean);
    return [parts.length ? parts.join(', ') : 'Nowhere yet', exc.length ? `${plural(exc.length, 'exclusion')}` : null];
  }
  function statusBar(c) {
    const n = c.counts;
    if (c.paused) return el('span', { class: 'pill paused' }, 'Paused');
    if (!n.total) return el('span', { class: 'muted' }, 'No PCs yet');
    const seg = (count, cls) => count ? el('span', { class: `seg ${cls}`, style: null }) : null;
    const bar = el('div', { class: 'status-bar', role: 'img', 'aria-label': `${n.applied} applied, ${n.pending} pending, ${n.failed} failed` },
      seg(n.applied, 'ok'), seg(n.pending, 'wait'), seg(n.failed, 'bad'));
    [...bar.children].forEach((x) => { const v = x.classList.contains('ok') ? n.applied : x.classList.contains('wait') ? n.pending : n.failed; x.style.flexGrow = String(v); });
    return el('div', { class: 'status-cell' }, bar, el('span', { class: 'small muted' },
      [`${n.applied} of ${n.total} applied`, n.failed ? `${n.failed} failed` : null, n.pending ? `${n.pending} pending` : null].filter(Boolean).join(', ')));
  }

  async function loadConfigurations() {
    smartMemberCache.clear();
    const [list] = await Promise.all([api('configurations'), state.groups.length ? null : api('groups').then((g) => { state.groups = g; }),
      api('smart-groups').then((g) => { state.smartGroups = g; }).catch(() => {}),
      state.devices.length ? null : api('devices').then((d) => { state.devices = d; })]);
    state.configurations = list;
    const admin = isFullAdmin();
    const types = ['all', ...Object.keys(configTypes).filter((t) => list.some((c) => c.type === t))];
    if (!types.includes(configFilter)) configFilter = 'all';
    $('cf-filter').replaceChildren(...types.map((t) => el('button', { type: 'button', role: 'tab', 'aria-selected': String(t === configFilter),
      onclick: () => { configFilter = t; loadConfigurations(); } }, t === 'all' ? 'All' : configTypes[t].name, ' ',
      el('span', { class: 'count' }, t === 'all' ? list.length : list.filter((c) => c.type === t).length))));
    const words = $('cf-search').value.trim().toLowerCase().split(/\s+/).filter(Boolean);
    const shown = list.filter((c) => (configFilter === 'all' || c.type === configFilter)
      && words.every((w) => `${c.name} ${c.description ?? ''} ${c.typeName}`.toLowerCase().includes(w)));
    $('configurations').replaceChildren(...shown.map((c) => {
      const [to, ex] = configTargetText(c.targets);
      return clickableRow(el('tr', {},
        el('td', {}, el('span', { class: 'name' }, c.name), c.description ? el('span', { class: 'sub-line' }, c.description) : null),
        el('td', { class: 'nowrap' }, el('span', { class: 'type-chip' }, icon(configTypes[c.type]?.icon ?? 'sliders', 'sm'), c.typeName)),
        el('td', {}, to, ex ? el('span', { class: 'sub-line' }, ex) : null),
        el('td', {}, statusBar(c)),
        el('td', { class: 'nowrap' }, c.priority >= 90 ? 'High' : c.priority <= 10 ? 'Low' : 'Normal'),
        el('td', { class: 'nowrap' }, ago(c.updatedAt), el('span', { class: 'sub-line' }, c.updatedBy)),
        el('td', { class: 'actions-cell' }, moreMenu([
          { label: admin ? 'Edit' : 'View', icon: admin ? 'pencil' : 'eye', onclick: () => openConfig(c) },
          { label: 'Status on each PC', icon: 'list', onclick: () => openConfigStatus(c) },
          admin ? { label: 'Re-apply everywhere', icon: 'refresh-cw', onclick: () => configAction(c, 'reapply') } : null,
          admin ? { label: c.paused ? 'Resume' : 'Pause', icon: c.paused ? 'play' : 'pause', onclick: () => configAction(c, c.paused ? 'resume' : 'pause') } : null,
          admin ? { label: 'Duplicate', icon: 'copy', onclick: () => openConfig({ ...c, id: null, name: `${c.name} (copy)` }) } : null,
          admin ? '-' : null,
          admin ? { label: 'Delete configuration', icon: 'trash-2', danger: true, onclick: () => deleteConfig(c) } : null,
        ], `Actions for ${c.name}`))), () => openConfig(c));
    }));
    $('no-configurations').hidden = list.length > 0;
    $('cf-empty-types').replaceChildren(...typeCards((t) => openConfig(null, t)));
  }
  $('cf-search').addEventListener('input', () => loadConfigurations());

  // ---------- Policies ----------
  // Windows settings kept on PCs as Windows policy: lock, power, updates, privacy, browsers, security, sign-in.

  let policyMetaCache = null;
  async function policyMeta() {
    policyMetaCache ??= await api('policy-settings');
    return policyMetaCache;
  }
  const policyDef = (id) => policyMetaCache?.settings.find((s) => s.id === id);
  const hourText = (h) => (h === 0 ? '12 am' : h < 12 ? `${h} am` : h === 12 ? '12 pm' : `${h - 12} pm`);

  /** A setting's value in words: "10 minutes", "Never", "Sleep", "8 am to 6 pm". */
  function policyValueText(def, value) {
    if (!def) return value;
    if (value === '~disabled') return 'Disabled';
    if (def.kind === 'number') return value === '0' && def.unit === 'minutes' && def.min === 0 ? 'Never' : `${value} ${def.unit ?? ''}`.trim();
    if (def.kind === 'choice') return def.options.find((o) => o.value === value)?.label ?? value;
    if (def.kind === 'hours') { const [a, b] = value.split('-').map(Number); return `${hourText(a)} to ${hourText(b)}`; }
    return value;
  }

  const policyStateClass = { applied: 'ok', corrected: 'warn', failed: 'bad', pending: '', 'old-agent': 'warn', skipped: 'paused', none: 'paused' };

  /** How many settings a policy manages in each area. */
  function policySummary(p) {
    const meta = policyMetaCache;
    const parts = meta.areas.map((a) => [a, meta.settings.filter((s) => s.area === a.id && p.settings[s.id] !== undefined).length]).filter(([, n]) => n);
    if (p.custom?.length) parts.push([{ title: 'Registry' }, p.custom.length]);
    return parts.length ? el('span', { class: 'chips static' }, ...parts.map(([a, n]) => el('span', { class: 'pill tag' }, `${a.title} ${n}`)))
      : el('span', { class: 'muted' }, 'Nothing managed');
  }

  async function loadPolicies() {
    const [meta, list, corrections, conflicts] = await Promise.all([policyMeta(), api('policies'), api('policies/corrections'), api('policies/conflicts'),
      state.groups.length ? null : api('groups').then((g) => { state.groups = g; }),
      state.smartGroups ? null : api('smart-groups').then((g) => { state.smartGroups = g; }).catch(() => { state.smartGroups = []; })]);
    state.policies = list;
    const admin = isFullAdmin();
    const sorted = [...list].sort((a, b) => a.name.localeCompare(b.name));
    $('po-rows').replaceChildren(...sorted.map((p) => clickableRow(el('tr', {},
      el('td', {}, el('span', { class: 'name' }, p.name), p.description ? el('span', { class: 'sub-line' }, p.description) : null),
      el('td', { class: 'wrap-cell' }, p.linkedTo || el('span', { class: 'warn-text' }, 'Not linked: no PCs get it'),
        p.appliesTo ? el('span', { class: 'sub-line' }, `Applies to ${p.appliesTo}`) : null,
        p.targets.some((t) => t.exclude) ? el('span', { class: 'sub-line' }, `Excludes ${p.targets.filter((t) => t.exclude).map((t) => t.name).join(', ')}`) : null),
      el('td', {}, el('span', { class: `pill ${p.status === 'enabled' ? 'ok' : p.status === 'disabled' ? 'bad' : 'warn'}` }, p.statusText)),
      el('td', {}, policySummary(p), p.conflicts?.length ? el('span', { class: 'sub-line warn' }, `${plural(p.conflicts.length, 'conflict')} with other GPOs`) : null),
      el('td', {}, statusBar(p)),
      el('td', { class: 'nowrap' }, ago(p.updatedAt), el('span', { class: 'sub-line' }, p.updatedBy)),
      el('td', { class: 'actions-cell' }, moreMenu([
        { label: admin ? 'Edit' : 'Open', icon: admin ? 'pencil' : 'eye', onclick: () => openGpo(p.id) },
        { label: 'Status on each PC', icon: 'list', onclick: () => openGpo(p.id, 'status') },
        { label: 'History', icon: 'history', onclick: () => openGpo(p.id, 'history') },
        admin ? { label: 'Apply now', icon: 'refresh-cw', onclick: () => applyPolicyNow(p) } : null,
        admin ? { label: 'Copy', icon: 'copy', onclick: () => newGpo({ copyOf: p }) } : null,
        admin ? '-' : null,
        admin ? { label: 'Delete GPO', icon: 'trash-2', danger: true, onclick: () => deletePolicy(p) } : null,
      ], `Actions for ${p.name}`))), () => openGpo(p.id))));
    $('po-empty').hidden = list.length > 0;
    $('po-conflicts-card').hidden = conflicts.length === 0;
    $('po-conflicts').replaceChildren(...conflicts.map((c) => el('tr', {},
      el('td', {}, el('strong', {}, c.title)),
      el('td', {}, ...c.policies.map((x) => el('div', {}, x.id === c.winnerId ? el('span', { class: 'pill ok' }, 'Wins') : null, ' ', x.name, ': ',
        el('span', { class: 'muted' }, policyValueText(policyDef(c.settingId), x.value))))),
      el('td', {}, plural(c.pcs, 'PC')))));
    $('po-templates').replaceChildren(...meta.templates.map((t) => el('button', { type: 'button', class: 'type-card', onclick: () => newGpo({ templateId: t.id }) },
      el('span', { class: 'item-icon' }, icon(t.id === 'blank' ? 'plus' : 'lock')), el('span', {}, el('strong', {}, t.name), el('span', { class: 'small muted' }, t.description)))));
    $('po-corrections').replaceChildren(...corrections.slice(0, 100).map((c) => el('tr', {},
      el('td', { class: 'nowrap' }, ago(c.at)),
      el('td', {}, el('a', { href: `#device/${c.deviceId}` }, c.hostname)),
      el('td', {}, c.setting))));
    $('po-corrections-empty').hidden = corrections.length > 0;
    if (policyPane !== 'list') showPolicyPane(policyPane);
  }

  /** "Kids (copy)", then "Kids (copy 2)" and so on: a name no other policy has. */
  function copyName(name) {
    const taken = new Set((state.policies ?? []).map((p) => p.name.toLowerCase()));
    for (let n = 1; ; n++) {
      const candidate = `${name.slice(0, 50)} (copy${n === 1 ? '' : ` ${n}`})`;
      if (!taken.has(candidate.toLowerCase())) return candidate;
    }
  }

  async function applyPolicyNow(p) {
    const r = await api(`policies/${p.id}/apply-now`, { method: 'POST' });
    toast(r.devices ? `${plural(r.connected, 'PC')} of ${r.devices} checking in now. The rest pick it up at their next check-in.` : `${p.name} isn't for any PCs yet.`, 'ok');
  }

  async function deletePolicy(p) {
    if (!await ask(`Delete ${p.name}?`, 'Its links go too, and its settings come off every PC it reached, unless another GPO sets them. This can\'t be undone.', { ok: 'Delete GPO', danger: true })) return;
    await api(`policies/${p.id}`, { method: 'DELETE' });
    toast(`Deleted ${p.name}.`, 'ok');
    loadPolicies();
  }

  /**
   * The control for one setting: a list for choices, or "Not managed / Set to" plus the value.
   * get() returns the value, or null for not managed.
   */
  function policyControl(def, value, unmanaged = 'Not managed') {
    if (def.kind === 'choice') {
      const sel = el('select', { 'aria-label': def.title }, el('option', { value: '' }, unmanaged), ...def.options.map((o) => el('option', { value: o.value }, o.label)));
      sel.value = value ?? '';
      return { node: sel, get: () => sel.value || null };
    }
    const mode = el('select', { 'aria-label': `${def.title}: managed or not` }, el('option', { value: '' }, unmanaged), el('option', { value: 'on' }, def.kind === 'hours' ? 'From' : 'Set to'));
    let parts;
    let read;
    if (def.kind === 'number') {
      const n = el('input', { type: 'number', min: def.min, max: def.max, step: 1, value: value ?? def.default, 'aria-label': `${def.title} (${def.unit ?? 'number'})`, required: true });
      parts = [n, el('span', { class: 'muted small' }, def.unit ?? '')];
      read = () => n.value.trim();
    } else if (def.kind === 'hours') {
      const [a, b] = (value ?? def.default).split('-');
      const hour = (v, label) => {
        const s = el('select', { 'aria-label': label }, ...Array.from({ length: 24 }, (_, i) => el('option', { value: String(i) }, hourText(i))));
        s.value = String(Number(v));
        return s;
      };
      const from = hour(a, `${def.title}: from`);
      const to = hour(b, `${def.title}: to`);
      parts = [from, el('span', { class: 'muted small' }, 'to'), to];
      read = () => `${from.value}-${to.value}`;
    } else {
      const t = el('input', { type: 'text', value: value ?? def.default, maxlength: def.maxLength, placeholder: def.default, 'aria-label': def.title, required: true,
        class: def.maxLength <= 10 ? 'short' : 'text' });
      parts = [t];
      read = () => t.value.trim();
    }
    const inputs = el('span', { class: 'pol-inputs' }, ...parts);
    mode.value = value == null ? '' : 'on';
    const sync = () => { inputs.hidden = !mode.value; };
    mode.addEventListener('change', sync);
    sync();
    return { node: el('span', { class: 'pol-control' }, mode, inputs), get: () => (mode.value ? read() : null) };
  }

  function policyRow(def, control) {
    return el('div', { class: 'pol-row' },
      el('div', { class: 'pol-label' }, el('strong', {}, def.title), def.help ? el('small', {}, def.help) : null, def.note ? el('small', {}, def.note) : null),
      control.node);
  }

  /** One registry value a setting writes, as regedit would show it. */
  const regLine = (w) => el('div', { class: 'reg-line' },
    el('code', { class: 'reg-path' }, w.path),
    el('span', {}, el('code', {}, w.name), el('span', { class: 'muted' }, ` ${w.type} `), el('code', {}, w.data === '' ? '(empty)' : w.data)));

  /** What a setting writes with a value, from the server, remembered. */
  const policyWritesCache = new Map();
  function policyWrites(id, value) {
    const key = `${id}\n${value}`;
    if (!policyWritesCache.has(key)) {
      policyWritesCache.set(key, api('policy-settings/preview', { method: 'POST', body: JSON.stringify({ id, value }) })
        .catch(() => { policyWritesCache.delete(key); return { problem: 'Couldn\'t check this value.' }; }));
    }
    return policyWritesCache.get(key);
  }

  /** The value box for a setting a policy manages: no "Not managed" here, you remove the setting instead. */
  function settingInput(def, value) {
    value ??= def.default;
    if (def.kind === 'choice') {
      const sel = el('select', { 'aria-label': def.title }, ...def.options.map((o) => el('option', { value: o.value }, o.label)));
      sel.value = def.options.some((o) => o.value === value) ? value : def.options[0].value;
      return { node: sel, get: () => sel.value };
    }
    if (def.kind === 'number') {
      const n = el('input', { type: 'number', min: def.min, max: def.max, step: 1, value, 'aria-label': `${def.title} (${def.unit ?? 'number'})`, required: true });
      return { node: el('span', { class: 'pol-inputs' }, n, el('span', { class: 'muted small' }, def.unit ?? '')), get: () => n.value.trim() };
    }
    if (def.kind === 'hours') {
      const [a, b] = value.split('-');
      const hour = (v, label) => {
        const s = el('select', { 'aria-label': label }, ...Array.from({ length: 24 }, (_, i) => el('option', { value: String(i) }, hourText(i))));
        s.value = String(Number(v));
        return s;
      };
      const from = hour(a, `${def.title}: from`);
      const to = hour(b, `${def.title}: to`);
      return { node: el('span', { class: 'pol-inputs' }, from, el('span', { class: 'muted small' }, 'to'), to), get: () => `${from.value}-${to.value}` };
    }
    const t = el('input', { type: 'text', value, maxlength: def.maxLength, placeholder: def.default, 'aria-label': def.title, required: true,
      class: def.maxLength <= 10 ? 'short' : 'text' });
    return { node: t, get: () => t.value.trim() };
  }

  // ----- Group Policy: the tree of groups and the GPOs linked at each place -----

  /** The groups in tree order (each followed by the groups inside it), with their depth. */
  function gpOrdered(gp) {
    const out = [];
    const walk = (parent, depth) => {
      for (const g of gp.groups.filter((x) => (x.parentId ?? null) === parent)) { out.push({ ...g, depth }); walk(g.id, depth + 1); }
    };
    walk(null, 0);
    // Groups whose parent can't be seen (a technician limited to some groups) at the top.
    for (const g of gp.groups) if (!out.some((x) => x.id === g.id)) out.push({ ...g, depth: 0 });
    return out;
  }

  /** Every place a GPO can be linked: Every PC, the groups in tree order, the smart groups. */
  function gpPlaces(gp) {
    return [{ kind: 'root', id: null, label: 'Every PC', depth: 0 },
      ...gpOrdered(gp).map((g) => ({ kind: 'group', id: String(g.id), label: g.name, depth: g.depth + 1 })),
      ...gp.smart.map((g) => ({ kind: 'smart', id: String(g.id), label: `${g.name} (smart group)`, depth: 0 }))];
  }

  function gpPlaceName(gp, l) {
    if (l.kind === 'root') return 'Every PC';
    if (l.kind === 'group') return gp.groups.find((g) => String(g.id) === String(l.id))?.name ?? '(deleted group)';
    return `${gp.smart.find((g) => String(g.id) === String(l.id))?.name ?? '(deleted smart group)'} (smart group)`;
  }

  let gpTree = null;
  let gpSelected = { kind: 'root', id: null };
  async function loadGpTree() {
    gpTree = await api('gp/tree');
    const place = (kind, id) => kind === 'root' || (kind === 'group' ? gpTree.groups : gpTree.smart).some((g) => String(g.id) === String(id));
    if (!place(gpSelected.kind, gpSelected.id)) gpSelected = { kind: 'root', id: null };
    const item = (kind, id, label, depth, ic, linkCount, extra = null) => {
      const on = gpSelected.kind === kind && String(gpSelected.id ?? '') === String(id ?? '');
      return el('button', { type: 'button', class: `gp-node d${Math.min(depth, 9)}${on ? ' on' : ''}`, 'aria-current': on ? 'true' : null,
        onclick: () => { gpSelected = { kind, id: id == null ? null : String(id) }; loadGpTree(); } },
      icon(ic, 'sm'), el('span', { class: 'gp-node-name' }, label), extra, linkCount ? el('span', { class: 'count' }, String(linkCount)) : null);
    };
    $('gp-tree').replaceChildren(
      item('root', null, 'Every PC', 0, 'globe', gpTree.root.links.length),
      ...gpOrdered(gpTree).map((g) => item('group', g.id, g.name, g.depth + 1, 'folder', g.links.length,
        g.blockInheritance ? el('span', { class: 'gp-block', title: 'Blocks inheritance' }, icon('ban', 'sm')) : null)),
      ...(gpTree.smart.length ? [el('div', { class: 'gp-tree-h' }, 'Smart groups')] : []),
      ...gpTree.smart.map((g) => item('smart', g.id, g.name, 0, 'filter', g.links.length)));
    await drawGpDetail();
  }

  async function drawGpDetail() {
    const admin = isFullAdmin();
    const { kind, id } = gpSelected;
    const group = kind === 'group' ? gpTree.groups.find((g) => String(g.id) === id) : null;
    const smart = kind === 'smart' ? gpTree.smart.find((g) => String(g.id) === id) : null;
    const at = kind === 'root' ? gpTree.root : group ?? smart;
    const name = gpPlaceName(gpTree, gpSelected);
    const linked = at.links;

    const move = async (i, by) => {
      const ids = linked.map((l) => l.policyId);
      const [m] = ids.splice(i, 1);
      ids.splice(i + by, 0, m);
      await api('gp/links/order', { method: 'PUT', body: JSON.stringify({ kind, id, ids }) });
      loadGpTree();
    };
    const setLink = async (l, change) => {
      await api(`policies/${l.policyId}/links`, { method: 'POST', body: JSON.stringify({ kind, id, enforced: l.enforced, enabled: l.enabled, ...change }) });
      loadGpTree();
    };
    const unlink = async (l) => {
      if (!await ask(`Remove the link to ${l.name} from ${name}?`, 'The GPO stays, with its settings, and any other links it has. The PCs here stop getting it, unless it\'s linked somewhere else that reaches them.', { ok: 'Remove link', danger: true })) return;
      await api(`policies/${l.policyId}/links?kind=${kind}&target=${encodeURIComponent(id ?? '')}`, { method: 'DELETE' });
      loadGpTree();
    };
    const rows = linked.map((l, i) => {
      const enforced = el('input', { type: 'checkbox', 'aria-label': `Enforced: ${l.name}`, disabled: admin ? null : 'disabled' });
      enforced.checked = l.enforced;
      enforced.addEventListener('change', () => setLink(l, { enforced: enforced.checked }));
      const enabled = el('input', { type: 'checkbox', 'aria-label': `Link enabled: ${l.name}`, disabled: admin ? null : 'disabled' });
      enabled.checked = l.enabled;
      enabled.addEventListener('change', () => setLink(l, { enabled: enabled.checked }));
      const policy = (state.policies ?? []).find((x) => x.id === l.policyId);
      return el('tr', {},
        el('td', { class: 'nowrap' }, admin && linked.length > 1 ? el('span', { class: 'pol-order' },
          el('button', { type: 'button', class: 'btn icon ghost small', 'aria-label': `Move ${l.name} up`, disabled: i === 0 ? 'disabled' : null, onclick: () => move(i, -1) }, icon('arrow-up', 'sm')),
          el('button', { type: 'button', class: 'btn icon ghost small', 'aria-label': `Move ${l.name} down`, disabled: i === linked.length - 1 ? 'disabled' : null, onclick: () => move(i, 1) }, icon('arrow-down', 'sm'))) : null,
          el('strong', {}, String(l.order))),
        el('td', {}, el('a', { href: `#gpo/${l.policyId}` }, l.name),
          el('span', { class: 'sub-line' }, plural(l.settings, 'setting'))),
        el('td', {}, el('label', { class: 'check' }, enforced, l.enforced ? 'Yes' : 'No')),
        el('td', {}, el('label', { class: 'check' }, enabled, l.enabled ? 'Yes' : 'No')),
        el('td', {}, el('span', { class: `pill ${l.status === 'enabled' ? 'ok' : l.status === 'disabled' ? 'bad' : 'warn'}` }, l.statusText)),
        el('td', { class: 'actions-cell' }, admin ? el('button', { type: 'button', class: 'btn icon ghost small', 'aria-label': `Remove the link to ${l.name}`, title: 'Remove link', onclick: () => unlink(l) }, icon('x', 'sm')) : null));
    });

    // Link a GPO that isn't linked here yet, or make a new one linked here.
    const pick = el('select', { 'aria-label': `GPO to link to ${name}` }, el('option', { value: '' }, 'Link an existing GPO…'),
      ...gpTree.policies.filter((x) => !linked.some((l) => l.policyId === x.id)).map((x) => el('option', { value: x.id }, x.name)));
    pick.addEventListener('change', async () => {
      if (!pick.value) return;
      await api(`policies/${pick.value}/links`, { method: 'POST', body: JSON.stringify({ kind, id, enforced: false, enabled: true }) });
      loadPolicies();
    });
    const lead = kind === 'root'
      ? 'GPOs linked here reach every PC, like a domain in Active Directory, unless a group blocks inheritance. They come last, so anything linked nearer a PC wins.'
      : kind === 'smart'
        ? 'GPOs linked here reach the PCs that match the smart group\'s rules. They come after the PC\'s own group and the groups above it, and before Every PC.'
        : `GPOs linked here reach the PCs in ${group.name} (${group.deviceCount ? plural(group.deviceCount, 'PC') : 'none yet'}) and the PCs in the groups inside it.`;
    const path = group ? gpPathTo(group) : [];
    const linksCard = el('div', { class: 'card' },
      el('div', { class: 'card-head' }, el('div', {},
        path.length > 1 ? el('p', { class: 'gp-path small muted' }, ['Every PC', ...path.map((g) => g.name)].join(' › ')) : null,
        el('h2', {}, `Linked Group Policy Objects: ${name}`), el('p', { class: 'muted small' }, lead))),
      rows.length ? el('div', { class: 'table-wrap' }, el('table', { class: 'dense' },
        el('thead', {}, el('tr', {}, ...['Link order', 'GPO', 'Enforced', 'Link enabled', 'GPO status', ''].map((t) => el('th', {}, t)))),
        el('tbody', {}, ...rows)))
        : el('div', { class: 'empty-state' }, icon('lock'), el('strong', {}, 'Nothing linked here'), el('span', {}, 'Link a GPO here and the PCs here get it.')),
      linked.length > 1 ? el('p', { class: 'muted small gp-note' }, 'Link order 1 wins when two GPOs linked here set the same thing.') : null,
      admin ? el('div', { class: 'gp-tools' }, pick,
        el('button', { type: 'button', class: 'btn', onclick: () => newGpo({ linkHere: { kind, id } }) }, icon('plus'), 'New GPO linked here'),
        el('button', { type: 'button', class: 'btn', onclick: () => refreshPlace(kind, id, name) }, icon('refresh-cw'), 'Refresh policy on these PCs')) : null);

    const cards = [linksCard];
    if (group) {
      // Where the group sits, and whether it takes what's linked above it.
      const block = el('input', { type: 'checkbox', disabled: admin ? null : 'disabled' });
      block.checked = group.blockInheritance;
      const parent = el('select', { 'aria-label': `Where ${group.name} sits`, disabled: admin ? null : 'disabled' },
        el('option', { value: '' }, 'Top level (under Every PC)'),
        ...gpOrdered(gpTree).filter((g) => g.id !== group.id && !gpPathTo(g).some((x) => x.id === group.id))
          .map((g) => el('option', { value: g.id }, `${'\u00a0\u00a0'.repeat(g.depth)}${g.name}`)));
      parent.value = group.parentId ?? '';
      const place = async () => {
        await api(`gp/groups/${group.id}/placement`, { method: 'PUT', body: JSON.stringify({ parentId: parent.value ? Number(parent.value) : null, blockInheritance: block.checked }) })
          .catch(() => {});
        loadGpTree();
      };
      block.addEventListener('change', place);
      parent.addEventListener('change', place);
      cards.push(el('div', { class: 'card' },
        el('div', { class: 'card-head' }, el('div', {}, el('h2', {}, 'Group'), el('p', { class: 'muted small' }, 'Groups can sit inside other groups, like OUs. A PC is in one group, and gets what\'s linked to it and to every group above it.'))),
        el('div', { class: 'gp-group-form' },
          el('label', {}, 'Inside', parent),
          el('label', { class: 'check' }, block, el('span', {}, 'Block inheritance', el('small', {}, 'GPOs linked above this group don\'t reach its PCs, except enforced ones.'))),
          admin ? el('button', { type: 'button', class: 'btn', onclick: () => newGpGroup(group) }, icon('plus'), 'New group inside') : null)));

      const inh = await api(`gp/groups/${group.id}/inheritance`);
      cards.push(el('div', { class: 'card' },
        el('div', { class: 'card-head' }, el('div', {}, el('h2', {}, 'Group Policy inheritance'),
          el('p', { class: 'muted small' }, `What a PC in ${group.name} gets from links, the winner first. Smart groups a PC is in add theirs, after its groups and before Every PC.`))),
        inh.policies.length ? el('div', { class: 'table-wrap' }, el('table', { class: 'dense' },
          el('thead', {}, el('tr', {}, ...['Precedence', 'GPO', 'Location', 'Enforced', 'GPO status', 'Filters'].map((t) => el('th', {}, t)))),
          el('tbody', {}, ...inh.policies.map((x) => el('tr', {},
            el('td', {}, el('strong', {}, String(x.precedence))),
            el('td', {}, x.name),
            el('td', {}, x.where, x.inherited ? el('span', { class: 'sub-line' }, 'Inherited') : null),
            el('td', {}, x.enforced ? el('span', { class: 'pill warn' }, 'Enforced') : 'No'),
            el('td', {}, x.statusText),
            el('td', { class: 'wrap-cell small' }, x.appliesTo ? el('div', {}, `Applies to ${x.appliesTo}`) : null,
              x.excluded.length ? el('div', {}, `Excludes ${x.excluded.join(', ')}`) : null,
              !x.appliesTo && !x.excluded.length ? el('span', { class: 'muted' }, 'None') : null))))))
          : el('div', { class: 'empty-state' }, icon('lock'), el('strong', {}, 'Nothing reaches these PCs'), el('span', {}, 'Link a GPO here, above, or to Every PC.')),
        inh.blocked.length ? el('p', { class: 'muted small gp-note' }, icon('ban', 'sm'),
          `Blocked by Block inheritance: ${inh.blocked.map((b) => `${b.name} (linked to ${b.where})`).join(', ')}.`) : null));
    }
    $('gp-detail').replaceChildren(...cards);
  }

  /** Refresh policy now on every PC at a place in the tree (like gpupdate /force on an OU). */
  async function refreshPlace(kind, id, name) {
    const r = await api('gp/refresh', { method: 'POST', body: JSON.stringify({ kind, id }) }).catch(() => null);
    if (!r) return;
    toast(!r.devices ? `There are no PCs in ${name}.`
      : r.devices === r.connected ? `${plural(r.devices, 'PC')} in ${name} ${r.devices === 1 ? 'is' : 'are'} applying ${r.devices === 1 ? 'its' : 'their'} GPOs again now.`
        : !r.connected ? `${plural(r.devices, 'PC')} in ${name}: ${r.devices === 1 ? 'it applies its' : 'they apply their'} GPOs again when ${r.devices === 1 ? 'it next checks' : 'they next check'} in.`
          : `${plural(r.devices, 'PC')} in ${name}: ${r.connected} applying GPOs again now, the rest when they next check in.`, r.devices ? 'ok' : 'info');
  }

  function gpPathTo(group) {
    const path = [];
    for (let g = group; g && !path.includes(g); g = gpTree.groups.find((x) => x.id === g.parentId)) path.unshift(g);
    return path;
  }

  async function newGpGroup(parent) {
    const input = el('input', { required: true, maxlength: 64, placeholder: 'e.g. Laptops' });
    const form = el('form', { class: 'stack' }, el('label', {}, 'Name', input),
      el('p', { class: 'muted small' }, `It goes inside ${parent.name}, and its PCs get what's linked to ${parent.name} and above. Move PCs into it from Devices.`),
      el('div', { class: 'row-actions' }, el('button', { type: 'submit', class: 'btn primary' }, 'Create group'), el('button', { type: 'button', class: 'btn ghost', onclick: () => closeDrawer() }, 'Cancel')));
    form.addEventListener('submit', async (e) => {
      e.preventDefault();
      const r = await api('groups', { method: 'POST', body: JSON.stringify({ name: input.value }) }).catch(() => null);
      if (!r) return;
      await api(`gp/groups/${r.id}/placement`, { method: 'PUT', body: JSON.stringify({ parentId: parent.id, blockInheritance: false }) }).catch(() => {});
      closeDrawer();
      state.groups = await api('groups');
      gpSelected = { kind: 'group', id: String(r.id) };
      loadGpTree();
    });
    openDrawer(form, `New group inside ${parent.name}`);
  }

  /** replaceChildren that skips null and false, and flattens lists. */
  const fill = (node, ...kids) => node.replaceChildren(...kids.flat(Infinity).filter((k) => k != null && k !== false));

  // ---------- The GPO editor (like the Group Policy Management Editor) ----------
  // A GPO opens as its own page: the settings tree with each setting's state (Not configured, Enabled or
  // Disabled), its Scope, Details, the status on each PC and its History. Nothing reaches PCs until
  // Review and save, which shows old and new, who gets it and who wins, and keeps a reason.

  let gpo = null;        // the open editor
  let gpoDraft = null;   // what a new GPO starts from: { templateId, linkHere, copyOf }
  let gpoNextTab = null;

  /** Opens the editor for a new GPO: from a template, a copy, or linked to a place. */
  function newGpo(draft = {}) {
    gpoDraft = draft;
    if (location.hash === '#gpo/new') show('gpo/new'); else location.hash = 'gpo/new';
  }
  function openGpo(id, tab = null) { gpoNextTab = tab; location.hash = `gpo/${id}`; }

  const gpoStatusNames = [['enabled', 'Enabled'], ['user-disabled', 'User configuration settings disabled'],
    ['computer-disabled', 'Computer configuration settings disabled'], ['disabled', 'All settings disabled']];

  /** A GPO as the editor holds it: plain values, so saved and working copies compare. */
  function gpoSnap(p) {
    return {
      name: p?.name ?? '', description: p?.description ?? '', status: p?.status ?? 'enabled',
      settings: new Map(Object.entries(p?.settings ?? {})),
      comments: new Map(Object.entries(p?.comments ?? {})),
      custom: (p?.custom ?? []).map((c) => ({ title: c.title, user: !!c.user, key: c.key, name: c.name, type: c.type, data: c.data })),
      links: (p?.links ?? []).map((l) => ({ kind: l.kind, id: l.id == null ? null : String(l.id), enforced: !!l.enforced, enabled: l.enabled !== false })),
      targets: (p?.targets ?? []).map((t) => ({ kind: t.kind, id: String(t.id), exclude: !!t.exclude })),
    };
  }
  const gpoState = (v) => (v == null ? 'none' : v === '~disabled' ? 'disabled' : 'enabled');
  const gpoStateText = { none: 'Not configured', enabled: 'Enabled', disabled: 'Disabled' };

  /** What's different between the saved GPO and the editor, a line each. */
  function gpoDiff(a, b) {
    const out = [];
    if (a.name.trim() !== b.name.trim()) out.push('Name');
    if ((a.description ?? '').trim() !== (b.description ?? '').trim()) out.push('Description');
    if (a.status !== b.status) out.push('GPO status');
    for (const id of new Set([...a.settings.keys(), ...b.settings.keys()])) if (a.settings.get(id) !== b.settings.get(id)) out.push(`setting:${id}`);
    for (const id of new Set([...a.comments.keys(), ...b.comments.keys()])) {
      if ((a.comments.get(id) ?? '') !== (b.comments.get(id) ?? '') && b.settings.has(id)) out.push(`comment:${id}`);
    }
    if (JSON.stringify(a.custom) !== JSON.stringify(b.custom)) out.push('Registry values');
    if (JSON.stringify(a.links) !== JSON.stringify(b.links)) out.push('Links');
    const key = (l) => l.map((t) => `${t.exclude ? '-' : '+'}${t.kind}:${t.id}`).sort().join(',');
    if (key(a.targets) !== key(b.targets)) out.push('Applies to and Excluded');
    return out;
  }

  /** The save body for the editor's GPO. */
  function gpoBody(w, extra = {}) {
    return {
      name: w.name, description: w.description, status: w.status,
      settings: Object.fromEntries(w.settings), custom: w.custom, links: w.links, targets: w.targets,
      comments: Object.fromEntries([...w.comments].filter(([id, t]) => t.trim() && (w.settings.has(id)))), ...extra,
    };
  }

  /** Where each setting sits in the editor's tree. */
  function gpoFolders(meta) {
    const half = (user) => {
      const defs = meta.settings.filter((d) => !!d.user === user);
      const areas = meta.areas.map((a) => {
        const inArea = defs.filter((d) => d.area === a.id);
        const cats = [...new Set(inArea.map((d) => d.category))];
        return { a, inArea, cats };
      }).filter((x) => x.inArea.length);
      return { defs, areas };
    };
    return { c: half(false), u: half(true) };
  }

  async function renderGpoPage(arg) {
    const root = $('gpo-root');
    const hash = location.hash;
    gpo = null;
    fill(root, el('div', { class: 'empty-state' }, icon('clock'), el('span', {}, 'Loading…')));
    const meta = await policyMeta();
    const [tree, detail] = await Promise.all([api('gp/tree'),
      arg === 'new' ? null : api(`policies/${arg}`).catch(() => null),
      state.devices.length ? null : api('devices').then((d) => { state.devices = d; }).catch(() => {}),
      state.policies ? null : api('policies').then((l) => { state.policies = l; }).catch(() => {}),
      state.groups.length ? null : api('groups').then((g) => { state.groups = g; }).catch(() => {})]);
    if (location.hash !== hash) return;
    const crumb = (text) => {
      const c = $('crumbs');
      const here = [...c.children].pop();
      if (here?.tagName === 'SPAN' && !here.classList.contains('sep')) here.replaceWith(el('a', { href: '#policies' }, here.textContent));
      c.append(el('span', { class: 'sep', 'aria-hidden': 'true' }, '›'), el('span', {}, text));
    };

    if (arg === 'new' && !gpoDraft) {
      // Start a new GPO: empty, or from a starter.
      crumb('New GPO');
      document.title = 'New GPO | DeviceHaven';
      fill(root, 
        el('div', { class: 'page-head' }, el('div', {}, el('h1', {}, 'New GPO'),
          el('p', {}, 'Start empty and add the settings you want, or start from one of these and change anything before saving. Nothing reaches a PC until you link it and save.'))),
        el('div', { class: 'card' }, el('div', { class: 'type-grid' }, ...meta.templates.map((t) => el('button', { type: 'button', class: 'type-card', onclick: () => newGpo({ templateId: t.id }) },
          el('span', { class: 'item-icon' }, icon(t.id === 'blank' ? 'plus' : 'lock')), el('span', {}, el('strong', {}, t.name), el('span', { class: 'small muted' }, t.description)))))));
      return;
    }
    if (arg !== 'new' && !detail) {
      crumb('Not found');
      fill(root, el('div', { class: 'card' }, el('div', { class: 'empty-state' }, icon('circle-alert'), el('strong', {}, 'This GPO doesn\'t exist any more'),
        el('span', {}, 'Someone may have deleted it.'), el('a', { class: 'btn', href: '#policies' }, 'Back to Group Policy'))));
      return;
    }

    // ----- What the editor holds -----
    let saved;
    let work;
    if (arg === 'new') {
      const d = gpoDraft;
      const template = meta.templates.find((t) => t.id === d.templateId);
      saved = gpoSnap(null);
      work = gpoSnap(d.copyOf ? { ...d.copyOf, name: copyName(d.copyOf.name), links: [] } : {
        name: template && template.id !== 'blank' ? template.name : '', settings: template?.settings ?? {},
      });
      if (d.linkHere) work.links = [{ kind: d.linkHere.kind, id: d.linkHere.id == null ? null : String(d.linkHere.id), enforced: false, enabled: true }];
    } else {
      saved = gpoSnap(detail);
      work = gpoSnap(detail);
    }
    const isNew = arg === 'new';
    const canEdit = isFullAdmin();
    const folders = gpoFolders(meta);
    const others = (state.policies ?? []).filter((x) => x.id !== detail?.id);
    const ed = gpo = {
      key: arg, isNew,
      changes: () => gpoDiff(saved, work),
      dirty: () => canEdit && gpoDiff(saved, work).length > 0,
      name: () => work.name.trim() || 'this new GPO',
    };
    crumb(isNew ? 'New GPO' : detail.name);
    document.title = `${isNew ? 'New GPO' : detail.name} | DeviceHaven`;

    // ----- Header, command bar and the unsaved-changes bar -----
    const title = el('h1', {});
    const sub = el('p', { class: 'gpo-sub' });
    const unsaved = el('div', { class: 'gpo-unsaved', role: 'status' });
    const cmd = (label, ic, onclick, opts = {}) => el('button', { type: 'button', class: `btn ghost${opts.danger ? ' danger' : ''}`, onclick, disabled: opts.disabled ? 'disabled' : null }, icon(ic), label);
    const reviewBtn = cmd('Review and save', 'check', () => gpoReview());
    const discardBtn = cmd('Discard changes', 'rotate-ccw', () => discard());
    const cmdbar = el('div', { class: 'gpo-cmdbar' },
      canEdit ? [reviewBtn, discardBtn, el('span', { class: 'gpo-cmd-sep' })] : null,
      !isNew && canEdit ? cmd('Apply now', 'refresh-cw', () => applyPolicyNow(detail)) : null,
      !isNew && canEdit ? cmd('Copy GPO', 'copy', () => newGpo({ copyOf: { ...detail } })) : null,
      !isNew ? cmd('History', 'history', () => showTab('history')) : null,
      !isNew && canEdit ? [el('span', { class: 'gpo-cmd-sep' }), cmd('Delete GPO', 'trash-2', () => removeGpo(), { danger: true })] : null);

    function drawHead() {
      const changes = ed.changes();
      fill(title, el('span', { class: 'gpo-icon' }, icon('scroll-text')), `Group Policy editor: ${work.name.trim() || 'New GPO'}`);
      const on = work.links.filter((l) => l.enabled);
      const configured = work.settings.size + work.custom.length;
      sub.textContent = [
        on.length ? `Linked to ${on.map((l) => gpPlaceName(tree, l)).join(', ')}` : 'Not linked: no PCs get it',
        `GPO status: ${gpoStatusNames.find(([v]) => v === work.status)?.[1]}`,
        plural(configured, 'setting') + ' configured',
      ].join(' · ');
      unsaved.hidden = !canEdit || (!changes.length && !isNew);
      fill(unsaved, icon('info'),
        el('span', {}, el('strong', {}, isNew ? 'Not saved yet.' : `${plural(changes.length, 'change')} not saved.`),
          ' Nothing reaches PCs until you review and save.'),
        el('span', { class: 'gpo-unsaved-actions' },
          el('button', { type: 'button', class: 'btn', onclick: () => discard() }, isNew ? 'Cancel' : 'Discard'),
          el('button', { type: 'button', class: 'btn primary', onclick: () => gpoReview() }, 'Review and save')));
      reviewBtn.disabled = !changes.length && !isNew;
      discardBtn.disabled = !changes.length;
    }

    async function discard() {
      if (isNew) {
        if (ed.changes().length && !await ask('Cancel this new GPO?', 'Nothing has been saved, so nothing is lost on any PC.', { ok: 'Cancel GPO', danger: true })) return;
        gpo = null;
        location.hash = 'policies';
        return;
      }
      const n = ed.changes().length;
      if (!n || !await ask(`Discard ${plural(n, 'change')}?`, 'The GPO goes back to how it was last saved. Nothing has reached any PC.', { ok: 'Discard', danger: true })) return;
      work = gpoSnap(detail);
      redraw();
    }

    async function removeGpo() {
      if (!await ask(`Delete ${detail.name}?`, 'Its links go too, and its settings come off every PC it reached, unless another GPO sets them. This can\'t be undone.', { ok: 'Delete GPO', danger: true })) return;
      await api(`policies/${detail.id}`, { method: 'DELETE' });
      toast(`Deleted ${detail.name}.`, 'ok');
      gpo = null;
      state.policies = null;
      location.hash = 'policies';
    }

    // ----- Tabs -----
    const tabs = [['settings', 'Settings'], ['scope', 'Scope'], ['details', 'Details'], ...(isNew ? [] : [['status', 'Device status'], ['history', 'History']])];
    const tabBar = el('div', { class: 'tabs page-tabs', role: 'tablist', 'aria-label': 'GPO' },
      ...tabs.map(([id, label]) => el('button', { type: 'button', role: 'tab', 'data-tab': id, 'aria-selected': 'false' }, label)));
    const panes = Object.fromEntries(tabs.map(([id]) => [id, el('div', { class: `gpo-pane gpo-${id}`, hidden: true })]));
    let tab = 'settings';
    function showTab(id) {
      tab = id;
      for (const b of tabBar.querySelectorAll('[data-tab]')) b.setAttribute('aria-selected', String(b.dataset.tab === id));
      for (const [k, p] of Object.entries(panes)) p.hidden = k !== id;
      if (id === 'settings') drawSettings();
      if (id === 'scope') drawScope();
      if (id === 'details') drawDetails();
      if (id === 'status') drawStatus();
      if (id === 'history') drawHistory();
    }
    tabBar.addEventListener('click', (e) => { const b = e.target.closest('[data-tab]'); if (b) showTab(b.dataset.tab); });
    function redraw() { drawHead(); showTab(tab); }
    const changed = () => drawHead();

    // ----- Settings: the tree, the description and the list -----
    const expanded = new Set(['c', 'c/pol', 'c/pol/at']);
    let folder = 'c/pol/at';
    let focusId = null;
    let configuredOnly = false;
    const treeNav = el('nav', { class: 'gpo-tree', 'aria-label': 'GPO settings tree' });
    const listHead = el('div', { class: 'gpo-list-head' });
    const about = el('div', { class: 'gpo-about' });
    const find = el('input', { type: 'search', placeholder: 'Search all settings in this GPO\'s tree', 'aria-label': 'Search all settings' });
    const onlyBtn = el('button', { type: 'button', class: 'btn small', 'aria-pressed': 'false' }, 'Configured only');
    const listBody = el('div', { class: 'gpo-list' });
    const listFoot = el('p', { class: 'muted small gpo-list-foot' });
    find.addEventListener('input', () => drawList());
    onlyBtn.addEventListener('click', () => { configuredOnly = !configuredOnly; onlyBtn.setAttribute('aria-pressed', String(configuredOnly)); drawList(); });

    const halfOf = (key) => (key.startsWith('u') ? 'u' : 'c');
    /** The settings under a folder of the tree, in catalog order. */
    function defsIn(key) {
      const h = folders[halfOf(key)];
      const parts = key.split('/');
      if (parts[1] === 'pref') return [];
      if (parts.length <= 3 || parts[3] === 'all') return h.defs;
      const area = parts[3];
      const cat = parts.slice(4).join('/');
      return h.defs.filter((d) => d.area === area && (!cat || d.category === cat));
    }
    const folderPath = (key) => {
      const parts = key.split('/');
      const names = [parts[0] === 'u' ? 'User Configuration' : 'Computer Configuration'];
      if (parts[1] === 'pol') names.push('Policies');
      if (parts[1] === 'pref') names.push('Preferences');
      if (parts[2] === 'at') names.push('Administrative Templates');
      if (parts[2] === 'win') names.push('Windows Settings');
      if (parts[3] === 'reg') names.push('Registry');
      else if (parts[3] === 'all') names.push('All Settings');
      else if (parts[3]) names.push(meta.areas.find((a) => a.id === parts[3])?.title ?? parts[3]);
      if (parts[4]) names.push(parts.slice(4).join('/'));
      return names;
    };
    const defPath = (d) => `${d.user ? 'User' : 'Computer'} Configuration › Policies › Administrative Templates › ${meta.areas.find((a) => a.id === d.area)?.title} › ${d.category}`;

    function drawTree() {
      const node = (key, label, ic, depth, kids, count = null) => {
        const open = expanded.has(key);
        const on = folder === key;
        const toggle = kids ? el('button', { type: 'button', class: 'gpo-twist', 'aria-label': `${open ? 'Collapse' : 'Expand'} ${label}`, 'aria-expanded': String(open),
          onclick: (e) => { e.stopPropagation(); if (open) expanded.delete(key); else expanded.add(key); drawTree(); } }, icon(open ? 'chevron-down' : 'chevron-right', 'sm'))
          : el('span', { class: 'gpo-twist' });
        const row = el('div', { class: `gpo-node d${Math.min(depth, 7)}${on ? ' on' : ''}`, role: 'treeitem', 'aria-selected': String(on), 'aria-expanded': kids ? String(open) : null },
          toggle,
          el('button', { type: 'button', class: 'gpo-node-name', onclick: () => { folder = key; if (kids) expanded.add(key); find.value = ''; drawTree(); drawList(); } },
            icon(ic, 'sm'), el('span', {}, label), count ? el('span', { class: 'count' }, String(count)) : null));
        return [row, ...(kids && open ? kids() : [])];
      };
      const configuredIn = (defs) => defs.filter((d) => work.settings.has(d.id)).length;
      const half = (h, label, ic) => node(h, label, ic, 0, () => {
        const f = folders[h];
        return [
          ...node(`${h}/pol`, 'Policies', 'folder', 1, () => node(`${h}/pol/at`, 'Administrative Templates', 'folder', 2, () => [
            ...f.areas.flatMap(({ a, inArea, cats }) => node(`${h}/pol/at/${a.id}`, a.title, 'folder', 3,
              cats.length > 1 ? () => cats.flatMap((c) => node(`${h}/pol/at/${a.id}/${c}`, c, 'folder', 4, null, configuredIn(inArea.filter((d) => d.category === c)))) : null,
              configuredIn(inArea))),
            ...node(`${h}/pol/at/all`, 'All Settings', 'folder', 3, null),
          ], configuredIn(f.defs))),
          ...node(`${h}/pref`, 'Preferences', 'folder', 1, () => node(`${h}/pref/win`, 'Windows Settings', 'folder', 2,
            () => node(`${h}/pref/win/reg`, 'Registry', 'folder', 3, null, work.custom.filter((c) => !!c.user === (h === 'u')).length))),
        ];
      });
      fill(treeNav, 
        el('div', { class: 'gpo-node gpo-root-node' }, el('span', { class: 'gpo-twist' }), el('span', { class: 'gpo-node-name static' }, icon('scroll-text', 'sm'), el('strong', {}, work.name.trim() || 'New GPO'))),
        ...half('c', 'Computer Configuration', 'monitor'),
        ...half('u', 'User Configuration', 'user'));
    }

    /** The settings shown in the list: the folder's, or everything that matches the search. */
    function shownDefs() {
      const term = find.value.trim().toLowerCase();
      let defs = term ? meta.settings.filter((d) => {
        const words = term.split(/\s+/);
        const text = `${d.title} ${d.help} ${d.category} ${d.id} ${meta.areas.find((a) => a.id === d.area)?.title} ${work.comments.get(d.id) ?? ''}`.toLowerCase();
        return words.every((w) => text.includes(w));
      }) : defsIn(folder);
      if (configuredOnly) defs = defs.filter((d) => work.settings.has(d.id));
      return defs;
    }

    function valueText(def, v) {
      if (v == null || v === '~disabled') return '';
      if (def.kind === 'choice' && def.options.length === 1) return '';
      return policyValueText(def, v);
    }

    function drawList() {
      const term = find.value.trim();
      const isReg = !term && folder.split('/')[3] === 'reg';
      const names = folderPath(folder);
      fill(listHead, el('div', { class: 'gpo-list-title' }, icon('folder', 'sm'),
        el('strong', {}, term ? `Search: ${term}` : names[names.length - 1]),
        el('span', { class: 'muted small' }, term ? 'Every folder' : names.join(' › '))));
      if (isReg) { drawRegistry(); return; }
      const defs = shownDefs();
      const many = term || new Set(defs.map((d) => `${d.area}|${d.category}`)).size > 1;
      if (focusId && !defs.some((d) => d.id === focusId)) focusId = null;
      const rows = defs.map((d) => {
        const v = work.settings.get(d.id);
        const st = gpoState(v);
        const dirty = saved.settings.get(d.id) !== v || ((saved.comments.get(d.id) ?? '') !== (work.comments.get(d.id) ?? '') && v != null);
        const row = el('tr', { class: `gpo-row${focusId === d.id ? ' focus' : ''}`, tabindex: '0', 'data-id': d.id, 'aria-selected': String(focusId === d.id) },
          el('td', {}, el('span', { class: 'gpo-set-name' }, icon('file', 'sm'), el('span', {}, d.title, dirty ? el('span', { class: 'gpo-dot', title: 'Changed, not saved yet' }, el('span', { class: 'sr-only' }, ' (changed, not saved)')) : null)),
            many ? el('span', { class: 'sub-line' }, `${meta.areas.find((a) => a.id === d.area)?.title} › ${d.category}${term ? ` · ${d.user ? 'User' : 'Computer'}` : ''}`) : null),
          el('td', { class: `gpo-state ${st}` }, gpoStateText[st]),
          el('td', {}, valueText(d, v)),
          el('td', { class: 'small' }, v != null ? work.comments.get(d.id) ?? '' : ''));
        row.addEventListener('click', () => { focusId = d.id; markFocus(); drawAbout(); });
        row.addEventListener('dblclick', () => openSetting(d.id));
        row.addEventListener('keydown', (e) => {
          if (e.key === 'Enter') { e.preventDefault(); openSetting(d.id); }
          if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
            e.preventDefault();
            const next = e.key === 'ArrowDown' ? row.nextElementSibling : row.previousElementSibling;
            if (next) { next.focus(); next.click(); }
          }
        });
        return row;
      });
      fill(listBody, 
        el('div', { class: 'gpo-list-tools' }, find, onlyBtn),
        rows.length ? el('div', { class: 'table-wrap' }, el('table', { class: 'dense gpo-table' },
          el('thead', {}, el('tr', {}, ...['Setting', 'State', 'Value', 'Comment'].map((t) => el('th', {}, t)))), el('tbody', {}, ...rows)))
          : el('div', { class: 'empty-state' }, icon('sliders'), el('strong', {}, configuredOnly ? 'Nothing configured here' : 'No settings match'),
            el('span', {}, configuredOnly ? 'Show all to see every setting you can configure.' : 'Try fewer words, or add it as a registry value under Preferences.')));
      fill(listFoot, canEdit ? 'Double-click a setting, or press Enter, to change it. ' : 'You can see this GPO but not change it. ',
        el('span', { class: 'gpo-dot' }), ' = changed and not saved yet.');
      drawAbout();
    }
    const markFocus = () => { for (const r of listBody.querySelectorAll('.gpo-row')) { const on = r.dataset.id === focusId; r.classList.toggle('focus', on); r.setAttribute('aria-selected', String(on)); } };

    /** What a setting's states do, in words. */
    function stateHelp(def) {
      const unmanaged = el('p', {}, el('strong', {}, 'Not configured: '), 'DeviceHaven leaves it alone, and Windows or the person using the PC decides.');
      if (def.kind === 'choice' && def.options.length === 1) {
        return [el('p', {}, el('strong', {}, 'Enabled: '), def.options[0].label, '.'),
          def.canDisable ? el('p', {}, el('strong', {}, 'Disabled: '), 'the opposite is enforced, and people can\'t change it either.') : null, unmanaged];
      }
      const pick = def.kind === 'choice' ? `pick ${def.options.map((o) => o.label).join(', ').replace(/, ([^,]*)$/, ' or $1')}` : def.kind === 'number' ? `set ${def.min} to ${def.max} ${def.unit ?? ''}`.trim() : def.kind === 'hours' ? 'pick the hours' : 'type the value';
      return [el('p', {}, el('strong', {}, 'Enabled: '), `${pick}. People can't change it.`), unmanaged];
    }

    function drawAbout() {
      const def = focusId && policyDef(focusId);
      if (!def) {
        const isReg = folder.split('/')[3] === 'reg' && !find.value.trim();
        fill(about, el('p', { class: 'muted small' }, isReg
          ? 'Registry values are your own policy values, for anything the catalog doesn\'t have.'
          : 'Pick a setting to see what it does. Double-click it to change it.'));
        return;
      }
      fill(about, 
        el('h3', {}, def.title),
        canEdit ? el('button', { type: 'button', class: 'link-btn', onclick: () => openSetting(def.id) }, 'Edit policy setting') : null,
        el('h5', {}, 'Requirements'), el('p', {}, def.appliesTo),
        el('h5', {}, 'Description'), def.help ? el('p', {}, def.help) : null, def.note ? el('p', { class: 'muted' }, def.note) : null,
        ...stateHelp(def),
        def.conflictsWithUpdateControl ? el('p', { class: 'muted small' }, 'Skipped on PCs where DeviceHaven installs Windows updates itself.') : null,
        el('h5', {}, 'Where it is'), el('p', { class: 'small muted' }, defPath(def)));
    }

    // Preferences › Windows Settings › Registry: your own values, in this half.
    function drawRegistry() {
      const user = halfOf(folder) === 'u';
      const mine = work.custom.filter((c) => !!c.user === user);
      const isPolicyKey = (k) => /^software\\(policies|microsoft\\windows\\currentversion\\policies)\\/i.test(k);
      const card = (c) => {
        const field = (label, input, cls = '') => el('label', { class: cls }, label, input);
        const bind = (input, key, fix = (v) => v) => { input.addEventListener('input', () => { c[key] = fix(input.value); check(); changed(); }); return input; };
        const ro = canEdit ? null : 'readonly';
        const t = bind(el('input', { maxlength: 100, value: c.title ?? '', placeholder: 'e.g. Contoso app: no auto-update', required: true, readonly: ro }), 'title');
        const key = bind(el('input', { value: c.key ?? '', placeholder: 'SOFTWARE\\Policies\\Contoso\\App', class: 'mono', required: true, spellcheck: 'false', readonly: ro }), 'key',
          (v) => v.trim().replace(/^(HKLM|HKCU|HKEY_LOCAL_MACHINE|HKEY_CURRENT_USER)\\/i, ''));
        const valueName = bind(el('input', { maxlength: 128, value: c.name ?? '', placeholder: 'DisableUpdates', class: 'mono', required: true, spellcheck: 'false', readonly: ro }), 'name');
        const type = el('select', { disabled: canEdit ? null : 'disabled' }, el('option', { value: 'DWORD' }, 'REG_DWORD (number)'), el('option', { value: 'SZ' }, 'REG_SZ (text)'));
        type.value = c.type === 'SZ' ? 'SZ' : 'DWORD';
        type.addEventListener('change', () => { c.type = type.value; check(); changed(); });
        const data = bind(el('input', { maxlength: 1024, value: c.data ?? '', placeholder: '1', class: 'mono', spellcheck: 'false', readonly: ro }), 'data');
        const result = el('div', { class: 'pol-cfg-writes' });
        const node = el('div', { class: 'pol-cfg custom' },
          el('div', { class: 'pol-custom-grid' },
            field('Name', t, 'span2'), field('Type', type),
            field('Key', key, 'span2'), field('Value name', valueName),
            field('Data', data, 'span2'),
            canEdit ? el('button', { type: 'button', class: 'btn icon ghost small', 'aria-label': 'Remove this value', title: 'Remove',
              onclick: () => { work.custom.splice(work.custom.indexOf(c), 1); drawRegistry(); drawTree(); changed(); } }, icon('x')) : null),
          result);
        function check() {
          const problems = [];
          if (c.key && !isPolicyKey(c.key)) problems.push('The key must be under SOFTWARE\\Policies or SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Policies, where Windows keeps policies.');
          if (c.type === 'DWORD' && c.data !== '' && !/^\d+$/.test(c.data ?? '')) problems.push('A DWORD is a whole number from 0, e.g. 1.');
          if (c.type === 'DWORD' && Number(c.data) > 4294967295) problems.push('A DWORD is at most 4294967295.');
          node.classList.toggle('invalid', problems.length > 0);
          fill(result, el('span', { class: 'pol-cfg-what' }, 'Writes'), problems.length ? el('span', { class: 'bad-text small' }, problems.join(' '))
            : regLine({ path: `${c.user ? 'HKCU' : 'HKLM'}\\${c.key || '…'}`, name: c.name || '…', type: c.type === 'SZ' ? 'REG_SZ' : 'REG_DWORD', data: c.data ?? '' }));
        }
        check();
        return node;
      };
      const regText = el('textarea', { class: 'mono', rows: 6, placeholder: `Windows Registry Editor Version 5.00\n\n[${user ? 'HKEY_CURRENT_USER' : 'HKEY_LOCAL_MACHINE'}\\SOFTWARE\\Policies\\Contoso\\App]\n"DisableUpdates"=dword:00000001`, 'aria-label': 'A .reg file\'s text' });
      const importReg = () => {
        let hiveUser = null;
        let keyPath = null;
        const left = [];
        let added = 0;
        for (const raw of regText.value.split(/\r?\n/)) {
          const line = raw.trim();
          const head = /^\[(-?)(HKEY_LOCAL_MACHINE|HKEY_CURRENT_USER|HKLM|HKCU)\\(.+)\]$/i.exec(line);
          if (head) { hiveUser = /CURRENT_USER|HKCU/i.test(head[2]); keyPath = head[1] ? null : head[3]; continue; }
          const v = /^"((?:[^"\\]|\\.)*)"=(dword:([0-9a-f]{1,8})|"((?:[^"\\]|\\.)*)")$/i.exec(line);
          if (!v || !keyPath) { if (line && !line.startsWith(';') && !/^Windows Registry Editor/i.test(line) && !line.startsWith('[')) left.push(line); continue; }
          if (!isPolicyKey(keyPath)) { left.push(`${keyPath}\\${v[1]}`); continue; }
          const unescape = (s) => s.replace(/\\(.)/g, '$1');
          work.custom.push({ title: `${keyPath.split('\\').pop()}: ${unescape(v[1])}`.slice(0, 100), user: hiveUser, key: keyPath, name: unescape(v[1]),
            type: v[3] ? 'DWORD' : 'SZ', data: v[3] ? String(parseInt(v[3], 16)) : unescape(v[4]) });
          added++;
        }
        drawRegistry();
        drawTree();
        changed();
        toast(`Added ${plural(added, 'value')}.${left.length ? ` Left out ${left.length}: ${left.slice(0, 3).join('; ')}${left.length > 3 ? '…' : ''}` : ''}`, left.length ? 'warn' : 'ok');
      };
      fill(listBody, 
        el('p', { class: 'muted small' }, `Your own policy values under ${user ? 'HKEY_CURRENT_USER (each person who signs in)' : 'HKEY_LOCAL_MACHINE (the computer)'}, for anything the catalog doesn't have: an app's own policy values, or Windows policies from its ADMX files. Only under the policy keys. If a catalog setting writes the same value, the catalog setting wins.`),
        canEdit ? el('div', { class: 'pol-cfg-tools' },
          el('button', { type: 'button', class: 'btn', onclick: () => { work.custom.push({ title: '', user, key: '', name: '', type: 'DWORD', data: '1' }); drawRegistry(); drawTree(); changed(); listBody.querySelector('.pol-cfg.custom:last-of-type input')?.focus(); } }, icon('plus'), 'Add a value'),
          el('details', { class: 'pol-more' }, el('summary', {}, 'Paste from a .reg file'),
            el('p', { class: 'muted small' }, 'Values under the policy keys are added; anything else is listed as left out. Only DWORD and string values.'),
            regText, el('div', { class: 'row-actions' }, el('button', { type: 'button', class: 'btn small', onclick: importReg }, 'Add these values')))) : null,
        el('div', { class: 'pol-custom' }, ...(mine.length ? mine.map(card)
          : [el('div', { class: 'empty-state' }, icon('file'), el('strong', {}, 'No registry values here'), el('span', {}, 'Add one, or paste a .reg file.'))])));
      fill(listFoot, el('span', { class: 'gpo-dot' }), ' Changes here count as unsaved until you review and save.');
      focusId = null;
      drawAbout();
    }

    function drawSettings() {
      if (!panes.settings.firstChild) {
        panes.settings.append(el('div', { class: 'gpo-editor' },
          el('div', { class: 'gpo-tree-wrap' }, treeNav),
          el('div', { class: 'gpo-main' }, listHead, el('div', { class: 'gpo-main-body' }, about, el('div', { class: 'gpo-list-wrap' }, listBody, listFoot)))));
      }
      drawTree();
      drawList();
    }

    // ----- The setting window -----
    function openSetting(id) {
      const ids = shownDefs().map((d) => d.id);
      let at = Math.max(0, ids.indexOf(id));
      const dlg = el('dialog', { class: 'gpo-setting', 'aria-labelledby': 'gpo-setting-title' });
      document.body.append(dlg);
      let def;
      let stateNow;
      let input;
      const radios = {};
      const radioBox = el('div', { class: 'gpo-radios', role: 'radiogroup', 'aria-label': 'State' });
      const comment = el('textarea', { rows: 3, maxlength: 1000, placeholder: 'Why it\'s set this way, a ticket number, who asked for it', readonly: canEdit ? null : 'readonly' });
      const supported = el('span', {});
      const options = el('fieldset', { class: 'gpo-options-body' });
      const help = el('div', { class: 'gpo-help-body' });
      const writes = el('div', { class: 'gpo-writes' });
      const problem = el('p', { class: 'bad-text small', hidden: true });
      const head = el('h2', { id: 'gpo-setting-title' });
      const prev = el('button', { type: 'button', class: 'btn' }, icon('arrow-up', 'sm'), 'Previous setting');
      const next = el('button', { type: 'button', class: 'btn' }, icon('arrow-down', 'sm'), 'Next setting');
      const ok = el('button', { type: 'button', class: 'btn primary', disabled: canEdit ? null : 'disabled' }, 'OK');
      const apply = el('button', { type: 'button', class: 'btn', disabled: canEdit ? null : 'disabled' }, 'Apply');
      const cancel = el('button', { type: 'button', class: 'btn' }, canEdit ? 'Cancel' : 'Close');
      const close = () => { dlg.close(); };
      dlg.addEventListener('close', () => { dlg.remove(); listBody.querySelector(`.gpo-row[data-id="${CSS.escape(def?.id ?? '')}"]`)?.focus(); });

      const chosen = () => (stateNow === 'none' ? null : stateNow === 'disabled' ? '~disabled' : input.get());
      let timer;
      const drawWrites = () => {
        options.disabled = stateNow !== 'enabled' || !canEdit;
        clearTimeout(timer);
        problem.hidden = true;
        const v = chosen();
        if (v == null) {
          fill(writes, el('p', { class: 'muted small' }, 'Not configured: DeviceHaven takes this setting\'s values off the PCs again (if this GPO set them), and Windows does its own thing.'));
          return;
        }
        timer = setTimeout(async () => {
          const r = await policyWrites(def.id, v);
          if (r.problem) { problem.textContent = r.problem; problem.hidden = false; fill(writes, ); return; }
          fill(writes, ...(r.values.length ? r.values.map(regLine) : [el('p', { class: 'muted small' }, 'Nothing: with this value Windows does its own thing.')]));
        }, 150);
      };
      function load() {
        def = policyDef(ids[at] ?? id);
        const v = work.settings.get(def.id);
        stateNow = gpoState(v);
        fill(head, icon('file'), def.title);
        const states = [['none', 'Not configured'], ['enabled', 'Enabled'], ...(def.canDisable ? [['disabled', 'Disabled']] : [])];
        fill(radioBox, ...states.map(([k, label]) => {
          const r = el('input', { type: 'radio', name: 'gpo-state', value: k, disabled: canEdit ? null : 'disabled' });
          r.checked = stateNow === k;
          r.addEventListener('change', () => { stateNow = k; drawWrites(); });
          radios[k] = r;
          return el('label', { class: 'check' }, r, label);
        }));
        if (!def.canDisable && def.kind === 'choice' && def.options.length === 1) radioBox.append(el('p', { class: 'muted small' }, 'This setting has no Disabled state.'));
        comment.value = work.comments.get(def.id) ?? '';
        supported.textContent = def.appliesTo;
        input = settingInput(def, stateNow === 'enabled' ? v : null);
        const single = def.kind === 'choice' && def.options.length === 1;
        fill(options, single
          ? el('p', { class: 'muted small' }, `Enabled: ${def.options[0].label}. Nothing else to choose.`)
          : el('label', {}, def.kind === 'choice' ? 'Choose' : def.kind === 'number' ? `Value${def.unit ? ` (${def.unit})` : ''}` : def.kind === 'hours' ? 'Hours' : 'Value', input.node),
        single ? null : el('p', { class: 'muted small' }, 'Only used when the setting is Enabled.'),
        def.textHelp ? el('p', { class: 'muted small' }, def.textHelp) : null);
        options.addEventListener('input', drawWrites);
        options.addEventListener('change', drawWrites);
        fill(help, def.help ? el('p', {}, def.help) : null, def.note ? el('p', { class: 'muted' }, def.note) : null, ...stateHelp(def),
          def.conflictsWithUpdateControl ? el('p', { class: 'muted small' }, 'Skipped on PCs where DeviceHaven installs Windows updates itself (Windows Update control).') : null);
        prev.disabled = at <= 0;
        next.disabled = at >= ids.length - 1;
        drawWrites();
        focusId = def.id;
      }
      /** Puts the window's choice into the editor (not on any PC). False when the value isn't allowed. */
      async function commit() {
        if (!canEdit) return true;
        const v = chosen();
        if (v != null) {
          const r = await policyWrites(def.id, v);
          if (r.problem) { problem.textContent = r.problem; problem.hidden = false; return false; }
        }
        if (v == null) work.settings.delete(def.id); else work.settings.set(def.id, v);
        if (comment.value.trim()) work.comments.set(def.id, comment.value.trim()); else work.comments.delete(def.id);
        drawTree();
        drawList();
        changed();
        return true;
      }
      ok.addEventListener('click', async () => { if (await commit()) close(); });
      apply.addEventListener('click', () => commit());
      cancel.addEventListener('click', close);
      prev.addEventListener('click', async () => { if (await commit()) { at--; load(); } });
      next.addEventListener('click', async () => { if (await commit()) { at++; load(); } });

      dlg.append(
        el('div', { class: 'gpo-setting-head' }, head, el('div', { class: 'gpo-setting-nav' }, prev, next,
          el('button', { type: 'button', class: 'btn icon ghost', 'aria-label': 'Close', onclick: close }, icon('x')))),
        el('div', { class: 'gpo-setting-body' },
          el('div', { class: 'gpo-setting-top' }, radioBox,
            el('div', { class: 'gpo-setting-meta' }, el('label', {}, 'Comment', comment),
              el('div', { class: 'gpo-supported' }, el('strong', {}, 'Supported on'), supported))),
          el('div', { class: 'gpo-setting-cols' },
            el('section', { class: 'gpo-box' }, el('h4', {}, 'Options'), options),
            el('section', { class: 'gpo-box' }, el('h4', {}, 'Help'), help)),
          problem,
          el('details', { class: 'gpo-box gpo-fold' }, el('summary', {}, 'What this changes on the PC'), writes)),
        el('div', { class: 'gpo-setting-foot' }, el('span', { class: 'muted small' }, 'Changes stay in the editor until you choose Review and save.'),
          el('span', { class: 'row-actions' }, ok, cancel, apply)));
      load();
      markFocus();
      drawAbout();
      dlg.showModal();
      (radioBox.querySelector('input:checked') ?? radioBox.querySelector('input'))?.focus();
    }

    // ----- Scope: links, Applies to and Excluded -----
    const reach = el('p', { class: 'gpo-reach' });
    let reachTimer;
    function drawReach() {
      clearTimeout(reachTimer);
      reachTimer = setTimeout(async () => {
        const r = await api(isNew ? 'policies/preview' : `policies/${detail.id}/preview`, { method: 'POST', body: JSON.stringify(gpoBody({ ...work, name: work.name.trim() || 'New GPO' })) }).catch(() => null);
        if (!r || r.problem) { fill(reach, r?.problem ? el('span', { class: 'bad-text' }, r.problem) : ''); return; }
        fill(reach, icon('monitor', 'sm'), el('strong', {}, `Reaches ${plural(r.reach.pcs, 'PC')}`),
          r.reach.pcs ? ` (${r.reach.connected} online now)` : '', !isNew && r.reach.before !== r.reach.pcs ? el('span', { class: 'muted' }, ` · ${r.reach.before} before these changes`) : '');
      }, 250);
    }
    function drawScope() {
      const pane = panes.scope;
      const dis = canEdit ? null : 'disabled';
      const pcs = state.devices.filter((d) => !d.revoked).sort((a, b) => a.hostname.localeCompare(b.hostname));
      const kinds = [['group', 'Groups', gpOrdered(tree).map((g) => [String(g.id), g.name])], ['smart', 'Smart groups', tree.smart.map((g) => [String(g.id), g.name])],
        ['device', 'PCs', pcs.map((d) => [String(d.id), d.hostname])]];
      const linkRows = work.links.map((l, i) => {
        const enforced = el('input', { type: 'checkbox', disabled: dis, 'aria-label': `Enforced: ${gpPlaceName(tree, l)}` });
        enforced.checked = l.enforced;
        enforced.addEventListener('change', () => { l.enforced = enforced.checked; changed(); drawReach(); });
        const enabled = el('input', { type: 'checkbox', disabled: dis, 'aria-label': `Link enabled: ${gpPlaceName(tree, l)}` });
        enabled.checked = l.enabled;
        enabled.addEventListener('change', () => { l.enabled = enabled.checked; changed(); drawReach(); });
        return el('tr', {},
          el('td', {}, el('span', { class: 'gp-link-place' }, icon(l.kind === 'root' ? 'globe' : l.kind === 'smart' ? 'filter' : 'folder', 'sm'), gpPlaceName(tree, l))),
          el('td', {}, el('label', { class: 'check' }, enforced, 'Enforced')),
          el('td', {}, el('label', { class: 'check' }, enabled, 'Link enabled')),
          el('td', { class: 'actions-cell' }, canEdit ? el('button', { type: 'button', class: 'btn icon ghost small', 'aria-label': `Remove the link to ${gpPlaceName(tree, l)}`,
            onclick: () => { work.links.splice(i, 1); changed(); drawScope(); } }, icon('x', 'sm')) : null));
      });
      const taken = new Set(work.links.map((l) => `${l.kind}:${l.id ?? ''}`));
      const linkPick = el('select', { 'aria-label': 'Where to link this GPO', disabled: dis }, el('option', { value: '' }, 'Add a link…'),
        ...gpPlaces(tree).filter((x) => !taken.has(`${x.kind}:${x.id ?? ''}`)).map((x) => el('option', { value: `${x.kind}:${x.id ?? ''}` }, `${'\u00a0\u00a0'.repeat(x.depth)}${x.label}`)));
      linkPick.addEventListener('change', () => {
        if (!linkPick.value) return;
        const [kind, id] = linkPick.value.split(/:(.*)/s);
        work.links.push({ kind, id: id || null, enforced: false, enabled: true });
        changed();
        drawScope();
      });
      const side = (exclude) => {
        const has = (kind, id) => work.targets.some((t) => t.kind === kind && t.id === id && t.exclude === exclude);
        const other = (kind, id) => work.targets.some((t) => t.kind === kind && t.id === id && t.exclude !== exclude);
        const findBox = el('input', { type: 'search', placeholder: 'Find', 'aria-label': `Find a group or PC to ${exclude ? 'exclude' : 'apply to'}` });
        const col = el('div', { class: `pol-target-col ${exclude ? 'exclude' : 'include'}` }, findBox,
          ...kinds.filter(([, , items]) => items.length).map(([kind, label, items]) => el('div', { class: 'pol-target-kind' }, el('h5', {}, label),
            el('div', { class: 'check-list scroll' }, ...items.map(([id, text]) => {
              const b = el('input', { type: 'checkbox', disabled: dis || (other(kind, id) ? 'disabled' : null) });
              b.checked = has(kind, id);
              b.addEventListener('change', () => {
                work.targets = work.targets.filter((t) => !(t.kind === kind && t.id === id && t.exclude === exclude));
                if (b.checked) work.targets.push({ kind, id, exclude });
                changed();
                drawScope();
              });
              const row = el('label', { class: 'check' }, b, text);
              row.dataset.find = text.toLowerCase();
              return row;
            })))));
        findBox.addEventListener('input', () => { const t = findBox.value.trim().toLowerCase(); for (const r of col.querySelectorAll('label.check[data-find]')) r.hidden = !!t && !r.dataset.find.includes(t); });
        return col;
      };
      const every = el('input', { type: 'checkbox', disabled: dis });
      every.checked = !work.targets.some((t) => !t.exclude);
      every.addEventListener('change', () => {
        if (every.checked) { work.targets = work.targets.filter((t) => t.exclude); changed(); drawScope(); }
        else toast('Tick the groups or PCs it applies to.', 'info');
      });
      const includeCol = side(false);
      fill(pane, 
        el('div', { class: 'card' },
          el('div', { class: 'card-head' }, el('div', {}, el('h2', {}, 'Links'),
            el('p', { class: 'muted small' }, 'Where this GPO is linked. As in Active Directory, a link to a group reaches the PCs in it and in the groups inside it. Enforced: wins over every other GPO on those PCs, and still applies where a group blocks inheritance. Link enabled: off keeps the link but stops it applying.'))),
          reach,
          linkRows.length ? el('div', { class: 'table-wrap' }, el('table', { class: 'dense' },
            el('thead', {}, el('tr', {}, ...['Location', 'Enforced', 'Link enabled', ''].map((t) => el('th', {}, t)))), el('tbody', {}, ...linkRows)))
            : el('p', { class: 'warn-text small gpo-pad' }, 'Not linked anywhere yet: no PCs get it until you link it.'),
          canEdit ? el('div', { class: 'gp-tools' }, linkPick) : null,
          el('p', { class: 'muted small gpo-pad' }, 'The order of GPOs linked at the same place is set on Links by group.')),
        el('div', { class: 'card' },
          el('div', { class: 'pol-targets gpo-pad' },
            el('div', {}, el('h4', {}, icon('circle-check', 'sm'), 'Applies to'), el('p', { class: 'muted small' }, 'Security filtering: only these PCs, among those where it\'s linked. A group includes the groups inside it.'),
              el('label', { class: 'check every' }, every, el('span', {}, 'Every PC where it\'s linked', el('small', {}, 'The usual choice. Untick by choosing groups or PCs below.'))), includeCol),
            el('div', {}, el('h4', {}, icon('ban', 'sm'), 'Excluded'), el('p', { class: 'muted small' }, 'Never get it, even where it\'s linked: a kiosk, a test PC, the server room. Excluded always wins.'), side(true)))));
      drawReach();
    }

    // ----- Details -----
    function drawDetails() {
      const dis = canEdit ? null : 'readonly';
      const name = el('input', { required: true, maxlength: 64, value: work.name, placeholder: 'e.g. Finance laptops baseline', readonly: dis });
      const description = el('textarea', { maxlength: 500, rows: 3, placeholder: 'Optional: what it\'s for and who asked for it', readonly: dis });
      description.value = work.description ?? '';
      const status = el('select', { disabled: canEdit ? null : 'disabled' }, ...gpoStatusNames.map(([v, t]) => el('option', { value: v }, t)));
      status.value = work.status;
      name.addEventListener('input', () => { work.name = name.value; changed(); });
      description.addEventListener('input', () => { work.description = description.value; changed(); });
      status.addEventListener('change', () => { work.status = status.value; changed(); });
      fill(panes.details, el('div', { class: 'card gpo-details' },
        el('label', {}, 'Name', name), el('label', {}, 'Description', description),
        el('label', {}, 'GPO status', status, el('small', {}, 'As in Active Directory: switch off the computer half (HKLM settings) or the user half (HKCU settings), or the whole GPO, without unlinking it.')),
        !isNew ? el('dl', { class: 'gpo-facts' }, el('dt', {}, 'Changed'), el('dd', {}, `${ago(detail.updatedAt)} by ${detail.updatedBy}`)) : null,
        el('div', { class: 'pol-how' }, el('h5', {}, 'How GPOs work'), el('ul', {},
          el('li', {}, 'A GPO reaches the PCs where it\'s linked: Every PC, a group (and the groups inside it) or a smart group. Applies to and Excluded narrow that down.'),
          el('li', {}, 'When two set the same thing differently, the one linked nearer the PC wins: its own group, then the groups above, then smart groups, then Every PC. Enforced links win over all of them.'),
          el('li', {}, 'Settings are written as local Group Policy, the same place a domain\'s Group Policy writes them. If something changes one on the PC, DeviceHaven puts it back and tells you.'),
          el('li', {}, 'Setting something back to Not configured, or deleting the GPO, takes its values off the PCs again.')))));
      if (isNew && !work.name.trim()) setTimeout(() => name.focus(), 30);
    }

    // ----- Device status -----
    function drawStatus() {
      const rows = detail.devices.map((d) => el('tr', {},
        el('td', {}, el('a', { href: `#device/${d.id}` }, d.hostname), el('span', { class: 'sub-line' }, d.group)),
        el('td', {}, el('span', { class: `pill ${policyStateClass[d.status] ?? ''}` }, d.statusText),
          el('span', { class: 'sub-line' }, `Through ${d.through}`), el('span', { class: 'sub-line' }, `${d.rank} of ${d.of} on this PC`)),
        el('td', { class: 'wrap-cell small' },
          d.settings.length ? el('details', { class: 'pol-pc-settings' }, el('summary', {}, plural(d.settings.length, 'setting')),
            el('ul', {}, ...d.settings.map((s) => el('li', {}, el('span', { class: `pill ${policyStateClass[s.state] ?? ''}` }, policyStateText[s.state] ?? s.state), ' ', s.title,
              s.detail ? el('span', { class: 'sub-line' }, s.detail) : null)))) : null,
          ...d.failed.map((f) => el('div', {}, f)), ...d.elsewhere.map((x) => el('div', { class: 'muted' }, x))),
        el('td', { class: 'nowrap' }, ago(d.lastSeen))));
      fill(panes.status, el('div', { class: 'card' },
        el('div', { class: 'card-head' }, el('div', {}, el('h2', {}, 'Status on each PC'),
          el('p', { class: 'muted small' }, 'The PCs this GPO reaches as saved, how its settings stand there, and where it comes in their order.'))),
        detail.conflicts.length ? el('div', { class: 'findings gpo-pad' }, ...detail.conflicts.map((c) => el('div', { class: 'finding warn' }, icon('triangle-alert', 'sm'),
          el('span', {}, `${c.title}: ${c.policies.map((x) => `${x.name} sets ${policyValueText(policyDef(c.settingId), x.value)}`).join(', ')} on ${plural(c.pcs, 'PC')}. ${c.policies.find((x) => x.id === c.winnerId)?.name} wins.`)))) : null,
        rows.length ? simpleTable(['PC', 'Status', 'Settings', 'Last seen'], rows)
          : el('div', { class: 'empty-state' }, icon('monitor'), el('strong', {}, 'No PCs yet'), el('span', {}, 'Link this GPO on Scope, or on Links by group.'))));
    }

    // ----- History: every version, with its reason; an old one can be put back -----
    async function drawHistory() {
      const versions = await api(`policies/${detail.id}/versions`).catch(() => []);
      if (tab !== 'history') return;
      fill(panes.history, el('div', { class: 'card' },
        el('div', { class: 'card-head' }, el('div', {}, el('h2', {}, 'History'),
          el('p', { class: 'muted small' }, 'Every saved version of this GPO: who, when, why and what changed. Restoring an old version saves it again as a new version, so nothing is lost.'))),
        versions.length ? el('ol', { class: 'gpo-versions' }, ...versions.map((v, i) => el('li', {},
          el('div', { class: 'gpo-version-head' },
            el('strong', {}, `Version ${v.version}`), i === 0 ? el('span', { class: 'pill ok' }, 'Current') : null,
            el('span', { class: 'muted small' }, `${ago(v.at)} · ${new Date(v.at).toLocaleString()} · ${v.actor}`),
            i > 0 && canEdit ? el('button', { type: 'button', class: 'btn small', onclick: () => restore(v) }, icon('rotate-ccw', 'sm'), 'Restore this version') : null),
          v.reason ? el('p', { class: 'gpo-reason' }, el('span', { class: 'muted' }, 'Reason: '), v.reason) : null,
          v.changes.length ? el('ul', { class: 'gpo-version-changes' }, ...v.changes.map((c) => el('li', {}, c))) : null)))
          : el('div', { class: 'empty-state' }, icon('history'), el('strong', {}, 'No versions yet'), el('span', {}, 'Each save adds one.'))));
    }
    function restore(v) {
      if (ed.dirty()) { toast('Save or discard your changes first.', 'warn'); return; }
      const reason = el('textarea', { rows: 3, maxlength: 500, placeholder: 'e.g. Ticket 4821: the new value broke the kiosk' });
      const when = whenChoice();
      const form = el('form', { class: 'stack' },
        el('p', {}, `Puts back version ${v.version}: its settings, comments, links, Applies to, Excluded and GPO status, saved as a new version.`),
        when.node, el('label', {}, 'Reason (kept in History)', reason),
        el('div', { class: 'row-actions' }, el('button', { type: 'submit', class: 'btn primary' }, 'Restore'), el('button', { type: 'button', class: 'btn ghost', onclick: () => closeDrawer() }, 'Cancel')));
      form.addEventListener('submit', async (e) => {
        e.preventDefault();
        const r = await api(`policies/${detail.id}/versions/${v.version}/restore`, { method: 'POST', body: JSON.stringify({ reason: reason.value, apply: when.get() }) }).catch(() => null);
        if (!r) return;
        closeDrawer();
        toast(`Restored version ${v.version} of ${detail.name}.`, 'ok');
        gpoNextTab = 'history';
        state.policies = null;
        show(`gpo/${detail.id}`);
      });
      openDrawer(form, `Restore version ${v.version}`);
    }

    // ----- Review and save -----
    async function gpoReview() {
      if (!canEdit) return;
      if (!work.name.trim()) { showTab('details'); toast('Give the GPO a name first.', 'error'); return; }
      const badReg = work.custom.find((c) => !c.title?.trim() || !c.key || !c.name);
      if (badReg) {
        folder = `${badReg.user ? 'u' : 'c'}/pref/win/reg`;
        showTab('settings');
        toast('Give each registry value a name, a key and a value name.', 'error');
        return;
      }
      const body = gpoBody(work);
      const r = await api(isNew ? 'policies/preview' : `policies/${detail.id}/preview`, { method: 'POST', body: JSON.stringify(body) }).catch(() => null);
      if (!r) return;
      if (r.problem) { toast(r.problem, 'error'); return; }
      const when = whenChoice(r.reach);
      const reason = el('textarea', { rows: 3, maxlength: 500, placeholder: 'e.g. Ticket 4821: laptops losing work when the battery runs out' });
      const save = el('button', { type: 'button', class: 'btn primary' }, isNew ? 'Create GPO' : 'Save');
      const changeTable = (rows) => simpleTable(['Change', 'Now', 'After saving'], rows.map((c) => el('tr', {},
        el('td', {}, c.label),
        el('td', {}, c.before ? el('s', { class: 'gpo-was' }, c.before) : el('span', { class: 'muted' }, '—')),
        el('td', {}, c.after || el('span', { class: 'muted' }, '—')))));
      // The registry values that change: new ones written, ones that go taken off.
      const regBox = el('div', { class: 'gpo-reg-changes' });
      const regFold = el('details', { class: 'gpo-box gpo-fold' }, el('summary', {}, 'Registry changes on the PCs'), regBox);
      regFold.addEventListener('toggle', async () => {
        if (!regFold.open || regBox.childElementCount) return;
        const ids = [...new Set([...saved.settings.keys(), ...work.settings.keys()])].filter((id) => saved.settings.get(id) !== work.settings.get(id));
        const parts = await Promise.all(ids.map(async (id) => {
          const def = policyDef(id);
          const now = work.settings.get(id);
          const was = saved.settings.get(id);
          const w = await policyWrites(id, now ?? was);
          return el('div', { class: 'gpo-reg-item' }, el('div', {}, el('strong', {}, def?.title ?? id),
            el('span', { class: 'muted small' }, now == null ? ' · taken off the PCs' : ' · written')),
            ...(w.values ?? []).map(regLine));
        }));
        fill(regBox, ...(parts.length ? parts : [el('p', { class: 'muted small' }, 'No catalog settings change. Registry values you added are written exactly as shown under Preferences.')]));
      });
      const node = el('div', { class: 'gpo-review' },
        el('p', { class: 'muted' }, 'Nothing has changed on any PC yet.'),
        r.changes.length ? [el('h3', {}, isNew ? 'What it holds' : plural(r.changes.length, 'change')), changeTable(r.changes)] : null,
        !r.changes.length ? el('p', {}, 'No changes to save.') : null,
        r.overridden.length ? el('div', { class: 'findings' }, ...r.overridden.map((o) => el('div', { class: 'finding warn' }, icon('triangle-alert', 'sm'),
          el('span', {}, el('strong', {}, `${o.title}: `), `${o.winner}${o.enforced ? ' is Enforced and' : ''} sets ${o.value}. On the ${plural(o.pcs, 'PC')} both reach, ${o.value} stays, not ${o.mine}. `,
            o.winnerId ? el('a', { href: `#gpo/${o.winnerId}` }, `Open ${o.winner}`) : null)))) : null,
        el('h3', {}, 'Who gets it'),
        el('dl', { class: 'gpo-facts' },
          el('dt', {}, 'Linked to'), el('dd', {}, r.linkedTo ?? el('span', { class: 'warn-text' }, 'Nowhere: no PCs get it')),
          r.appliesTo ? [el('dt', {}, 'Applies to'), el('dd', {}, r.appliesTo)] : null,
          r.excluded.length ? [el('dt', {}, 'Excluded'), el('dd', {}, r.excluded.join(', '))] : null,
          el('dt', {}, 'Reaches'), el('dd', {}, r.reach.pcs ? `${plural(r.reach.pcs, 'PC')}: ${r.reach.connected} online now${!isNew && r.reach.before !== r.reach.pcs ? ` (${r.reach.before} before)` : ''}` : 'No PCs yet')),
        el('h3', {}, 'When'), when.node,
        el('label', { class: 'gpo-reason-box' }, el('strong', {}, 'Reason (kept in History)'), reason),
        regFold,
        el('div', { class: 'row-actions gpo-review-foot' }, save, el('button', { type: 'button', class: 'btn', onclick: () => closeDrawer() }, 'Back to editing')));
      save.addEventListener('click', async () => {
        save.disabled = true;
        const res = await api(isNew ? 'policies' : `policies/${detail.id}`, { method: isNew ? 'POST' : 'PUT', body: JSON.stringify({ ...body, reason: reason.value, apply: when.get() }) }).catch(() => null);
        if (!res) { save.disabled = false; return; }
        closeDrawer();
        const on = work.links.some((l) => l.enabled);
        toast(!on ? `Saved ${work.name.trim()}. It isn't linked anywhere yet, so no PCs get it.`
          : when.get() === 'now' ? `Saved ${work.name.trim()}. Connected PCs apply it within a minute; the rest at their next check-in.`
            : `Saved ${work.name.trim()}. PCs apply it at their next check-in.`, 'ok');
        state.policies = null;
        gpo = null;
        gpoNextTab = tab;
        gpoDraft = null;
        if (isNew) location.hash = `gpo/${res.id}`; else show(`gpo/${detail.id}`);
      });
      openDrawer(node, `Review and save: ${work.name.trim()}`, { wide: true });
    }

    fill(root, 
      el('div', { class: 'page-head gpo-head' }, el('div', {}, title, sub)),
      cmdbar, unsaved, tabBar, ...Object.values(panes));
    if (!isNew) rolloutNote('policy', String(detail.id)).then((n) => { if (n) cmdbar.after(n); });
    drawHead();
    showTab(gpoNextTab && panes[gpoNextTab] ? gpoNextTab : isNew && !work.name.trim() ? 'details' : 'settings');
    gpoNextTab = null;
  }

  /** "Now" or "At each PC's next check-in", for saving a GPO. */
  function whenChoice(reach = null) {
    const name = `gpo-when-${Math.random().toString(36).slice(2)}`;
    const opt = (value, label, help, checked) => {
      const r = el('input', { type: 'radio', name, value });
      r.checked = checked;
      return el('label', { class: 'check gpo-when' }, r, el('span', {}, label, el('small', {}, help)));
    };
    const node = el('div', { class: 'gpo-when-list', role: 'radiogroup', 'aria-label': 'When' },
      opt('now', 'Now', `PCs that are online refresh policy straight away, like gpupdate /force${reach ? ` (${reach.connected} online now)` : ''}. The rest at their next check-in.`, true),
      opt('next', 'At each PC\'s next check-in', 'No push: each PC picks it up the next time it checks in.', false));
    return { node, get: () => node.querySelector('input:checked')?.value ?? 'now' };
  }

  // Leaving the editor with changes not saved asks first.
  let gpoSkipHash = false;
  function gpoLeaving(newHash) {
    if (!gpo?.dirty()) return false;
    return newHash !== `#gpo/${gpo.key}`;
  }
  window.addEventListener('beforeunload', (e) => { if (gpo?.dirty()) { e.preventDefault(); e.returnValue = ''; } });

  const policyStateText = { applied: 'Applied', corrected: 'Put back', failed: 'Failed', pending: 'Waiting', 'old-agent': 'Agent too old', skipped: 'Skipped', none: 'None' };

  $('po-new').addEventListener('click', () => newGpo(null));

  // ----- Policies page tabs: the list, every PC, and the history of changes -----
  let policyPane = 'list';
  function showPolicyPane(pane) {
    policyPane = pane;
    for (const b of $('po-tabs').querySelectorAll('button')) b.setAttribute('aria-selected', String(b.dataset.pane === pane));
    for (const p of ['list', 'links', 'pcs', 'history']) $(`po-pane-${p}`).hidden = p !== pane;
    if (pane === 'links') loadGpTree().catch(() => {});
    else if (pane === 'pcs') loadPolicyPcs().catch(() => {});
    else if (pane === 'history') loadPolicyHistory().catch(() => {});
  }
  $('po-tabs').addEventListener('click', (e) => { const b = e.target.closest('button[data-pane]'); if (b) showPolicyPane(b.dataset.pane); });

  let policyPcs = [];
  async function loadPolicyPcs() {
    policyPcs = await api('policies/devices');
    drawPolicyPcs();
  }
  function drawPolicyPcs() {
    const term = $('po-pc-search').value.trim().toLowerCase();
    const counts = {};
    for (const d of policyPcs) counts[d.status] = (counts[d.status] ?? 0) + 1;
    const labels = [['failed', 'Failed'], ['old-agent', 'Agent needs updating'], ['pending', 'Waiting to check in'], ['applied', 'Applied'], ['none', 'No settings']];
    $('po-pc-counts').replaceChildren(...labels.filter(([k]) => counts[k]).map(([k, t]) => el('span', { class: `pill ${policyStateClass[k] ?? ''}` }, `${t}: ${counts[k]}`)));
    const shown = policyPcs.filter((d) => !term || `${d.hostname} ${d.group} ${d.policies.join(' ')} ${d.statusText}`.toLowerCase().includes(term));
    $('po-pc-rows').replaceChildren(...shown.map((d) => clickableRow(el('tr', {},
      el('td', {}, el('span', { class: 'name' }, d.hostname), el('span', { class: 'sub-line' }, d.group)),
      el('td', { class: 'wrap-cell' }, el('span', { class: `pill ${policyStateClass[d.status] ?? ''}` }, d.statusText),
        ...d.failed.map((f) => el('span', { class: 'sub-line' }, f))),
      el('td', {}, d.settings ? plural(d.settings, 'setting') : el('span', { class: 'muted' }, 'None'),
        d.ownValues ? el('span', { class: 'sub-line' }, `${plural(d.ownValues, 'value')} for this PC only`) : null,
        d.corrected ? el('span', { class: 'sub-line' }, `Put back ${plural(d.corrected, 'time')} in 30 days`) : null),
      el('td', {}, d.policies.length ? d.policies.join(', ') : el('span', { class: 'muted' }, 'None')),
      el('td', { class: 'nowrap' }, d.checkedAt ? ago(d.checkedAt) : el('span', { class: 'muted' }, 'Not yet'))),
    () => { nextDeviceTab = 'policy'; location.hash = `device/${d.id}`; })));
    $('po-pc-empty').hidden = shown.length > 0;
  }
  $('po-pc-search').addEventListener('input', drawPolicyPcs);

  let policyHistory = [];
  const policyActionText = {
    'policy.created': 'created', 'policy.changed': 'changed', 'policy.deleted': 'deleted', 'policy.reordered': 'changed the order of the policies',
    'policy.pc_value_set': 'set a value on', 'policy.pc_value_removed': 'put back to the policy on',
  };
  async function loadPolicyHistory() {
    policyHistory = await api('policies/history');
    drawPolicyHistory();
  }
  function drawPolicyHistory() {
    const term = $('po-history-search').value.trim().toLowerCase();
    const shown = policyHistory.filter((h) => !term || `${h.actor} ${h.target ?? ''} ${h.changes.join(' ')}`.toLowerCase().includes(term));
    $('po-history').replaceChildren(...shown.map((h) => el('div', { class: 'pol-change' },
      el('div', {}, el('div', {}, ago(h.at)), el('div', { class: 'when' }, new Date(h.at).toLocaleString())),
      el('div', {},
        el('div', {}, el('strong', {}, h.actor), ` ${policyActionText[h.action] ?? h.action}`, h.target ? ' ' : '', h.target ? el('strong', {}, h.target) : null),
        h.changes.length ? el('ul', {}, ...h.changes.map((c) => el('li', {}, c))) : null))));
    $('po-history-empty').hidden = shown.length > 0;
  }
  $('po-history-search').addEventListener('input', drawPolicyHistory);

  /**
   * The Group Policy tab on a PC, like gpresult: where the PC sits, the GPOs it gets (winner first) and the
   * ones it doesn't with why, each setting with the GPO that won it, and Refresh policy now (like gpupdate /force).
   */
  function devicePolicyPane(d) {
    const body = el('div', { class: 'gpr-body' }, el('p', { class: 'empty' }, 'Loading…'));
    const refreshBtn = canAct() ? el('button', { type: 'button', class: 'btn', onclick: () => refreshPcPolicy() }, icon('refresh-cw'), 'Refresh policy now') : null;
    const card = el('div', { class: 'card' },
      el('div', { class: 'card-head' }, el('div', {}, el('h2', {}, 'Group Policy results'),
        el('p', { class: 'muted small' }, 'Like gpresult: the GPOs this PC gets and the ones it doesn\'t, with why, and which GPO won each setting.')), refreshBtn),
      body);
    let poll = null;
    const refreshText = (r) => {
      const f = r.refresh;
      if (!f) return null;
      if (f.doneAt) return el('span', { class: 'pill ok' }, `Refreshed ${ago(f.doneAt).toLowerCase()}`);
      if (f.sentAt) return el('span', { class: 'pill' }, 'Refresh: the PC is applying its GPOs…');
      return el('span', { class: 'pill warn' }, r.connected ? 'Refresh: asking the PC…' : 'Refresh: waiting for the PC to check in');
    };
    async function refreshPcPolicy() {
      refreshBtn.disabled = true;
      const r = await api(`devices/${d.id}/policy/refresh`, { method: 'POST' }).catch(() => null);
      refreshBtn.disabled = false;
      if (!r) return;
      toast(r.connected ? `${d.hostname} is applying its GPOs again now.` : `${d.hostname} isn't connected. It applies its GPOs again when it next checks in.`, r.connected ? 'ok' : 'info');
      draw();
    }
    const draw = async () => {
      if (!card.isConnected && poll) { clearTimeout(poll); return; }
      const [, r, own] = await Promise.all([policyMeta(), api(`devices/${d.id}/gp-results`), api(`devices/${d.id}/policy`)]);
      const admin = isFullAdmin();
      const mine = new Map(own.overrides.map((o) => [o.settingId, o]));
      const menu = (id) => (admin && policyDef(id) ? moreMenu([
        { label: 'Give this PC its own value', icon: 'pencil', onclick: () => openPcValue(d, id, mine.get(id)?.value, draw) },
        mine.has(id) ? { label: 'Back to the GPOs', icon: 'rotate-ccw', onclick: () => clearPcValue(d, id, draw) }
          : { label: 'Don\'t manage on this PC', icon: 'ban', onclick: () => setPcValue(d, id, null, draw) },
      ], `Actions for ${policyDef(id)?.title ?? id}`) : null);
      const gpoLink = (id, name) => (id ? el('a', { href: `#gpo/${id}` }, name) : name);

      const applied = r.applied.map((a) => el('tr', {},
        el('td', {}, el('strong', {}, String(a.precedence))),
        el('td', {}, gpoLink(a.id, a.name), a.appliesTo ? el('span', { class: 'sub-line' }, `Applies to ${a.appliesTo}`) : null),
        el('td', {}, a.through),
        el('td', {}, a.enforced ? el('span', { class: 'pill warn' }, 'Enforced') : 'No'),
        el('td', {}, `${a.wins} of ${a.sets}`, a.wins < a.sets ? el('span', { class: 'sub-line' }, 'The rest are won by a GPO above it') : null),
        el('td', {}, a.status === 'enabled' ? 'Enabled' : el('span', { class: 'pill warn' }, a.statusText))));
      const denied = r.denied.map((x) => el('tr', {}, el('td', {}, gpoLink(x.id, x.name)), el('td', { class: 'wrap-cell' }, x.reason)));
      const settings = r.settings.map((s) => el('tr', {},
        el('td', {}, s.title, el('span', { class: 'sub-line' }, `${s.user ? 'User' : 'Computer'} · ${s.area}`)),
        el('td', { class: 'gpr-value' }, s.value),
        el('td', {}, s.winnerId ? gpoLink(s.winnerId, s.winner) : el('span', { class: 'pill tag' }, s.winner), s.through ? el('span', { class: 'sub-line' }, s.through) : null),
        el('td', { class: 'wrap-cell small' }, s.also.length ? s.also.map((x) => el('div', {}, el('s', { class: 'gpo-was' }, `${x.name}: ${x.value}`))) : el('span', { class: 'muted' }, '—')),
        el('td', {}, el('span', { class: `pill ${policyStateClass[s.state] ?? ''}` }, s.stateText), s.detail ? el('span', { class: 'sub-line' }, s.detail) : null),
        el('td', { class: 'actions-cell' }, menu(s.id))));
      for (const o of own.overrides.filter((x) => x.notManaged)) {
        settings.push(el('tr', {},
          el('td', {}, policyDef(o.settingId)?.title ?? o.settingId), el('td', { class: 'muted' }, 'Not managed on this PC'),
          el('td', {}, el('span', { class: 'pill tag' }, 'This PC only')), el('td', {}, '—'), el('td', {}, '—'),
          el('td', { class: 'actions-cell' }, admin ? moreMenu([{ label: 'Back to the GPOs', icon: 'rotate-ccw', onclick: () => clearPcValue(d, o.settingId, draw) }], 'Actions') : null)));
      }
      const section = (title, lead, node) => el('div', { class: 'd-section gpr-section' }, el('h3', {}, title), lead ? el('p', { class: 'muted small' }, lead) : null, node);
      fill(body,
        el('dl', { class: 'gpo-facts gpr-facts' },
          el('dt', {}, 'Where it sits'), el('dd', {}, r.path.join(' › '), r.blocks.length ? el('span', { class: 'sub-line' }, `${r.blocks.join(', ')} blocks inheritance`) : null),
          el('dt', {}, 'Smart groups'), el('dd', {}, r.smart.length ? r.smart.join(', ') : el('span', { class: 'muted' }, 'None')),
          el('dt', {}, 'Status'), el('dd', { class: 'gpr-status' }, el('span', { class: `pill ${policyStateClass[r.status] ?? ''}` }, r.statusText),
            el('span', { class: 'muted small' }, r.checkedAt ? `Last applied ${ago(r.checkedAt).toLowerCase()}` : 'Not applied yet'), refreshText(r))),
        section('Applied GPOs', 'Winner first. When two set the same thing, the one higher up wins.',
          applied.length ? simpleTable(['Precedence', 'GPO', 'Linked at', 'Enforced', 'Settings it wins', 'GPO status'], applied)
            : el('div', { class: 'empty-state' }, icon('lock'), el('strong', {}, 'No GPOs reach this PC'), el('span', {}, 'Link a GPO to Every PC or to this PC\'s group on the Group Policy page.'))),
        denied.length ? section('Denied GPOs', 'GPOs this PC doesn\'t get, and why.', simpleTable(['GPO', 'Why not'], denied)) : null,
        section('Settings', 'What the PC has, the GPO that won each one, and any GPO that set it too but lost.',
          el('div', {}, admin ? el('div', { class: 'gpr-tools' }, el('button', { type: 'button', class: 'btn small', onclick: () => openPcValue(d, null, null, draw) }, icon('plus'), 'Set a value for this PC')) : null,
            settings.length ? simpleTable(['Setting', 'Value', 'Winning GPO', 'Also set by', 'Status', ''], settings)
              : el('p', { class: 'muted' }, 'No settings on this PC.'))),
        own.corrections.length ? section('Put back in the last 30 days', null,
          el('div', {}, ...own.corrections.slice(0, 20).map((c) => el('div', { class: 'small' }, `${ago(c.at)}: ${c.setting}`)))) : null);
      // While a refresh is under way, look again every few seconds (for up to five minutes).
      clearTimeout(poll);
      if (r.refresh && !r.refresh.doneAt && Date.now() - new Date(r.refresh.requestedAt).getTime() < 300000) poll = setTimeout(() => { if (card.isConnected) draw().catch(() => {}); }, 4000);
    };
    draw().catch(() => fill(body, el('p', { class: 'empty' }, 'Couldn\'t load this PC\'s Group Policy results.')));
    return card;
  }

  async function setPcValue(d, id, value, done) {
    await api(`devices/${d.id}/policy/${id}`, { method: 'PUT', body: JSON.stringify(value == null ? { notManaged: true } : { value }) });
    toast(value == null ? `${policyDef(id)?.title} is no longer managed on ${d.hostname}.` : `${d.hostname} has its own value for ${policyDef(id)?.title}.`, 'ok');
    done();
  }

  async function clearPcValue(d, id, done) {
    await api(`devices/${d.id}/policy/${id}`, { method: 'DELETE' });
    toast(`${d.hostname} follows its policies for ${policyDef(id)?.title} again.`, 'ok');
    done();
  }

  /** One setting with this PC's own value (or, with no setting given, pick one). */
  async function openPcValue(d, id, value, done) {
    const meta = await policyMeta();
    const form = el('form', { class: 'dest-form' });
    const pick = el('select', { 'aria-label': 'Setting' }, ...meta.areas.map((a) => el('optgroup', { label: a.title },
      ...meta.settings.filter((s) => s.area === a.id).map((s) => el('option', { value: s.id }, s.title)))));
    pick.value = id ?? meta.settings[0].id;
    const slot = el('div', {});
    let control;
    const build = () => {
      const def = policyDef(pick.value);
      control = policyControl(def, pick.value === id ? value ?? def.default : def.default, 'Not managed on this PC');
      if (def.kind !== 'choice' && control.node.querySelector('select').value === '') control.node.querySelector('select').value = 'on';
      control.node.querySelector('select').dispatchEvent(new Event('change'));
      slot.replaceChildren(policyRow(def, control));
    };
    pick.addEventListener('change', build);
    build();
    form.append(...[id ? null : el('label', {}, 'Setting', pick), slot,
      el('p', { class: 'muted small' }, 'This PC keeps this value whatever its policies say, until you put it back to the policy.'),
      el('div', { class: 'row-actions' }, el('button', { type: 'submit', class: 'btn primary' }, 'Save'), el('button', { type: 'button', class: 'btn', onclick: () => closeDrawer() }, 'Cancel'))].filter(Boolean));
    form.addEventListener('submit', async (e) => {
      e.preventDefault();
      try { await setPcValue(d, pick.value, control.get(), done); } catch { return; }
      closeDrawer();
    });
    openDrawer(form, id ? `${policyDef(id).title} on ${d.hostname}` : `A value for ${d.hostname}`);
  }

  function typeCards(onPick) {
    return Object.entries(configTypes).map(([t, x]) => el('button', { type: 'button', class: 'type-card', onclick: () => onPick(t) },
      el('span', { class: 'item-icon' }, icon(x.icon)), el('span', {}, el('strong', {}, x.name), el('span', { class: 'small muted' }, x.blurb))));
  }

  async function configAction(c, action) {
    if (action === 'pause' && !await ask(`Pause ${c.name}?`, 'Its settings come off every PC it was deployed to until you resume it.', { ok: 'Pause' })) return;
    await api(`configurations/${c.id}/${action}`, { method: 'POST' });
    toast(action === 'reapply' ? `Every PC applies ${c.name} again at its next check-in.` : action === 'pause' ? `Paused ${c.name}.` : `Resumed ${c.name}.`, 'ok');
    loadConfigurations();
  }

  async function deleteConfig(c) {
    if (!await ask(`Delete ${c.name}?`, 'Its settings come off every PC it was deployed to. This can\'t be undone.', { ok: 'Delete configuration', danger: true })) return;
    await api(`configurations/${c.id}`, { method: 'DELETE' });
    toast(`Deleted ${c.name}.`, 'ok');
    loadConfigurations();
  }

  // The settings section for a type lives in #config-library and moves into the editor while it's open.
  function parkConfigSection() {
    for (const fs of $('cf-settings').querySelectorAll('fieldset[data-config]')) $('config-library').append(fs);
  }

  function checkList(container, items, checked, name) {
    container.replaceChildren(...items.map((x) => el('label', { class: 'check', 'data-text': x.text.toLowerCase() },
      el('input', { type: 'checkbox', value: x.id, name, checked: checked.has(String(x.id)) ? '' : null }), ` ${x.text}`, x.sub ? el('span', { class: 'muted small' }, ` ${x.sub}`) : null)));
  }
  function filterList(input, container) {
    const t = input.value.trim().toLowerCase();
    let shown = 0;
    for (const row of container.children) {
      const box = row.querySelector('input');
      row.hidden = !(box.checked || (!t ? shown < 200 : row.dataset.text.includes(t)));
      if (!row.hidden) shown++;
    }
  }
  $('cf-pc-search').addEventListener('input', () => filterList($('cf-pc-search'), $('cf-pcs')));
  $('cf-ex-search').addEventListener('input', () => filterList($('cf-ex-search'), $('cf-ex-pcs')));

  async function openConfig(c, presetType = null, presetGroup = null) {
    if (!state.groups.length) state.groups = await api('groups');
    if (!state.smartGroups) state.smartGroups = await api('smart-groups').catch(() => []);
    if (!state.devices.length) state.devices = await api('devices');
    editingConfig = c?.id ? c : null;
    parkConfigSection();
    $('cf-types').replaceChildren(...typeCards((t) => showConfigBody(t, null, presetGroup)));
    const title = c?.id ? c.name : 'New configuration';
    openDrawer($('config-form'), title, { wide: true, onClose: () => { parkConfigSection(); editingConfig = null; configType = null; } });
    if (c) showConfigBody(c.type, c);
    else if (presetType) showConfigBody(presetType, null, presetGroup);
    else { $('cf-pick').hidden = false; $('cf-body').hidden = true; }
  }

  function showConfigBody(type, c, presetGroup = null) {
    configType = type;
    $('cf-pick').hidden = true;
    $('cf-body').hidden = false;
    parkConfigSection();
    const section = $('config-library').querySelector(`fieldset[data-config="${type}"]`);
    if (section) $('cf-settings').append(section);
    // A type's own on-switch is implied by choosing the type.
    $('gfa-on').closest('label').hidden = type === 'admin-rights';
    $('gf-laps').closest('label').hidden = type === 'admin-password';
    $('gf-managed').closest('label').hidden = type === 'windows-update';
    const settings = { ...(c?.settings ?? {}) };
    if (type === 'admin-rights') settings.adminRights = { enabled: true, keepEntraRoles: true, ...(settings.adminRights ?? {}) };
    if (type === 'admin-password') settings.adminPassword = { enabled: true, account: 'DHAdmin', length: 20, rotateDays: 30, afterRevealHours: 8, ...(settings.adminPassword ?? {}) };
    if (type === 'windows-update') settings.windowsManaged = true;
    fillConfigControls(settings);
    const presetName = presetGroup?.smart ? smartById(presetGroup.smart)?.name : presetGroup ? groupById(presetGroup)?.name : null;
    $('cf-name').value = c?.name ?? (presetName ? `${presetName}: ${configTypes[type].name}` : configTypes[type].name);
    $('cf-desc').value = c?.description ?? '';
    const targets = c?.targets ?? (presetGroup?.smart ? [{ kind: 'smart', id: String(presetGroup.smart) }] : presetGroup ? [{ kind: 'group', id: String(presetGroup) }] : []);
    const pick = (kind, exclude) => new Set(targets.filter((t) => t.kind === kind && !!t.exclude === exclude).map((t) => String(t.id)));
    const groups = state.groups.map((g) => ({ id: g.id, text: g.name, sub: plural(g.deviceCount ?? 0, 'PC') }));
    const pcs = state.devices.filter((d) => !d.revoked).map((d) => ({ id: d.id, text: d.hostname, sub: d.groupName ?? '' }));
    checkList($('cf-groups'), groups, pick('group', false), 'inc-group');
    checkList($('cf-pcs'), pcs, pick('device', false), 'inc-pc');
    checkList($('cf-ex-groups'), groups, pick('group', true), 'ex-group');
    const smart = (state.smartGroups ?? []).map((g) => ({ id: g.id, text: g.name, sub: plural(g.devices ?? 0, 'PC') }));
    checkList($('cf-smart'), smart, pick('smart', false), 'inc-smart');
    checkList($('cf-ex-smart'), smart, pick('smart', true), 'ex-smart');
    document.querySelectorAll('#config-form .cf-smart-wrap').forEach((w) => { w.hidden = smart.length === 0; });
    for (const t of targets.filter((x) => x.kind === 'smart')) smartMembersFor(t.id).then(syncManagedUpdates);
    checkList($('cf-ex-pcs'), pcs, pick('device', true), 'ex-pc');
    $('cf-pc-search').value = ''; $('cf-ex-search').value = '';
    filterList($('cf-pc-search'), $('cf-pcs'));
    filterList($('cf-ex-search'), $('cf-ex-pcs'));
    $('cf-priority').value = String(c?.priority >= 90 ? 90 : c?.priority <= 10 ? 10 : 50);
    $('cf-paused').checked = !!c?.paused;
    const readOnly = !isFullAdmin();
    $('config-form').querySelectorAll('input, select, textarea, button').forEach((x) => { if (readOnly && x.id !== 'cf-close') x.disabled = true; });
    drawerTitle(c?.id ? c.name : `New configuration: ${configTypes[type].name}`);
    syncGroupForm();
  }

  /** The PCs a configuration being edited would reach (for warnings such as Windows Home). */
  function configScope() {
    const inc = (name) => new Set([...$('config-form').querySelectorAll(`input[name="${name}"]:checked`)].map((b) => b.value));
    const groups = inc('inc-group'), pcs = inc('inc-pc'), exGroups = inc('ex-group'), exPcs = inc('ex-pc');
    const inSmart = (ids) => (d) => [...ids].some((id) => smartMemberCache.get(String(id))?.has(d.id));
    const smartIn = inSmart(inc('inc-smart')), smartOut = inSmart(inc('ex-smart'));
    return state.devices.filter((d) => !d.revoked && (groups.has(String(d.groupId)) || pcs.has(d.id) || smartIn(d))
      && !exGroups.has(String(d.groupId)) && !exPcs.has(d.id) && !smartOut(d));
  }
  // Who's in a smart group, fetched when it's ticked (for the reach count and warnings).
  const smartMemberCache = new Map();
  async function smartMembersFor(id) {
    const key = String(id);
    if (!smartMemberCache.has(key)) smartMemberCache.set(key, new Set((await api(`smart-groups/${key}/devices`).catch(() => [])).map((d) => d.id)));
    return smartMemberCache.get(key);
  }
  const smartById = (id) => (state.smartGroups ?? []).find((g) => String(g.id) === String(id));
  $('config-form').addEventListener('change', async (e) => {
    if (e.target.name?.endsWith('-smart') && e.target.checked) await smartMembersFor(e.target.value);
    if (e.target.name?.startsWith('inc-') || e.target.name?.startsWith('ex-')) syncManagedUpdates();
  });

  $('config-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    if (!configType) return;
    let settings;
    try { settings = collectConfigControls(); } catch (err) { showNotice(err.message); return; }
    if (configType === 'admin-rights') settings.adminRights.enabled = true;
    const targets = [];
    for (const [name, kind, exclude] of [['inc-group', 'group', false], ['inc-smart', 'smart', false], ['inc-pc', 'device', false],
      ['ex-group', 'group', true], ['ex-smart', 'smart', true], ['ex-pc', 'device', true]])
      for (const b of $('config-form').querySelectorAll(`input[name="${name}"]:checked`)) targets.push({ kind, id: b.value, exclude });
    const body = {
      name: $('cf-name').value.trim(), type: configType, description: $('cf-desc').value.trim() || null, settings, targets,
      priority: Number($('cf-priority').value), paused: $('cf-paused').checked,
    };
    const r = await api(editingConfig ? `configurations/${editingConfig.id}` : 'configurations', { method: editingConfig ? 'PUT' : 'POST', body: JSON.stringify(body) });
    const reach = configScope().length;
    toast(`Saved ${body.name}. ${body.paused ? 'It\'s paused.' : reach ? `${plural(reach, 'PC')} ${reach === 1 ? 'applies' : 'apply'} it at the next check-in.` : 'It isn\'t deployed anywhere yet.'}`, 'ok');
    closeDrawer();
    await loadConfigurations();
    if (!editingConfig && r?.id && $('view-groups') && !$('view-groups').hidden) loadGroups();
  });
  $('cf-close').addEventListener('click', () => closeDrawer());
  $('cf-new').addEventListener('click', () => openConfig(null));

  async function openConfigStatus(c) {
    const full = await api(`configurations/${c.id}`);
    const n = { applied: 0, pending: 0, failed: 0 };
    for (const d of full.devices) n[d.status === 'old-agent' ? 'failed' : d.status] = (n[d.status === 'old-agent' ? 'failed' : d.status] ?? 0) + 1;
    $('cs-summary').replaceChildren(el('p', { class: 'muted' }, full.devices.length
      ? `${full.typeName}, deployed to ${plural(full.devices.length, 'PC')}: ${n.applied} applied, ${n.pending} pending, ${n.failed} failed.`
      : 'It isn\'t deployed to any PC yet.'),
      isFullAdmin() ? el('div', { class: 'row-actions left' }, el('button', { type: 'button', class: 'btn', onclick: () => { configAction(c, 'reapply'); closeDrawer(); } }, icon('refresh-cw'), 'Re-apply everywhere')) : null);
    $('cs-devices').replaceChildren(...full.devices.map((d) => el('tr', {},
      el('td', {}, el('a', { class: 'name', href: `#device/${d.id}` }, d.hostname)),
      el('td', {}, d.group),
      el('td', {}, el('span', { class: `pill ${statusClass[d.status] ?? ''}` }, statusNames[d.status] ?? d.status)),
      el('td', { class: 'wrap-cell' }, d.message ?? ''),
      el('td', { class: 'nowrap' }, d.lastSeen ? ago(d.lastSeen) : 'Never'))));
    openDrawer($('config-status'), `${c.name}: status on each PC`, { wide: true });
  }

  /** The configurations that reach a group, in the group editor. */
  async function renderGroupConfigs(g) {
    const list = state.configurations ?? (state.configurations = await api('configurations').catch(() => []));
    const mine = list.filter((c) => c.targets.some((t) => t.kind === 'group' && String(t.id) === String(g.id) && !t.exclude));
    $('gf-configs').replaceChildren(...(mine.length ? mine.map((c) => extraRow(configTypes[c.type]?.icon ?? 'sliders', c.name,
      `${c.typeName}${c.paused ? ', paused' : ''}`, null)) : [el('p', { class: 'muted small item-empty' }, 'No configurations are deployed to this group.')]));
    for (const [i, c] of mine.entries()) {
      const row = $('gf-configs').children[i];
      row.classList.add('clickable');
      row.addEventListener('click', () => { closeDrawer(); location.hash = 'configurations'; setTimeout(() => openConfig(c), 300); });
    }
  }
  $('gf-new-config').addEventListener('click', () => { const g = editing; closeDrawer(); location.hash = 'configurations'; setTimeout(() => openConfig(null, null, g?.id), 300); });

  // ---------- Vulnerabilities ----------

  const vulnSevNames = { critical: 'Critical', high: 'High', medium: 'Medium', low: 'Low', unknown: 'Not rated' };
  const vulnSevClass = { critical: 'critical', high: 'bad', medium: 'important', low: '', unknown: '' };
  const vulnSevRank = { critical: 4, high: 3, medium: 2, low: 1, unknown: 0 };
  const vulnSevPill = (s, score) => el('span', { class: `pill ${vulnSevClass[s] ?? ''}`, title: score != null ? `CVSS ${score.toFixed(1)}` : 'No CVSS score yet' },
    vulnSevNames[s] ?? s, score != null ? ` ${score.toFixed(1)}` : '');
  const vulnExploitedPill = (x) => (x.exploited
    ? el('span', { class: 'pill critical', title: x.ransomware ? 'Used in real attacks, including ransomware (CISA)' : 'Used in real attacks' }, x.ransomware ? 'Exploited, ransomware' : 'Exploited')
    : null);
  const vulnCveLink = (id) => el('a', { href: `https://nvd.nist.gov/vuln/detail/${encodeURIComponent(id)}`, target: '_blank', rel: 'noopener', class: 'name nowrap' }, id);
  const vulnSourceNames = { msrc: 'Microsoft security updates', nvd: 'NVD (apps)', kev: 'CISA exploited list' };
  let vulnReport = null;
  let vulnTab = 'fixes';


  // ---------- Security baselines and drift ----------

  let baselines = [];
  let baselineOpen = null;
  let baselineDevices = [];
  const baselineStatus = {
    applied: ['ok', 'Applied'], pending: ['', 'Not applied yet'], failed: ['bad', 'Some failed'], missing: ['paused', 'Not deployed'],
  };

  async function loadBaselines() {
    const [list, drift] = await Promise.all([api('baselines'), api('drift?days=30').catch(() => [])]);
    baselines = list;
    const admin = isFullAdmin();
    $('bl-cards').replaceChildren(...baselines.map((b) => {
      const s = b.summary;
      const meter = el('div', { class: 'meter', role: 'img', 'aria-label': `${s.average}% of settings in place` },
        el('span', { class: `fill ${s.average >= 90 ? 'ok' : s.average >= 50 ? 'warn' : 'bad'}`, style: null }));
      meter.firstChild.style.width = `${s.average}%`;
      return el('div', { class: `card pad baseline-card${baselineOpen === b.id ? ' open' : ''}` },
        el('div', {}, el('h2', {}, b.name), el('p', { class: 'muted small' }, b.source)),
        el('p', { class: 'small' }, b.description),
        el('div', { class: 'baseline-numbers' },
          el('div', {}, el('span', { class: 'big' }, `${s.meeting}`), el('span', { class: 'muted small' }, ` of ${plural(s.devices, 'PC')} meet it fully`)),
          el('div', {}, el('span', { class: 'big' }, `${s.average}%`), el('span', { class: 'muted small' }, ' of its settings in place')),
          s.drifted ? el('div', {}, el('span', { class: 'big warn-num' }, `${s.drifted}`), el('span', { class: 'muted small' }, ` ${s.drifted === 1 ? 'PC' : 'PCs'} changed some back`)) : null),
        meter,
        el('div', { class: 'row-actions left' },
          el('button', { type: 'button', class: 'btn small', onclick: () => openBaseline(b) }, icon('monitor'), 'See each PC'),
          el('button', { type: 'button', class: 'btn small ghost', onclick: () => showBaselineChecks(b) }, icon('list-checks'), plural(b.checks.length, 'setting')),
          admin ? el('button', { type: 'button', class: 'btn small primary', onclick: () => deployBaseline(b) }, icon('send'), 'Deploy') : null));
    }));

    $('nav-drift').textContent = new Set(drift.map((d) => d.deviceId)).size;
    $('nav-drift').hidden = drift.length === 0;
    $('drift-empty').hidden = drift.length > 0;
    $('drift-rows').replaceChildren(...drift.slice(0, 200).map((d) => el('tr', {},
      el('td', { class: 'nowrap', title: new Date(d.at).toLocaleString() }, ago(d.at)),
      el('td', {}, el('a', { class: 'name', href: `#device/${d.deviceId}` }, d.hostname)),
      el('td', { class: 'wrap-cell' }, d.title ?? el('code', { class: 'small' }, d.value)))));
    if (baselineOpen) {
      const b = baselines.find((x) => x.id === baselineOpen);
      if (b) openBaseline(b);
    }
  }

  async function openBaseline(b) {
    baselineOpen = b.id;
    document.querySelectorAll('.baseline-card').forEach((c, i) => c.classList.toggle('open', baselines[i]?.id === b.id));
    const r = await api(`baselines/${b.id}`);
    baselineDevices = r.devices;
    $('bl-detail-card').hidden = false;
    $('bl-detail-title').textContent = `${b.name}: each PC`;
    $('bl-detail-note').textContent = `${r.summary.meeting} of ${plural(r.summary.devices, 'PC')} have all ${b.checks.length} settings applied. "Meets" counts settings a PC gets from any configuration, with the same or a stricter value.`;
    renderBaselineRows();
    $('bl-detail-card').scrollIntoView({ behavior: 'smooth', block: 'start' });
  }

  function renderBaselineRows() {
    const b = baselines.find((x) => x.id === baselineOpen);
    if (!b) return;
    const titles = Object.fromEntries(b.checks.map((c) => [c.setting, c.title]));
    const show = $('bl-filter').value, term = $('bl-search').value.trim().toLowerCase();
    const rows = baselineDevices
      .filter((d) => !show || (show === 'short' ? d.met < d.total : show === 'pending' ? d.status === 'pending' || d.status === 'failed' : d.drift > 0))
      .filter((d) => !term || `${d.hostname} ${d.group}`.toLowerCase().includes(term))
      .sort((x, y) => x.met / x.total - y.met / y.total || x.hostname.localeCompare(y.hostname));
    $('bl-empty').hidden = rows.length > 0;
    $('bl-rows').replaceChildren(...rows.map((d) => {
      const [cls, text] = baselineStatus[d.status] ?? ['', d.status];
      const missing = d.missing.map((m) => titles[m] ?? m);
      return el('tr', {},
        el('td', {}, el('a', { class: 'name', href: `#device/${d.id}` }, d.hostname)),
        el('td', {}, d.group),
        el('td', { class: 'nowrap' }, el('span', { class: d.met === d.total ? 'ok-text' : '' }, `${d.met} of ${d.total}`)),
        el('td', {}, el('span', { class: `pill ${cls}` }, text)),
        el('td', { class: 'wrap-cell small', title: missing.join('\n') }, missing.length
          ? `${missing.slice(0, 2).join(', ')}${missing.length > 2 ? `, and ${missing.length - 2} more` : ''}` : el('span', { class: 'muted' }, 'None')),
        el('td', { class: 'nowrap' }, d.drift ? el('span', { class: 'pill warn', title: `Last ${new Date(d.lastDrift).toLocaleString()}` }, `${d.drift}×, ${ago(d.lastDrift)}`) : el('span', { class: 'muted' }, 'No')),
        el('td', { class: 'nowrap' }, d.lastSeen ? ago(d.lastSeen) : 'Never'));
    }));
  }
  $('bl-filter').addEventListener('change', renderBaselineRows);
  $('bl-search').addEventListener('input', renderBaselineRows);

  function showBaselineChecks(b) {
    const byGroup = new Map();
    for (const c of b.checks) byGroup.set(c.group, [...(byGroup.get(c.group) ?? []), c]);
    $('blc-list').replaceChildren(...[...byGroup].map(([group, checks]) => el('li', {},
      el('strong', { class: 'small' }, group),
      el('ul', {}, ...checks.map((c) => el('li', {}, c.title, c.valueText ? el('span', { class: 'muted' }, `: ${c.valueText}`) : null))))));
    openDrawer($('bl-checks'), `${b.name}: ${plural(b.checks.length, 'setting')}`, { wide: true });
  }

  let deploying = null;
  async function deployBaseline(b) {
    deploying = b;
    if (!state.groups.length) state.groups = await api('groups');
    state.smartGroups = await api('smart-groups').catch(() => state.smartGroups ?? []);
    $('bld-intro').textContent = `Creates a "Windows settings" configuration with the ${plural(b.checks.length, 'setting')} in ${b.name}. You can change or pause it later under Configurations.`;
    checkList($('bld-groups'), state.groups.map((g) => ({ id: g.id, text: g.name, sub: plural(g.deviceCount ?? 0, 'PC') })), new Set(), 'bl-group');
    checkList($('bld-smart'), (state.smartGroups ?? []).map((g) => ({ id: g.id, text: g.name, sub: plural(g.devices ?? 0, 'PC') })), new Set(), 'bl-smart');
    $('bld-smart').closest('.cf-smart-wrap').hidden = !(state.smartGroups ?? []).length;
    $('bld-missing').checked = false;
    const risky = b.checks.filter((c) => ['block-ms-accounts', 'smb-signing', 'uac-users-no-elevate', 'lsa-protection'].includes(c.setting)).map((c) => c.title);
    $('bld-warn').hidden = risky.length === 0;
    $('bld-warn').textContent = risky.length
      ? `Try it on a test group first. These can change how people work: ${risky.join('; ')}.` : '';
    openDrawer($('bl-deploy'), `Deploy ${b.name}`, { wide: true });
  }
  $('bld-close').addEventListener('click', () => closeDrawer());
  $('bl-deploy').addEventListener('submit', async (e) => {
    e.preventDefault();
    if (!deploying) return;
    const targets = [
      ...[...$('bld-groups').querySelectorAll('input:checked')].map((x) => ({ kind: 'group', id: x.value })),
      ...[...$('bld-smart').querySelectorAll('input:checked')].map((x) => ({ kind: 'smart', id: x.value })),
    ];
    const r = await api(`baselines/${deploying.id}/configuration`, { method: 'POST', body: JSON.stringify({ targets, onlyMissing: $('bld-missing').checked }) });
    closeDrawer();
    toast(targets.length ? `Created ${r.name} and deployed it. PCs apply it at their next check-in.` : `Created ${r.name}. It isn't deployed yet: review it under Configurations.`, 'ok');
    loadBaselines();
  });

  async function loadVulnerabilities() {
    try { vulnReport = await api('vulnerabilities'); } catch { return; }
    renderVulnerabilities();
  }

  function vulnFilter(x, devices) {
    const sev = $('vu-sev').value;
    const term = $('vu-search').value.trim().toLowerCase();
    const worst = x.worstSeverity ?? x.severity;
    return (!sev || (sev === 'critical' ? worst === 'critical' : vulnSevRank[worst] >= vulnSevRank[sev]))
      && (!$('vu-exploited').checked || (x.exploited === true || x.exploited > 0))
      && (!term || `${x.cve ?? ''} ${x.productName} ${x.title ?? ''} ${devices.map((d) => d.hostname).join(' ')}`.toLowerCase().includes(term));
  }

  function renderVulnerabilities() {
    const r = vulnReport;
    if (!r) return;
    const s = r.summary;
    const admin = canAct();
    const stat = (name, label, value, cls, note) => el('div', { class: 'card stat' }, el('div', { class: 'label' }, icon(name), label), el('div', { class: `value ${cls}` }, value), el('div', { class: 'note' }, note));
    $('vu-stats').replaceChildren(
      stat('monitor', 'PCs affected', `${s.affected}`, s.affected ? 'warn' : s.hasData ? 'ok' : '', `Of ${plural(s.devices, 'PC')}`),
      stat('triangle-alert', 'Actively exploited', `${s.exploited}`, s.exploited ? 'bad' : s.hasData ? 'ok' : '', 'Used in real attacks: fix these first'),
      stat('shield', 'Critical', `${s.critical}`, s.critical ? 'bad' : '', 'CVSS 9.0 or higher'),
      stat('clock', 'Out of support', `${s.unsupported}`, s.unsupported ? 'warn' : '', 'PCs on a Windows version that gets no more fixes'));
    $('nav-vulns').textContent = s.exploited;
    $('nav-vulns').hidden = !s.exploited;

    const un = $('vu-unsupported');
    un.hidden = !r.unsupportedDevices.length;
    if (r.unsupportedDevices.length) {
      un.replaceChildren(icon('triangle-alert'), el('div', {}, el('strong', {}, `${plural(r.unsupportedDevices.length, 'PC')} on a Windows version Microsoft no longer fixes: `),
        ...r.unsupportedDevices.slice(0, 8).flatMap((d, i) => [i ? ', ' : '', el('a', { href: `#device/${d.id}` }, d.hostname), ` (${d.product ?? 'build'} ${d.build})`]),
        r.unsupportedDevices.length > 8 ? ` and ${r.unsupportedDevices.length - 8} more` : '',
        '. Upgrade them to a supported version (an Imaging reinstall or a feature update).'));
    }

    $('vuc-fixes').textContent = r.fixes.length;
    $('vuc-cves').textContent = r.items.length;
    $('vu-tabs').querySelectorAll('button').forEach((b) => b.setAttribute('aria-selected', String(b.dataset.tab === vulnTab)));

    const fixBtn = (f) => (admin && (f.kind === 'windows' || f.winget)
      ? el('button', { type: 'button', class: 'btn small', onclick: (e) => { e.stopPropagation(); fixVuln(f.product, f.productName, null); } }, icon('wrench'), 'Fix')
      : null);
    let rows;
    if (vulnTab === 'fixes') {
      $('vu-head').replaceChildren(...['Fix', 'Affected PCs', 'Vulnerabilities', 'Worst', ''].map((h) => el('th', {}, h)));
      rows = r.fixes.filter((f) => vulnFilter(f, f.deviceList)).map((f) => clickableRow(el('tr', {},
        el('td', {}, el('span', { class: 'name' }, f.productName), el('span', { class: 'sub-line' }, f.fix)),
        el('td', {}, String(f.devices)),
        el('td', {}, plural(f.cves, 'vulnerability', 'vulnerabilities'), f.exploited ? el('span', { class: 'pill critical' }, `${f.exploited} exploited`) : null),
        el('td', {}, vulnSevPill(f.worstSeverity)),
        el('td', { class: 'actions-cell' }, fixBtn(f))), () => openVulnDetail(f, null)));
    } else {
      $('vu-head').replaceChildren(...['Vulnerability', 'Affects', 'Severity', '', 'PCs', 'Published'].map((h) => el('th', {}, h)));
      const shown = r.items.filter((x) => vulnFilter(x, x.devices));
      rows = shown.slice(0, 500).map((x) => clickableRow(el('tr', {},
        el('td', { class: 'wrap-cell' }, vulnCveLink(x.cve), el('span', { class: 'sub-line' }, x.title ?? '')),
        el('td', { class: 'nowrap' }, x.productName),
        el('td', { class: 'nowrap' }, vulnSevPill(x.severity, x.score)),
        el('td', { class: 'nowrap' }, vulnExploitedPill(x)),
        el('td', {}, String(x.devices.length)),
        el('td', { class: 'nowrap' }, x.published ? new Date(x.published).toLocaleDateString([], { dateStyle: 'medium' }) : '–')), () => openVulnDetail(null, x)));
      if (shown.length > 500) rows.push(el('tr', {}, el('td', { colspan: 6, class: 'muted' }, `Showing the worst 500 of ${shown.length}. Search or filter to narrow it down.`)));
    }
    $('vu-rows').replaceChildren(...rows);

    const empty = $('vu-empty');
    empty.hidden = rows.length > 0;
    $('vu-table').hidden = rows.length === 0;
    if (!rows.length) {
      empty.replaceChildren(...(!r.enabled
        ? [icon('bug'), el('strong', {}, 'Vulnerability lookups are off'), el('span', {}, 'Turn them on under Data sources to check your PCs.')]
        : !s.hasData
          ? [icon('clock'), el('strong', {}, r.refreshing ? 'Downloading vulnerability data…' : 'No vulnerability data yet'),
            el('span', {}, r.refreshing ? 'The first download takes a few minutes (longer without an NVD API key). This page fills in when it\'s done.'
              : 'The server downloads it a few minutes after it starts. Choose Check now to start straight away.')]
          : r.items.length
            ? [icon('search'), el('strong', {}, 'Nothing matches'), el('span', {}, 'Try another filter or search.')]
            : [icon('shield-check'), el('strong', {}, 'No known vulnerabilities'), el('span', {}, 'Every PC is on a fixed version of Windows and of the apps DeviceHaven checks.')]));
    }

    $('vu-feeds').replaceChildren(...r.feeds.flatMap((f, i) => [i ? ' · ' : 'Data: ',
      el('span', { class: f.ok ? '' : f.checkedAt ? 'bad-text' : '' },
        `${vulnSourceNames[f.source] ?? f.source} ${f.checkedAt ? (f.ok ? `checked ${ago(f.checkedAt).toLowerCase()}` : `failed ${ago(f.checkedAt).toLowerCase()}: ${f.error}`) : 'not checked yet'}`)]),
      r.refreshing ? ' · Checking now…' : '');
    if (r.refreshing) setTimeout(() => { if (!$('view-vulnerabilities').hidden) loadVulnerabilities(); }, 15000);
  }

  function openVulnDetail(f, x) {
    const devices = f ? f.deviceList : x.devices;
    const admin = canAct();
    const product = f ? f.product : x.product;
    const name = f ? f.productName : x.productName;
    const canFix = admin && (product.startsWith('windows:') || (f ? f.winget : r0(product)?.winget));
    function r0(p) { return vulnReport?.fixes.find((y) => y.product === p); }
    const related = f ? vulnReport.items.filter((i) => i.product === f.product) : [];
    $('vu-detail').replaceChildren(...[
      x ? el('div', {}, el('p', {}, x.title ?? 'No description yet.'),
        el('p', {}, vulnSevPill(x.severity, x.score), ' ', vulnExploitedPill(x), ' ', el('a', { href: `https://nvd.nist.gov/vuln/detail/${encodeURIComponent(x.cve)}`, target: '_blank', rel: 'noopener' }, 'Details on the NVD'))) : null,
      el('div', { class: 'callout' }, icon('wrench'), el('div', {}, el('strong', {}, 'Fix: '), f ? f.fix : x.fix,
        product.startsWith('windows:') ? '. PCs that haven\'t found the update yet are asked to scan first; with Windows Update control on, approving it is what lets it install.' : '.')),
      canFix ? el('div', { class: 'row-actions left' }, el('button', { type: 'button', class: 'btn primary', onclick: () => fixVuln(product, name, null) }, icon('wrench'), `Fix on ${plural(devices.length, 'PC')}`)) : null,
      el('h3', { class: 'small-head' }, `PCs (${devices.length})`),
      simpleTable(['PC', 'Installed', ''], devices.map((d) => el('tr', {},
        el('td', {}, el('a', { class: 'name', href: `#device/${d.id}` }, d.hostname)),
        el('td', {}, d.installed ?? '–'),
        el('td', { class: 'actions-cell' }, canFix ? el('button', { type: 'button', class: 'btn small', onclick: () => fixVuln(product, name, [d.id]) }, 'Fix this PC') : null)))),
      related.length ? el('h3', { class: 'small-head' }, `Vulnerabilities this fixes (${related.length})`) : null,
      related.length ? simpleTable(['Vulnerability', 'Severity', ''], related.slice(0, 200).map((i) => el('tr', {},
        el('td', { class: 'wrap-cell' }, vulnCveLink(i.cve), el('span', { class: 'sub-line' }, i.title ?? '')),
        el('td', { class: 'nowrap' }, vulnSevPill(i.severity, i.score)),
        el('td', { class: 'nowrap' }, vulnExploitedPill(i))))) : null].filter(Boolean));
    openDrawer($('vu-detail'), x ? `${x.cve}: ${name}` : name, { wide: true });
  }

  async function fixVuln(product, name, deviceIds) {
    const n = deviceIds?.length;
    const windows = product.startsWith('windows:');
    if (!(await ask(n === 1 ? `Fix ${name} on ${hostOf(deviceIds[0])}?` : `Fix ${name} on every affected PC?`,
      windows ? 'Approves the waiting Windows security updates. PCs that haven\'t found them yet scan first, and you approve again once they show up. PCs may need a restart, which follows each group\'s restart rules.'
        : `Updates ${name} with winget. It may close briefly on the PC if it's open.`, { ok: 'Fix' }))) return;
    let r;
    try { r = await api('vulnerabilities/fix', { method: 'POST', body: JSON.stringify({ product, deviceIds }) }); } catch { return; }
    const bits = [];
    if (r.installs) bits.push(`approved ${plural(r.installs, 'install')}`);
    if (r.direct) bits.push(`sent the update to ${plural(r.direct, 'PC')}`);
    if (r.scans) bits.push(`asked ${plural(r.scans, 'PC')} to scan for the update first`);
    toast(bits.length ? `${name}: ${bits.join(', ')}. ${r.scans ? 'Come back after the scan and fix again to approve it.' : 'It happens at each PC\'s next check-in.'}`
      : `${name}: the updates were already approved.`, 'ok', !!r.scans);
    closeDrawer();
    loadVulnerabilities();
  }

  $('vu-tabs').addEventListener('click', (e) => {
    const b = e.target.closest('button[data-tab]');
    if (!b) return;
    vulnTab = b.dataset.tab;
    renderVulnerabilities();
  });
  for (const id of ['vu-sev', 'vu-exploited']) $(id).addEventListener('change', renderVulnerabilities);
  $('vu-search').addEventListener('input', renderVulnerabilities);
  $('vu-refresh').addEventListener('click', async () => {
    try { await api('vulnerabilities/refresh', { method: 'POST' }); } catch { return; }
    toast('Checking for new vulnerability data. This page updates when it\'s done.', 'ok');
    setTimeout(loadVulnerabilities, 1500);
  });
  $('vu-sources-btn').addEventListener('click', () => {
    const r = vulnReport;
    $('vus-enabled').checked = r?.enabled ?? true;
    $('vus-key').value = '';
    $('vus-clear').checked = false;
    $('vus-clear-row').hidden = !r?.nvdKey;
    $('vus-key').placeholder = r?.nvdKey ? 'A key is saved. Type a new one to replace it' : 'Paste your key';
    $('vus-coverage').textContent = `${(r?.coverage ?? []).join(', ')}. Apps are matched by name and version from each PC's installed programs list.`;
    openDrawer($('vu-settings'), 'Vulnerability data sources');
  });
  $('vus-cancel').addEventListener('click', () => closeDrawer());
  $('vu-settings').addEventListener('submit', async (e) => {
    e.preventDefault();
    const key = $('vus-key').value.trim();
    const body = { enabled: $('vus-enabled').checked, nvdApiKey: $('vus-clear').checked ? '' : key || null };
    try { await api('vulnerabilities/settings', { method: 'PUT', body: JSON.stringify(body) }); } catch { return; }
    toast(body.enabled ? 'Saved. Lookups are on.' : 'Saved. Lookups are off; the data already downloaded stays.', 'ok');
    closeDrawer();
    loadVulnerabilities();
  });

  /** The PC page's Vulnerabilities tab. */
  function deviceVulnsPane(d) {
    const body = el('div', {}, el('p', { class: 'empty' }, 'Loading…'));
    const card = el('div', { class: 'card' },
      el('div', { class: 'card-head' }, el('div', {}, el('h2', {}, 'Known vulnerabilities'),
        el('p', { class: 'muted small' }, 'In this PC\'s Windows build and the apps DeviceHaven checks. Actively exploited ones first.'))),
      body);
    api(`devices/${d.id}/vulnerabilities`).then((v) => {
      const admin = canAct();
      const notes = [];
      if (v.windowsSupported === false) notes.push(el('div', { class: 'callout warn' }, icon('triangle-alert'), el('div', {}, `Windows build ${v.windowsBuild} no longer gets security fixes from Microsoft. Upgrade it to a supported version.`)));
      if (!v.hasData) { body.replaceChildren(el('div', { class: 'empty-state' }, icon('clock'), el('strong', {}, 'No vulnerability data yet'), el('span', {}, 'See the Vulnerabilities page.'))); return; }
      if (!v.items.length) { body.replaceChildren(...notes, el('div', { class: 'empty-state' }, icon('shield-check'), el('strong', {}, 'No known vulnerabilities'), el('span', {}, `Windows ${v.windowsBuild ?? ''} and its checked apps are on fixed versions.`))); return; }
      body.replaceChildren(...notes,
        el('div', { class: 'row-actions left vu-pc-fixes' }, ...(v.fixes ?? []).map((p) => {
          const ex = p.exploited;
          return el('div', { class: 'vu-fix' }, el('div', {}, el('strong', {}, p.productName), el('span', { class: 'sub-line' }, `${plural(p.cves, 'vulnerability', 'vulnerabilities')}${ex ? `, ${ex} exploited` : ''}. ${p.fix}.`)),
            admin
              ? el('button', { type: 'button', class: 'btn small', onclick: () => fixVuln(p.product, p.productName, [d.id]) }, icon('wrench'), 'Fix') : null);
        })),
        simpleTable(['Vulnerability', 'Affects', 'Installed', 'Severity', ''], v.items.slice(0, 300).map((i) => el('tr', {},
          el('td', { class: 'wrap-cell' }, vulnCveLink(i.cve), el('span', { class: 'sub-line' }, i.title ?? '')),
          el('td', { class: 'nowrap' }, i.productName),
          el('td', { class: 'nowrap' }, i.devices[0]?.installed ?? '–'),
          el('td', { class: 'nowrap' }, vulnSevPill(i.severity, i.score)),
          el('td', { class: 'nowrap' }, vulnExploitedPill(i))))));
    }).catch(() => body.replaceChildren(el('p', { class: 'empty' }, 'Couldn\'t load the vulnerabilities.')));
    return card;
  }

  // ---------- Temporary admin rights ----------

  let grantDevice = null;
  function openGrant(d, inv) {
    grantDevice = d;
    $('ga-account').value = inv?.loggedOnUser ?? '';
    $('ga-minutes').value = '60';
    openDrawer($('grant-form'), `Admin rights on ${d.hostname}`, { onClose: () => { grantDevice = null; } });
  }
  $('grant-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const d = grantDevice;
    if (!d) return;
    const account = $('ga-account').value.trim();
    await api(`devices/${d.id}/admin-grant`, { method: 'POST', body: JSON.stringify({ account, minutes: Number($('ga-minutes').value) }) });
    toast(`${account} gets admin rights on ${d.hostname} ${isOnline(d) ? 'within a minute' : 'when it next checks in'}, for ${$('ga-minutes').selectedOptions[0].textContent}.`, 'ok');
    closeDrawer();
  });

  // ---------- Reinstalling and capturing ----------


  // Both ask for the PC's name to be typed, like resetting does.
  function confirmByName(d, title, explain, okText, onConfirm, extra = null) {
    const box = el('input', { autocomplete: 'off', spellcheck: 'false', 'aria-label': `Type ${d.hostname} to confirm` });
    const go = el('button', { type: 'submit', class: 'btn danger', disabled: true }, okText);
    box.addEventListener('input', () => { go.disabled = box.value.trim().toLowerCase() !== d.hostname.toLowerCase(); });
    const form = el('form', { class: 'dest-form' }, ...explain.map((t) => el('p', { class: 'muted small' }, t)), extra,
      el('label', {}, `Type ${d.hostname} to confirm`, box), el('div', { class: 'row-actions left' }, go));
    form.addEventListener('submit', async (e) => {
      e.preventDefault();
      await onConfirm(box.value.trim());
      closeDrawer();
    });
    openDrawer(form, title);
  }

  function openRefresh(d) {
    confirmByName(d, `Reinstall Windows on ${d.hostname}`, [
      "Windows reinstalls itself from the PC's own copy, keeping everyone's files (like Reset this PC, Keep my files). Installed apps and settings are removed.",
      'The DeviceHaven agent puts itself back and the PC enrols again as a new entry in the same group, so its group packages and settings come back. You can remove the old entry afterwards.',
    ], 'Reinstall, keeping files', async (confirm) => {
      await api(`devices/${d.id}/refresh`, { method: 'POST', body: JSON.stringify({ confirm }) });
      toast(`${d.hostname} starts reinstalling Windows a minute after it gets this.`, 'ok');
    });
  }

  // ---------- Reinstall a PC ----------

  /**
   * Reinstall a PC with one of your images: opened from its page, an image's page or the Imaging Overview.
   * "Now" restarts it into a network install after a warning; "next time" leaves a one-off entry, so it installs
   * the next time someone starts it from the network. Its name and group stay unless you change them.
   */
  async function openReinstall(d, imageId = null) {
    if (!imaging) imaging = await api('imaging');
    const images = imaging.images.filter((i) => i.builtVersion > 0);
    if (!images.length) { showNotice('Build an image first, under Imaging, Images: a PC is reinstalled from a built image.'); return; }
    const [detail, net] = await Promise.all([api(`devices/${d.id}`).catch(() => null), api('imaging/network').catch(() => null)]);
    try { state.groups = await api('groups'); } catch { /* signed out */ }
    const dev = detail?.device ?? d;
    const inv = detail?.inventory ?? null;
    const shown = dev.hostname;                 // its custom name where one is set
    const computer = dev.computerName ?? dev.hostname;
    const netOn = !!net?.settings?.enabled;
    const scriptsOff = dev.scriptsAllowed === false;

    const pick = el('select', { id: 'ri-image' }, ...images.map((i) => el('option', { value: i.id, selected: i.id === imageId }, `${i.name} · build ${inUse(i)}`)));
    const name = el('input', { id: 'ri-name', value: computer, maxlength: 15, autocomplete: 'off', spellcheck: 'false' });
    const group = el('select', { id: 'ri-group' },
      dev.groupId ? null : el('option', { value: '', selected: true }, 'Everyone (keep)'),
      ...state.groups.map((g) => el('option', { value: g.id, selected: g.id === dev.groupId }, g.id === dev.groupId ? `${g.name} (keep)` : g.name)));
    const radio = (value, title, text, checked) => el('label', { class: 'choice-card' },
      el('input', { type: 'radio', name: 'ri-when', value, checked }), el('span', {}, el('strong', {}, title), el('small', {}, text)));
    const startNow = netOn && !scriptsOff;
    const when = el('div', { class: 'choice-cards ri-when', role: 'radiogroup', 'aria-label': 'When' },
      radio('now', 'Now, over the network', `The PC restarts into the install after a warning${isOnline(dev) ? '' : ', once it checks in'}.`, startNow),
      radio('next', 'Next time someone starts it from the network', "Nothing happens until then. Use this for a PC that's off or away.", !startNow));
    const whenNow = () => when.querySelector('input:checked')?.value === 'now';
    const nowNote = el('div', { class: 'callout warn ri-note' }, icon('triangle-alert', 'sm'), el('span', {}, scriptsOff
      ? "This PC was installed with remote scripts turned off, so it won't restart itself into the install. Choose the next time it starts from the network."
      : 'Network boot is off, so the PC has nothing to start from. Turn it on under ', scriptsOff ? null : el('a', { href: '#netboot' }, 'Imaging, Network boot'), scriptsOff ? null : ' first.'));
    const warn = el('select', { id: 'ri-warn' }, ...[[0, 'None: restart straight away'], [5, '5 minutes'], [15, '15 minutes'], [60, '1 hour']]
      .map(([v, t]) => el('option', { value: v, selected: v === 15 }, t)));
    const warnRow = el('label', {}, 'Warning before it restarts', warn);
    const msgOn = el('input', { type: 'checkbox', class: 'switch', id: 'ri-msg-on' });
    const msg = el('textarea', { id: 'ri-msg', rows: 3, maxlength: 500, 'aria-label': 'Message to the person using it' }, 'IT is reinstalling Windows on this PC. Save your work to OneDrive.');
    const msgRow = el('div', { class: 'ri-msg' }, el('label', { class: 'switch-label', for: 'ri-msg-on' }, msgOn, 'Send the person a message first'),
      el('p', { class: 'muted small' }, 'Shown in the restart warning, in place of the usual words.'), msg);
    const box = el('input', { id: 'ri-confirm', autocomplete: 'off', spellcheck: 'false', 'aria-label': `Type ${shown} to confirm` });
    const go = el('button', { type: 'submit', class: 'btn danger', disabled: true }, icon('disc-3'), `Reinstall ${shown}`);
    const typedOk = () => [shown, computer].some((n) => box.value.trim().toLowerCase() === n.toLowerCase());
    const refresh = () => {
      const now = whenNow();
      nowNote.hidden = !now || (netOn && !scriptsOff);
      warnRow.hidden = !now;
      msgRow.hidden = !now;
      msg.hidden = !msgOn.checked;
      go.disabled = !typedOk() || (now && (!netOn || scriptsOff));
    };
    [box, name].forEach((n) => n.addEventListener('input', refresh));
    when.addEventListener('change', refresh);
    msgOn.addEventListener('change', refresh);

    const facts = [inv?.model ? [inv.manufacturer, inv.model].filter(Boolean).join(' ') : null, dev.groupName ?? 'Everyone', dev.osName,
      isOnline(dev) ? 'online' : `last seen ${ago(dev.lastSeen).toLowerCase()}`].filter(Boolean);
    const form = el('form', { class: 'dest-form ri-form' },
      el('p', { class: 'ri-sub muted small' }, facts.join(' · ')),
      el('label', {}, 'Image', pick),
      el('div', { class: 'ri-pair' }, el('label', {}, 'Name', name), el('label', {}, 'Group', group)),
      el('p', { class: 'muted small ri-hint' }, 'It keeps its name and group unless you change them. The new install takes this PC\'s place in the console when it enrols.'),
      el('div', { class: 'ri-field' }, el('span', { class: 'ri-label' }, 'When'), when, nowNote),
      warnRow,
      el('div', { class: 'callout bad ri-erase' }, icon('triangle-alert', 'sm'), el('span', {},
        el('strong', {}, 'Everything on the PC is erased: '), 'files, apps and settings. Files in OneDrive are safe. Its old entry, with its BitLocker key and history, stays in DeviceHaven. ',
        'It installs from the network: plugged in by cable, starting in UEFI mode.')),
      msgRow,
      el('label', {}, `Type ${shown} to confirm`, box),
      el('div', { class: 'row-actions left ri-actions' }, go, el('button', { type: 'button', class: 'btn', onclick: () => closeDrawer() }, 'Cancel')));
    refresh();
    form.addEventListener('submit', async (e) => {
      e.preventDefault();
      if (go.disabled) return;
      const now = whenNow();
      const typedName = name.value.trim().toUpperCase();
      const body = {
        imageId: pick.value, confirm: box.value.trim(), when: now ? 'now' : 'next', warningMinutes: Number(warn.value),
        name: typedName && typedName !== computer.toUpperCase() ? typedName : null,
        groupId: group.value && group.value !== String(dev.groupId ?? '') ? Number(group.value) : null,
        message: now && msgOn.checked ? msg.value.trim() || null : null,
      };
      go.disabled = true;
      try {
        await api(`devices/${dev.id}/reimage`, { method: 'POST', body: JSON.stringify(body) });
      } catch { refresh(); return; }
      closeDrawer();
      const image = pick.selectedOptions[0].textContent.split(' · ')[0];
      toast(now
        ? `${shown} restarts from the network ${isOnline(dev) ? 'after the warning' : 'once it checks in'} and installs ${image}. Follow it under Imaging, Installs.`
        : `${shown} installs ${image} the next time someone starts it from the network. Until then nothing changes.`, 'ok');
    });
    openDrawer(form, `Reinstall ${shown}`);
  }

  /** Choose a Windows PC to reinstall, from an image's page or the Imaging Overview. */
  async function pickPcThenReinstall(imageId = null) {
    if (!state.devices.length) { try { state.devices = await api('devices'); } catch { return; } }
    const pcs = state.devices.filter((x) => !x.revoked && isWindowsPc(x)).sort((a, b) => a.hostname.localeCompare(b.hostname));
    if (!pcs.length) { showNotice('No Windows PCs are enrolled yet.'); return; }
    const search = el('input', { type: 'search', id: 'ri-search', placeholder: 'Search by name or group', autocomplete: 'off', 'aria-label': 'Search PCs' });
    const list = el('div', { class: 'ri-pcs', role: 'list' });
    const draw = () => {
      const q = search.value.trim().toLowerCase();
      const shown = pcs.filter((x) => !q || [x.hostname, x.computerName, x.groupName].some((t) => t?.toLowerCase().includes(q))).slice(0, 50);
      list.replaceChildren(...(shown.length ? shown.map((x) => el('button', { type: 'button', class: 'ri-pc', role: 'listitem', onclick: () => { closeDrawer(); openReinstall(x, imageId); } },
        el('span', { class: `dot ${isOnline(x) ? 'ok' : ''}`, 'aria-hidden': 'true' }),
        el('span', { class: 'grow' }, el('strong', {}, x.hostname), el('span', { class: 'sub-line' }, [x.groupName ?? 'Everyone', isOnline(x) ? 'online' : `last seen ${ago(x.lastSeen).toLowerCase()}`].join(' · '))),
        icon('chevron-right', 'sm'))) : [el('p', { class: 'muted small' }, 'No PCs match.')]));
    };
    search.addEventListener('input', draw);
    draw();
    const image = imageId ? imaging?.images.find((i) => i.id === imageId) : null;
    openDrawer(el('div', { class: 'dest-form' }, el('p', { class: 'muted small' }, image
      ? `Choose the PC to reinstall with ${image.name}. You can still change the image next.`
      : 'Choose the PC to reinstall. Next you pick the image, its name and group, and when.'), search, list), 'Reinstall a PC');
  }

  async function openCapture(d) {
    if (!imaging) imaging = await api('imaging');
    const isos = imaging.sources.filter((s) => !s.capturedFrom);
    if (!isos.length) { showNotice('Upload a Windows ISO first: the capture uses its files to start PCs.'); return; }
    const pick = el('select', {}, ...isos.map((s) => el('option', { value: s.id }, s.name)));
    confirmByName(d, `Capture ${d.hostname} for an image`, [
      "For a reference PC set up the way you want new PCs: the DeviceHaven agent is removed and Sysprep generalizes Windows, then the PC turns off. Start it from the network (F12) and it sends its Windows to the server; make images from it like an ISO.",
      'Turn BitLocker off first. If the PC doesn\'t turn off, Sysprep stopped: C:\\Windows\\System32\\Sysprep\\Panther\\setuperr.log says why (often an app installed for one user only).',
    ], 'Prepare and capture', async (confirm) => {
      await api(`devices/${d.id}/capture`, { method: 'POST', body: JSON.stringify({ sourceId: pick.value, confirm }) });
      toast(`${d.hostname} is being prepared. Follow it under Imaging, Reference PCs.`, 'ok');
    }, el('label', {}, 'Start-up files from this ISO (same Windows version)', pick));
  }

  // ---------- Lost or stolen PCs ----------

  const dayText = (iso) => new Date(iso).toLocaleDateString([], { dateStyle: 'medium' });
  let lostDevice = null;
  function openLost(d, sec) {
    lostDevice = d;
    const keys = (sec?.recoveryKeys ?? []).filter((k) => !k.removedAt);
    $('lf-status').replaceChildren(d.lostAt
      ? el('div', { class: 'callout bad' }, icon('lock', 'sm'), el('div', { class: 'lost-status' }, el('strong', {}, `Lost mode since ${dayText(d.lostAt)}`),
        el('span', {}, `Sign-in screen: “${d.lostMessage ?? ''}”`),
        el('span', {}, `Last seen ${ago(d.lastSeen).toLowerCase()}, from ${d.lastIp ?? 'an unknown address'}`)))
      : null);
    $('lf-on').hidden = !!d.lostAt;
    $('lf-off').hidden = !d.lostAt;
    $('lf-message').value = d.lostMessage ?? 'This PC has been reported lost. If you found it, please call ';
    $('lf-bitlocker').checked = false;
    $('lf-bitlocker').disabled = keys.length === 0;
    $('lf-bitlocker-note').textContent = keys.length ? 'DeviceHaven has its recovery key, on the Security tab.' : 'Not available: DeviceHaven doesn\'t have this PC\'s BitLocker recovery key.';
    $('lf-name').textContent = d.hostname;
    $('lf-confirm').value = '';
    const blocked = d.wipeRequestedAt ? `A reset was sent ${ago(d.wipeRequestedAt).toLowerCase()}.`
      : d.scriptsAllowed === false ? 'This PC was installed with remote scripts turned off, so it won\'t reset itself remotely.' : '';
    $('lf-wipe-note').textContent = blocked;
    $('lf-wipe-note').hidden = !blocked;
    $('lf-confirm').disabled = !!blocked;
    $('lf-wipe').disabled = true;
    openDrawer($('lost-form'), `${d.hostname}: lost or stolen`, { onClose: () => { lostDevice = null; } });
  }
  $('lf-confirm').addEventListener('input', () => {
    $('lf-wipe').disabled = !lostDevice || $('lf-confirm').value.trim().toLowerCase() !== lostDevice.hostname.toLowerCase();
  });
  $('lost-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const d = lostDevice;
    if (!d) return;
    const bitlocker = $('lf-bitlocker').checked;
    if (bitlocker && !await ask(`Lock ${d.hostname} with BitLocker?`, 'It restarts in a minute and won\'t start Windows without its recovery key, which is on its Security tab here.', { ok: 'Lock it' })) return;
    await api(`devices/${d.id}/lost`, { method: 'POST', body: JSON.stringify({ message: $('lf-message').value.trim(), bitLockerLock: bitlocker }) });
    toast(`Lost mode is on for ${d.hostname}${isOnline(d) ? '' : '. It starts the moment the PC comes online'}.`, 'ok');
    closeDrawer();
    openDevice(d.id);
  });
  $('lf-turn-off').addEventListener('click', async () => {
    const d = lostDevice;
    if (!d) return;
    await api(`devices/${d.id}/lost`, { method: 'DELETE' });
    toast(`Lost mode is off for ${d.hostname}.`, 'ok');
    closeDrawer();
    openDevice(d.id);
  });
  $('lf-wipe').addEventListener('click', async () => {
    const d = lostDevice;
    if (!d) return;
    if (!await ask(`Erase ${d.hostname}?`, 'Windows resets to factory settings and everything on the PC is removed. This can\'t be undone.', { ok: 'Erase this PC', danger: true })) return;
    const r = await api(`devices/${d.id}/wipe`, { method: 'POST', body: JSON.stringify({ confirm: $('lf-confirm').value.trim() }) });
    if (r?.request) { toast(r.message, 'ok', true); loadApprovalBadge(); closeDrawer(); return; }
    toast(`${d.hostname} will reset ${isOnline(d) ? 'in about a minute' : 'when it next comes online'}.`, 'ok');
    closeDrawer();
    openDevice(d.id);
  });

  // ---------- Automations ----------

  const stepNames = {
    library: 'Run a ready-made script', script: 'Run one of my scripts', app: 'Install an app', package: 'Install a package',
    message: 'Show a message', restart: 'Ask for a restart', defender: 'Microsoft Defender', group: 'Move to a group', notify: 'Send me an alert',
  };
  const defenderSteps = { quick: 'Quick scan', full: 'Full scan', update: 'Update virus definitions' };
  const automationStarters = [
    { name: 'Free up space on full disks', trigger: { kind: 'problem', problemKind: 'low_disk' }, cooldownMinutes: 1440,
      actions: [{ kind: 'library', target: 'clean-temp' }, { kind: 'library', target: 'empty-recycle-bins' }, { kind: 'library', target: 'clear-update-cache' }] },
    { name: 'Full scan when Defender finds a threat', trigger: { kind: 'problem', problemKind: 'threat_found' }, cooldownMinutes: 360,
      actions: [{ kind: 'defender', target: 'full' }, { kind: 'notify', text: 'Defender found a threat it couldn\'t deal with, so a full scan has started.' }] },
    { name: 'Update old virus definitions', trigger: { kind: 'problem', problemKind: 'defender_outdated' }, cooldownMinutes: 360,
      actions: [{ kind: 'defender', target: 'update' }] },
    { name: 'Welcome new PCs', trigger: { kind: 'enrolled' }, cooldownMinutes: 0,
      actions: [{ kind: 'message', title: 'Welcome', text: 'This PC is now looked after by IT. Updates and messages from us will show here.' }, { kind: 'notify', text: 'A new PC has enrolled.' }] },
    { name: 'Remind people to restart', trigger: { kind: 'problem', problemKind: 'restart_overdue' }, cooldownMinutes: 1440,
      actions: [{ kind: 'restart', minutes: 240, text: 'Updates are waiting for a restart.' }] },
    { name: 'Tell me when a PC goes offline', trigger: { kind: 'problem', problemKind: 'offline' }, cooldownMinutes: 0,
      actions: [{ kind: 'notify', text: '' }] },
  ];
  const auChoices = { scripts: [], library: [], apps: [], packages: [] };
  let editingAutomation = null;
  let auSteps = [];
  let tryingAutomation = null;

  const groupName = (id) => state.groups.find((g) => g.id === id)?.name ?? 'a deleted group';
  function triggerText(t) {
    if (t.kind === 'problem') return kindNames[t.problemKind] ?? t.problemKind;
    if (t.kind === 'enrolled') return 'A new PC enrols';
    return t.groupId ? `A PC is moved to ${groupName(t.groupId)}` : 'A PC changes group';
  }
  function stepText(a) {
    switch (a.kind) {
      case 'library': return auChoices.library.find((x) => x.id === a.target)?.title ?? 'A ready-made script';
      case 'script': return auChoices.scripts.find((x) => String(x.id) === a.target)?.name ?? 'A deleted script';
      case 'app': return `Install ${auChoices.apps.find((x) => x.id === a.target)?.name ?? a.target}`;
      case 'package': return `Install ${auChoices.packages.find((x) => x.id === a.target)?.name ?? 'a package'}`;
      case 'message': return 'Show a message';
      case 'restart': return `Restart within ${a.minutes >= 60 ? plural(Math.round(a.minutes / 60), 'hour') : `${a.minutes} minutes`}`;
      case 'defender': return defenderSteps[a.target] ?? 'Defender';
      case 'group': return `Move to ${groupName(Number(a.target))}`;
      case 'notify': return 'Alert me';
      default: return a.kind;
    }
  }

  async function loadAutomations() {
    const [data, scripts, library, catalog, packages] = await Promise.all([
      api('automations'), api('scripts'), loadLibrary(), api('catalog'), api('packages')]);
    if (!state.groups.length) state.groups = await api('groups');
    if (!state.devices.length) state.devices = await api('devices');
    Object.assign(auChoices, { scripts, library, apps: catalog.apps, packages: packages.packages });
    state.automations = data.rules;
    const admin = isFullAdmin();
    $('automations').replaceChildren(...data.rules.map((r) => clickableRow(el('tr', {},
      el('td', {}, el('span', { class: 'name' }, r.spec.name), r.spec.enabled ? null : el('span', { class: 'pill paused' }, 'Paused')),
      el('td', {}, triggerText(r.spec.trigger)),
      el('td', { class: 'wrap-cell' }, r.spec.actions.map(stepText).join(', then ')),
      el('td', { class: 'nowrap' }, r.spec.groupIds?.length ? r.spec.groupIds.map(groupName).join(', ') : 'Every PC'),
      el('td', { class: 'nowrap' }, r.lastRunAt ? ago(r.lastRunAt) : el('span', { class: 'muted' }, 'Not yet'), r.runs ? el('span', { class: 'sub-line' }, plural(r.runs, 'run')) : null),
      el('td', { class: 'actions-cell' }, moreMenu([
        { label: admin ? 'Edit' : 'View', icon: admin ? 'pencil' : 'eye', onclick: () => openAutomation(r) },
        admin ? { label: 'Try it on a PC', icon: 'play', onclick: () => tryAutomation(r) } : null,
        admin ? { label: r.spec.enabled ? 'Pause' : 'Turn on', icon: r.spec.enabled ? 'pause' : 'play', onclick: () => saveAutomationSpec(r.id, { ...r.spec, enabled: !r.spec.enabled }) } : null,
        admin ? '-' : null,
        admin ? { label: 'Delete automation', icon: 'trash-2', danger: true, onclick: async () => {
          if (!await ask(`Delete "${r.spec.name}"?`, 'Its run history is kept.', { ok: 'Delete automation', danger: true })) return;
          await api(`automations/${r.id}`, { method: 'DELETE' });
          loadAutomations();
        } } : null,
      ], `Actions for ${r.spec.name}`))), () => openAutomation(r))));
    $('no-automations').hidden = data.rules.length > 0;
    $('au-starters').replaceChildren(...automationStarters.map((s) => el('button', { type: 'button', onclick: () => openAutomation(null, s) }, s.name)));
    $('automation-runs').replaceChildren(...data.runs.map((x) => el('tr', {},
      el('td', { class: 'nowrap' }, ago(x.at)),
      el('td', {}, x.ruleName),
      el('td', {}, el('a', { href: `#device/${x.deviceId}` }, x.hostname)),
      el('td', { class: 'wrap-cell' }, x.reason),
      el('td', { class: 'wrap-cell' }, x.ok ? null : el('span', { class: 'pill failed' }, 'Something was skipped'), ' ', x.result))));
    $('no-automation-runs').hidden = data.runs.length > 0;
  }

  async function saveAutomationSpec(id, spec) {
    await api(id ? `automations/${id}` : 'automations', { method: id ? 'PUT' : 'POST', body: JSON.stringify(spec) });
    await loadAutomations();
  }

  // The editor
  $('au-example').replaceChildren(el('option', { value: '' }, 'Nothing: a blank automation'), ...automationStarters.map((s, i) => el('option', { value: i }, s.name)));
  $('au-problem').replaceChildren(...Object.entries(kindNames).map(([v, t]) => el('option', { value: v }, t)));
  $('au-example').addEventListener('change', () => {
    const s = automationStarters[Number($('au-example').value)];
    fillAutomation(s ?? { name: '', enabled: true, trigger: { kind: 'problem', problemKind: 'low_disk' }, actions: [{ kind: 'library', target: 'clean-temp' }], groupIds: [], cooldownMinutes: 60 });
  });
  $('au-trigger').addEventListener('change', syncAutomationForm);
  function syncAutomationForm() {
    $('au-problem-wrap').hidden = $('au-trigger').value !== 'problem';
    $('au-joined-wrap').hidden = $('au-trigger').value !== 'joined';
  }

  function fillAutomation(spec) {
    $('au-name').value = spec.name ?? '';
    $('au-trigger').value = spec.trigger.kind;
    $('au-problem').value = spec.trigger.problemKind ?? 'low_disk';
    $('au-joined').replaceChildren(el('option', { value: '' }, 'Any group'), ...state.groups.map((g) => el('option', { value: g.id }, g.name)));
    $('au-joined').value = spec.trigger.groupId ?? '';
    $('au-groups').replaceChildren(...state.groups.map((g) => el('label', { class: 'check' },
      el('input', { type: 'checkbox', value: g.id, checked: (spec.groupIds ?? []).includes(g.id) ? '' : null }), ` ${g.name}`)));
    $('au-cooldown').value = String(spec.cooldownMinutes ?? 60);
    if (!$('au-cooldown').value) $('au-cooldown').value = '60';
    $('au-enabled').checked = spec.enabled !== false;
    auSteps = structuredClone(spec.actions ?? []);
    renderSteps();
    syncAutomationForm();
  }

  async function openAutomation(rule, starter = null) {
    if (!auChoices.library.length) await loadAutomations();
    editingAutomation = rule;
    $('au-example-wrap').hidden = !!rule;
    $('au-example').value = starter ? String(automationStarters.indexOf(starter)) : '';
    fillAutomation(rule ? rule.spec : starter ?? { name: '', enabled: true, trigger: { kind: 'problem', problemKind: 'low_disk' }, actions: [{ kind: 'library', target: 'clean-temp' }], cooldownMinutes: 60 });
    const readOnly = !isFullAdmin();
    $('automation-form').querySelectorAll('input, select, textarea, button').forEach((x) => { if (readOnly && x.id !== 'au-cancel') x.disabled = true; });
    openDrawer($('automation-form'), rule ? rule.spec.name : 'New automation', { wide: true, onClose: () => { editingAutomation = null; } });
  }
  $('au-new').addEventListener('click', () => openAutomation(null));
  $('au-cancel').addEventListener('click', () => closeDrawer());

  function stepField(step, prop, control, parse = (v) => v) {
    control.value = step[prop] ?? control.value;
    control.addEventListener('input', () => { step[prop] = parse(control.value); });
    control.addEventListener('change', () => { step[prop] = parse(control.value); });
    if (step[prop] == null && control.value !== '') step[prop] = parse(control.value);
    return control;
  }
  const pick = (label, options, empty) => options.length
    ? el('select', { 'aria-label': label }, ...options)
    : el('p', { class: 'muted small' }, empty);

  function stepFields(step) {
    switch (step.kind) {
      case 'library': {
        const cats = [...new Set(auChoices.library.map((x) => x.category))];
        return [stepField(step, 'target', el('select', { 'aria-label': 'Ready-made script' }, ...cats.map((c) => el('optgroup', { label: c },
          ...auChoices.library.filter((x) => x.category === c).map((x) => el('option', { value: x.id }, x.title))))))];
      }
      case 'script': {
        const c = pick('Script', auChoices.scripts.map((x) => el('option', { value: String(x.id) }, x.name)), 'No saved scripts yet. Save one on the Scripts page.');
        return [c.tagName === 'SELECT' ? stepField(step, 'target', c) : c];
      }
      case 'app': {
        const c = pick('App', auChoices.apps.map((x) => el('option', { value: x.id }, x.name)), 'No apps in the catalog yet. Add them on the Apps page.');
        return [c.tagName === 'SELECT' ? stepField(step, 'target', c) : c];
      }
      case 'package': {
        const c = pick('Package', auChoices.packages.map((x) => el('option', { value: x.id }, x.name)), 'No packages yet. Upload one on the Packages page.');
        return [c.tagName === 'SELECT' ? stepField(step, 'target', c) : c];
      }
      case 'message':
        return [stepField(step, 'title', el('input', { maxlength: 80, placeholder: 'Message from IT', 'aria-label': 'Title' })),
          stepField(step, 'text', el('textarea', { rows: 2, maxlength: 500, placeholder: 'What the person at the PC sees', 'aria-label': 'Message' }))];
      case 'restart':
        return [el('label', { class: 'inline' }, 'Within (minutes) ', stepField(step, 'minutes', el('input', { type: 'number', min: 5, max: 10080, value: 240 }), Number)),
          stepField(step, 'text', el('input', { maxlength: 200, placeholder: 'Reason (optional)', 'aria-label': 'Reason' }))];
      case 'defender':
        return [stepField(step, 'target', el('select', { 'aria-label': 'Defender' }, ...Object.entries(defenderSteps).map(([v, t]) => el('option', { value: v }, t))))];
      case 'group':
        return [stepField(step, 'target', el('select', { 'aria-label': 'Group' }, ...state.groups.map((g) => el('option', { value: String(g.id) }, g.name))))];
      case 'notify':
        return [stepField(step, 'text', el('input', { maxlength: 300, placeholder: 'Optional: what to say. The reason it ran is added.', 'aria-label': 'Alert text' }))];
      default:
        return [];
    }
  }

  function renderSteps() {
    $('au-actions').replaceChildren(...auSteps.map((step, i) => {
      const kind = el('select', { 'aria-label': `Step ${i + 1}` }, ...Object.entries(stepNames).map(([v, t]) => el('option', { value: v }, t)));
      kind.value = step.kind;
      kind.addEventListener('change', () => { auSteps[i] = { kind: kind.value }; renderSteps(); });
      return el('div', { class: 'step-row' },
        el('span', { class: 'step-num' }, String(i + 1)),
        el('div', { class: 'step-body' }, kind, ...stepFields(step)),
        el('button', { type: 'button', class: 'btn icon ghost small', 'aria-label': `Remove step ${i + 1}`, title: 'Remove', disabled: auSteps.length === 1 ? '' : null,
          onclick: () => { auSteps.splice(i, 1); renderSteps(); } }, icon('x')));
    }));
    $('au-add-step').disabled = auSteps.length >= 6;
  }
  $('au-add-step').addEventListener('click', () => { auSteps.push({ kind: 'notify' }); renderSteps(); });

  $('automation-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const trigger = { kind: $('au-trigger').value };
    if (trigger.kind === 'problem') trigger.problemKind = $('au-problem').value;
    if (trigger.kind === 'joined' && $('au-joined').value) trigger.groupId = Number($('au-joined').value);
    const spec = {
      name: $('au-name').value.trim(), enabled: $('au-enabled').checked, trigger,
      actions: auSteps.map((s) => ({ ...s, minutes: s.minutes == null ? null : Number(s.minutes) })),
      groupIds: [...$('au-groups').querySelectorAll('input:checked')].map((b) => Number(b.value)),
      cooldownMinutes: Number($('au-cooldown').value),
    };
    await saveAutomationSpec(editingAutomation?.id, spec);
    toast(`Saved ${spec.name}.${spec.enabled ? '' : ' It\'s paused until you turn it on.'}`, 'ok');
    closeDrawer();
  });

  function tryAutomation(r) {
    tryingAutomation = r;
    $('at-device').replaceChildren(...state.devices.filter((d) => !d.revoked).map((d) => el('option', { value: d.id }, d.hostname)));
    $('at-result').hidden = true;
    openDrawer($('automation-try'), `Try ${r.spec.name}`);
  }
  $('automation-try').addEventListener('submit', async (e) => {
    e.preventDefault();
    if (!tryingAutomation || !$('at-device').value) return;
    const r = await api(`automations/${tryingAutomation.id}/run`, { method: 'POST', body: JSON.stringify({ deviceId: $('at-device').value }) });
    $('at-result').textContent = r.result;
    $('at-result').className = `small ${r.ok ? 'ok' : 'warn-text'}`;
    $('at-result').hidden = false;
    loadAutomations();
  });

  // ---------- Scheduled jobs ----------

  const jobKinds = {
    script: 'Run a script',
    'package.install': 'Install a package',
    'package.uninstall': 'Remove a package',
    restart: 'Restart PCs',
    wake: 'Wake PCs up',
    'updates.scan': 'Check for updates',
    drivers: 'Driver and BIOS updates',
  };
  let editingSchedule = null;

  $('sj-days').replaceChildren(...dayNames.map((name, i) =>
    el('label', {}, el('input', { type: 'checkbox', value: i }), name)));

  function whenText(w) {
    const days = w.days ? [...w.days].sort().map((d) => dayNames[d]).join(', ') : '';
    switch (w.repeat) {
      case 'once': return `Once, ${new Date(`${w.date}T${w.time}`).toLocaleDateString()} at ${w.time}`;
      case 'daily': return `Every day at ${w.time}`;
      case 'weekly': return `${days} at ${w.time}`;
      case 'monthly': return `Day ${w.dayOfMonth} of each month at ${w.time}`;
      default: return w.repeat;
    }
  }

  function targetText(t) {
    if (t.allPcs) return 'All PCs';
    const parts = [];
    for (const g of t.groupIds ?? []) parts.push(state.groups.find((x) => x.id === g)?.name ?? `Group ${g}`);
    for (const d of t.deviceIds ?? []) parts.push(state.devices.find((x) => x.id === d)?.hostname ?? 'a removed PC');
    return parts.join(', ') || 'No PCs';
  }

  function jobText(j) {
    if (j.kind === 'script') return `Run "${state.scripts?.find((s) => String(s.id) === j.itemId)?.name ?? 'a deleted script'}"`;
    if (j.kind.startsWith('package.')) {
      const p = state.packages?.find((x) => x.id === j.itemId);
      return `${j.kind === 'package.install' ? 'Install' : 'Remove'} ${p ? `${p.name} ${p.version}` : 'a deleted package'}`;
    }
    if (j.kind === 'restart') return `Restart within ${j.restartMinutes} min`;
    if (j.kind === 'shutdown') return `Shut down after a ${j.restartMinutes} min warning`;
    if (j.kind === 'shutdown.idle') return 'Shut down PCs nobody is signed in to';
    return jobKinds[j.kind] ?? j.kind;
  }

  async function loadSchedules() {
    const [data, scripts, packages] = await Promise.all([api('schedules'), api('scripts'), api('packages')]);
    if (!state.groups.length) state.groups = await api('groups');
    if (!state.devices.length) state.devices = await api('devices');
    state.scripts = scripts;
    state.packages = packages.packages;
    state.schedules = data.schedules;
    $('sj-zone').textContent = `Times are in the server's time zone: ${data.timeZone}.`;
    const admin = isFullAdmin();
    const runNow = async (j) => {
      if (!await ask(`Run "${j.name}" now?`, `On ${targetText(j.targets)}.`, { ok: 'Run now' })) return;
      const r = await api(`schedules/${j.id}/run`, { method: 'POST' });
      toast(r.result, 'ok');
      loadSchedules();
    };
    $('schedules').replaceChildren(...data.schedules.map((j) => clickableRow(el('tr', {},
      el('td', {}, el('span', { class: 'name' }, j.name), j.enabled ? null : el('span', { class: 'pill paused' }, 'Paused')),
      el('td', {}, jobText(j), j.wakeFirst ? el('span', { class: 'sub-line' }, 'Wakes PCs 5 minutes first') : null),
      el('td', {}, targetText(j.targets)),
      el('td', {}, whenText(j.when)),
      el('td', {}, j.enabled && j.nextRunAt ? new Date(j.nextRunAt).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' }) : '–'),
      el('td', {}, j.lastRunAt ? ago(j.lastRunAt) : el('span', { class: 'muted' }, 'Not yet'), j.lastResult ? el('span', { class: 'sub-line' }, j.lastResult) : null),
      el('td', { class: 'actions-cell' }, moreMenu([
        admin ? { label: 'Run now', icon: 'play', onclick: () => runNow(j) } : null,
        { label: admin ? 'Edit' : 'View', icon: admin ? 'pencil' : 'eye', onclick: () => editSchedule(j) },
        admin ? '-' : null,
        admin ? { label: 'Delete job', icon: 'trash-2', danger: true, onclick: () => deleteSchedule(j) } : null,
      ], `Actions for ${j.name}`))), () => editSchedule(j))));
    $('no-schedules').hidden = data.schedules.length > 0;
    fillScheduleChoices();
    if (!editingSchedule) resetScheduleForm();
  }

  function fillScheduleChoices() {
    $('sj-script').replaceChildren(...(state.scripts ?? []).map((s) => el('option', { value: s.id }, s.name)));
    $('sj-package').replaceChildren(...(state.packages ?? []).map((p) => el('option', { value: p.id }, `${p.name} ${p.version}`)));
    $('sj-groups').replaceChildren(...state.groups.map((g) => el('label', {}, el('input', { type: 'checkbox', value: g.id }), `${g.name} (${g.deviceCount} PCs)`)));
    $('sj-pcs').replaceChildren(...state.devices.filter((d) => !d.revoked).map((d) => el('label', {}, el('input', { type: 'checkbox', value: d.id }), d.hostname)));
  }

  function syncScheduleForm() {
    const kind = $('sj-kind').value;
    $('sj-script-wrap').hidden = kind !== 'script';
    $('sj-package-wrap').hidden = !kind.startsWith('package.');
    const shutdown = kind === 'shutdown' || kind === 'shutdown.idle';
    $('sj-restart-wrap').hidden = kind !== 'restart' && !shutdown;
    $('sj-minutes-label').textContent = shutdown ? 'Warn people this many minutes first' : 'Give people this many minutes to restart';
    $('sj-minutes-hint').textContent = shutdown ? 'Windows shows a shutdown warning. 0 shuts down straight away.' : 'They can snooze it from the tray until then.';
    $('sj-minutes').min = shutdown ? 0 : 5;
    $('sj-minutes').max = shutdown ? 60 : 10080;
    $('sj-message').placeholder = shutdown ? 'Scheduled shutdown from your IT admin. Save your work.' : 'Scheduled restart from your IT admin.';
    $('sj-wake-wrap').hidden = kind === 'wake';
    const repeat = $('sj-repeat').value;
    $('sj-date-wrap').hidden = repeat !== 'once';
    $('sj-days').hidden = repeat !== 'weekly';
    $('sj-dom-wrap').hidden = repeat !== 'monthly';
    const all = $('sj-all').checked;
    $('sj-choose').hidden = all;
  }
  for (const id of ['sj-kind', 'sj-repeat', 'sj-all']) $(id).addEventListener('change', syncScheduleForm);

  function resetScheduleForm() {
    editingSchedule = null;
    $('sj-title').textContent = 'New scheduled job';
    $('sj-name').value = '';
    $('sj-kind').value = 'script';
    $('sj-minutes').value = 30;
    $('sj-message').value = '';
    $('sj-all').checked = true;
    $('sj-repeat').value = 'weekly';
    $('sj-time').value = '03:00';
    const tomorrow = new Date(Date.now() + 86400000);
    $('sj-date').value = tomorrow.toISOString().slice(0, 10);
    $('sj-days').querySelectorAll('input').forEach((b) => { b.checked = b.value === '0'; });
    $('sj-dom').value = 1;
    $('sj-wake').checked = false;
    $('sj-catchup').value = 12;
    $('sj-enabled').checked = true;
    $('sj-delete').hidden = true;
    $('sj-cancel').hidden = true;
    syncScheduleForm();
  }

  function editSchedule(j) {
    editingSchedule = j;
    $('sj-title').textContent = `Edit "${j.name}"`;
    $('sj-name').value = j.name;
    $('sj-kind').value = j.kind;
    if (j.kind === 'script') $('sj-script').value = j.itemId;
    if (j.kind.startsWith('package.')) $('sj-package').value = j.itemId;
    $('sj-minutes').value = j.restartMinutes ?? 30;
    $('sj-message').value = j.message ?? '';
    $('sj-all').checked = j.targets.allPcs;
    $('sj-groups').querySelectorAll('input').forEach((b) => { b.checked = (j.targets.groupIds ?? []).includes(Number(b.value)); });
    $('sj-pcs').querySelectorAll('input').forEach((b) => { b.checked = (j.targets.deviceIds ?? []).includes(b.value); });
    $('sj-repeat').value = j.when.repeat;
    $('sj-time').value = j.when.time;
    if (j.when.date) $('sj-date').value = j.when.date;
    $('sj-days').querySelectorAll('input').forEach((b) => { b.checked = (j.when.days ?? []).includes(Number(b.value)); });
    $('sj-dom').value = j.when.dayOfMonth ?? 1;
    $('sj-wake').checked = j.wakeFirst;
    $('sj-catchup').value = j.catchUpHours;
    $('sj-enabled').checked = j.enabled;
    $('sj-delete').hidden = false;
    $('sj-cancel').hidden = false;
    syncScheduleForm();
    openDrawer($('schedule-form'), j.name, { onClose: resetScheduleForm });
  }

  async function deleteSchedule(j) {
    if (!await ask(`Delete "${j.name}"?`, 'Jobs it already sent to PCs still run.', { ok: 'Delete job', danger: true })) return;
    await api(`schedules/${j.id}`, { method: 'DELETE' });
    if (inDrawer($('schedule-form'))) closeDrawer();
    loadSchedules();
  }

  $('sj-cancel').addEventListener('click', () => closeDrawer());
  $('sj-new').addEventListener('click', () => { resetScheduleForm(); openDrawer($('schedule-form'), 'New scheduled job', { onClose: resetScheduleForm }); });

  $('schedule-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const kind = $('sj-kind').value;
    const repeat = $('sj-repeat').value;
    const body = {
      name: $('sj-name').value.trim(),
      enabled: $('sj-enabled').checked,
      kind,
      itemId: kind === 'script' ? $('sj-script').value : kind.startsWith('package.') ? $('sj-package').value : null,
      restartMinutes: kind === 'restart' || kind.startsWith('shutdown') ? Number($('sj-minutes').value) : null,
      message: kind === 'restart' || kind.startsWith('shutdown') ? $('sj-message').value.trim() : null,
      targets: $('sj-all').checked ? { allPcs: true } : {
        allPcs: false,
        groupIds: [...$('sj-groups').querySelectorAll('input:checked')].map((b) => Number(b.value)),
        deviceIds: [...$('sj-pcs').querySelectorAll('input:checked')].map((b) => b.value),
      },
      when: {
        repeat,
        time: $('sj-time').value,
        date: repeat === 'once' ? $('sj-date').value : null,
        days: repeat === 'weekly' ? [...$('sj-days').querySelectorAll('input:checked')].map((b) => Number(b.value)) : null,
        dayOfMonth: repeat === 'monthly' ? Number($('sj-dom').value) : null,
      },
      wakeFirst: $('sj-wake').checked,
      catchUpHours: Number($('sj-catchup').value),
    };
    const saved = editingSchedule
      ? await api(`schedules/${editingSchedule.id}`, { method: 'PUT', body: JSON.stringify(body) })
      : await api('schedules', { method: 'POST', body: JSON.stringify(body) });
    toast(saved.nextRunAt ? `Saved ${saved.name ?? 'the job'}. Next run ${new Date(saved.nextRunAt).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' })}.` : 'Saved.', 'ok');
    closeDrawer();
    loadSchedules();
  });

  $('sj-delete').addEventListener('click', () => { if (editingSchedule) deleteSchedule(editingSchedule); });

  // ---------- Your own packages ----------

  let editingPackage = null;
  let openPackage = null;

  /** Uploads a file as the request body, reporting progress (fetch can't). */
  // Files over 16 MB go in pieces (see Uploads.cs on the server): proxies in front of the console limit one
  // request's size (Cloudflare 100 MB), and a dropped connection only costs the piece in flight.
  const pieceBytes = 16 * 1024 * 1024;
  async function upload(path, file, onProgress) {
    if (file.size <= pieceBytes) return uploadWhole(path, file, onProgress);
    const started = await api('uploads', { method: 'POST', body: JSON.stringify({ fileName: file.name, size: file.size }) });
    let offset = 0, failures = 0;
    try {
      while (offset < file.size) {
        const piece = file.slice(offset, Math.min(file.size, offset + started.chunkBytes));
        const r = await sendPiece(`uploads/${started.id}?offset=${offset}`, piece, (f) => onProgress((offset + f * piece.size) / file.size));
        if (r.ok) { offset = r.status.received; failures = 0; continue; }
        if (r.status) { offset = r.status.received; continue; }   // the server is somewhere else: carry on from there
        if (r.fatal) throw new Error(r.message);
        if (++failures > 8) throw new Error('The upload kept failing. Check the connection and try again.');
        await new Promise((ok) => setTimeout(ok, Math.min(30000, 1000 * 2 ** failures)));
        try { offset = (await fetch(`/api/admin/uploads/${started.id}`, { headers: { 'X-DeviceHaven': '1' } }).then((x) => x.json())).received; } catch { /* try again */ }
      }
    } catch (e) {
      fetch(`/api/admin/uploads/${started.id}`, { method: 'DELETE', headers: { 'X-DeviceHaven': '1' } }).catch(() => {});
      toast(e.message || 'The upload stopped.', 'error');
      throw e;
    }
    onProgress(1);
    const done = await fetch(`/api/admin/${path}${path.includes('?') ? '&' : '?'}upload=${started.id}`, { method: 'POST', headers: { 'X-DeviceHaven': '1' } });
    const body = await done.json().catch(() => null);
    if (done.ok) return body;
    if (done.status === 401) startAuth();
    const message = body?.message || `Upload failed (${done.status})`;
    toast(message, 'error');
    throw new Error(message);
  }

  /// One piece: ok, or the server's position (409), or a failure worth retrying, or one that isn't.
  function sendPiece(path, blob, onProgress) {
    return new Promise((resolve) => {
      const x = new XMLHttpRequest();
      x.open('PUT', `/api/admin/${path}`);
      x.setRequestHeader('X-DeviceHaven', '1');
      x.setRequestHeader('Content-Type', 'application/octet-stream');
      x.upload.onprogress = (e) => { if (e.lengthComputable) onProgress(e.loaded / e.total); };
      x.onload = () => {
        let body = null;
        try { body = JSON.parse(x.responseText); } catch { /* not JSON */ }
        if (x.status === 200) resolve({ ok: true, status: body });
        else if (x.status === 409 && body) resolve({ ok: false, status: body });
        else if (x.status === 401) { startAuth(); resolve({ fatal: true, message: 'Sign in again, then upload the file again.' }); }
        else if (x.status === 400 || x.status === 404) resolve({ fatal: true, message: body?.message || `Upload failed (${x.status})` });
        else resolve({ ok: false });
      };
      x.onerror = () => resolve({ ok: false });
      x.send(blob);
    });
  }

  function uploadWhole(path, file, onProgress) {
    return new Promise((resolve, reject) => {
      const x = new XMLHttpRequest();
      x.open('POST', `/api/admin/${path}`);
      x.setRequestHeader('X-DeviceHaven', '1');
      x.setRequestHeader('Content-Type', 'application/octet-stream');
      x.upload.onprogress = (e) => { if (e.lengthComputable) onProgress(e.loaded / e.total); };
      x.onload = () => {
        let body = null;
        try { body = JSON.parse(x.responseText); } catch { /* not JSON */ }
        if (x.status === 200) { resolve(body); return; }
        if (x.status === 401) startAuth();
        const message = body?.message || `Upload failed (${x.status})`;
        toast(message, 'error');
        reject(new Error(message));
      };
      x.onerror = () => { toast('The upload stopped: the connection to the server was lost.', 'error'); reject(new Error('network')); };
      x.send(file);
    });
  }

  function groupNames(ids) {
    if (!ids.length) return 'Only when you send it';
    return ids.map((id) => state.groups.find((g) => g.id === id)?.name ?? `Group ${id}`).join(', ');
  }

  function packageCounts(p) {
    const parts = [];
    if (p.installed) parts.push(el('span', { class: 'pill ok' }, `${p.installed} installed`));
    if (p.waiting) parts.push(el('span', { class: 'pill' }, `${p.waiting} waiting`));
    if (p.failed) parts.push(el('span', { class: 'pill failed' }, `${p.failed} failed`));
    return parts.length ? el('span', {}, ...parts) : '–';
  }

  async function loadPackages() {
    if (!state.groups.length) { try { state.groups = await api('groups'); } catch { /* shown when signed in */ } }
    const data = await api('packages');
    state.packages = data.packages;
    state.packageMaxMB = data.maxMB;
    const admin = canAct();
    $('packages').replaceChildren(...data.packages.map((p) => clickableRow(el('tr', {},
      el('td', { class: 'name' }, p.name),
      el('td', {}, p.version),
      el('td', {}, el('span', { class: 'pill' }, p.kind.toUpperCase())),
      el('td', {}, bytes(p.sizeBytes)),
      el('td', {}, groupNames(p.groupIds)),
      el('td', {}, packageCounts(p)),
      el('td', { class: 'actions-cell' }, moreMenu([
        { label: 'Open', icon: 'chevron-right', onclick: () => showPackage(p.id) },
        admin ? { label: 'Edit settings', icon: 'pencil', onclick: () => editPackage(p) } : null,
        admin ? '-' : null,
        admin ? { label: 'Delete package', icon: 'trash-2', danger: true, onclick: () => deletePackage(p) } : null,
      ], `Actions for ${p.name}`))), () => showPackage(p.id))));
    $('no-packages').hidden = data.packages.length > 0;
    if (!editingPackage) resetPackageForm();
    if (openPackage) showPackage(openPackage, false);
    refreshAppViews();
  }

  function groupBoxes(selected) {
    $('pkg-groups').replaceChildren(...state.groups.map((g) => {
      const box = el('input', { type: 'checkbox', value: g.id });
      box.checked = selected.includes(g.id);
      return el('label', {}, box, `${g.name} (${g.deviceCount ?? g.devices ?? 0} PCs)`);
    }));
  }

  function resetPackageForm() {
    editingPackage = null;
    $('pkg-title').textContent = 'Upload a package';
    $('pkg-file-wrap').hidden = false;
    $('pkg-file').value = '';
    for (const id of ['pkg-name', 'pkg-version', 'pkg-install', 'pkg-uninstall', 'pkg-detect']) $(id).value = '';
    $('pkg-timeout').value = 60;
    $('pkg-save').textContent = 'Upload';
    $('pkg-cancel').hidden = true;
    groupBoxes([]);
  }

  function editPackage(p) {
    editingPackage = p;
    $('pkg-title').textContent = `Settings for ${p.name}`;
    $('pkg-file-wrap').hidden = true;
    $('pkg-name').value = p.name;
    $('pkg-version').value = p.version;
    $('pkg-install').value = p.installArgs ?? '';
    $('pkg-uninstall').value = p.uninstallArgs ?? '';
    $('pkg-detect').value = p.detectName ?? '';
    $('pkg-timeout').value = p.timeoutMinutes;
    $('pkg-save').textContent = 'Save settings';
    $('pkg-cancel').hidden = false;
    groupBoxes(p.groupIds);
    openDrawer($('pkg-form'), `Settings for ${p.name}`, { onClose: resetPackageForm });
  }

  $('pkg-file').addEventListener('change', () => {
    const f = $('pkg-file').files[0];
    if (!f) return;
    if (!$('pkg-name').value) $('pkg-name').value = f.name.replace(/\.(msi|exe)$/i, '');
    const exe = /\.exe$/i.test(f.name);
    $('pkg-install').placeholder = exe ? 'Required for an EXE, e.g. /S' : '/qn /norestart';
    $('pkg-uninstall').placeholder = exe ? 'e.g. /S' : '/qn /norestart';
  });

  $('pkg-cancel').addEventListener('click', () => closeDrawer());
  $('pkg-new').addEventListener('click', () => { resetPackageForm(); openDrawer($('pkg-form'), 'Upload a package', { onClose: resetPackageForm }); });

  $('pkg-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const settings = {
      name: $('pkg-name').value.trim(),
      version: $('pkg-version').value.trim(),
      installArgs: $('pkg-install').value.trim(),
      uninstallArgs: $('pkg-uninstall').value.trim(),
      detectName: $('pkg-detect').value.trim(),
      timeoutMinutes: Number($('pkg-timeout').value),
      groupIds: [...$('pkg-groups').querySelectorAll('input:checked')].map((b) => Number(b.value)),
    };
    let saved;
    if (editingPackage) {
      saved = await api(`packages/${editingPackage.id}`, { method: 'PUT', body: JSON.stringify(settings) });
    } else {
      const file = $('pkg-file').files[0];
      if (!file) { showNotice('Choose the .msi or .exe file to upload.'); return; }
      if (state.packageMaxMB && file.size > state.packageMaxMB * 1048576) { showNotice(`That file is bigger than the ${state.packageMaxMB} MB limit.`); return; }
      const q = new URLSearchParams({ fileName: file.name, timeoutMinutes: String(settings.timeoutMinutes), groups: settings.groupIds.join(',') });
      for (const k of ['name', 'version', 'installArgs', 'uninstallArgs', 'detectName']) if (settings[k]) q.set(k, settings[k]);
      const bar = $('pkg-progress');
      bar.hidden = false; bar.value = 0;
      $('pkg-save').disabled = true;
      try { saved = await upload(`packages?${q}`, file, (f) => { bar.value = f; }); }
      catch { return; }
      finally { bar.hidden = true; $('pkg-save').disabled = false; }
    }
    toast(editingPackage ? `Saved ${saved.name}.` : `Uploaded ${saved.name}.`, 'ok');
    closeDrawer();
    await loadPackages();
    showPackage(saved.id);
  });

  function jobLabel(d) {
    if (d.status === 'pending') return 'Waiting for the PC';
    if (d.status === 'sent') return d.action === 'install' ? 'Installing…' : 'Removing…';
    return d.message ?? (d.status === 'done' ? 'Done' : 'Failed');
  }

  async function showPackage(id, scroll = true) {
    let data;
    try { data = await api(`packages/${id}`); } catch { if (inDrawer($('pkg-detail'))) closeDrawer(); openPackage = null; return; }
    const p = data.package;
    openPackage = p.id;
    $('pd-title').textContent = `${p.name} ${p.version}`;
    $('pd-meta').replaceChildren(
      el('span', {}, 'File'), el('span', {}, `${p.fileName} (${p.kind.toUpperCase()}, ${bytes(p.sizeBytes)})`),
      el('span', {}, 'Uploaded'), el('span', {}, `${ago(p.addedAt)} by ${p.addedBy}`),
      el('span', {}, 'Install switches'), el('span', {}, el('code', {}, p.installArgs ?? '/qn /norestart')),
      el('span', {}, 'Programs list name'), el('span', {}, p.detectName ?? p.name),
      el('span', {}, 'Installs on its own in'), el('span', {}, groupNames(p.groupIds)),
      el('span', {}, 'SHA-256'), el('code', { class: 'fingerprint' }, p.sha256));
    $('pd-devices').replaceChildren(...data.devices.map((d) => el('tr', {},
      el('td', { class: 'name' }, d.hostname),
      el('td', {}, d.action === 'install' ? 'Install' : 'Remove'),
      el('td', {}, d.version),
      el('td', { class: d.status === 'failed' ? 'warn' : '' }, jobLabel(d)),
      el('td', {}, ago(d.completedAt ?? d.at)),
      el('td', {}, d.by))));
    $('pd-none').hidden = data.devices.length > 0;
    $('pd-version').value = '';
    $('pd-file').value = '';
    if (scroll || !$('pd-pcs').children.length) pcCheckboxes('pd-pcs');
    if (!inDrawer($('pkg-detail'))) {
      if (!scroll) return;
      openDrawer($('pkg-detail'), `${p.name} ${p.version}`, { wide: true, onClose: () => { openPackage = null; } });
    } else drawerTitle(`${p.name} ${p.version}`);
    // Keep the per-PC results fresh while anything is still running.
    clearTimeout(showPackage.timer);
    if (data.devices.some((d) => d.status === 'pending' || d.status === 'sent'))
      showPackage.timer = setTimeout(() => { if (openPackage === p.id && !$('view-packages').hidden) loadPackages(); }, 5000);
  }

  $('pd-close').addEventListener('click', () => closeDrawer());

  async function deletePackage(p) {
    if (!await ask(`Delete ${p.name}?`, 'It stays installed on PCs that have it, but you won\'t be able to send it or remove it from here.', { ok: 'Delete package', danger: true })) return;
    await api(`packages/${p.id}`, { method: 'DELETE' });
    if (inDrawer($('pkg-detail'))) closeDrawer();
    openPackage = null;
    loadPackages();
  }

  async function sendPackage(uninstall) {
    const p = state.packages.find((x) => x.id === openPackage);
    if (!p) return;
    const deviceIds = chosenDevices('pd-pcs');
    if (deviceIds && deviceIds.length === 0) { showNotice('Pick at least one PC.'); return; }
    if (uninstall && !await ask(`Remove ${p.name} from ${deviceIds ? plural(deviceIds.length, 'PC') : 'every PC'}?`, '', { ok: 'Remove', danger: true })) return;
    const r = await api(`packages/${p.id}/jobs`, { method: 'POST', body: JSON.stringify({ deviceIds, uninstall }) });
    toast(`${uninstall ? 'Removing from' : 'Installing on'} ${plural(r.devices, 'PC')}.`, 'ok');
    loadPackages();
  }

  $('pd-install').addEventListener('click', () => sendPackage(false));
  $('pd-remove').addEventListener('click', () => sendPackage(true));
  $('pd-edit').addEventListener('click', () => { const p = state.packages.find((x) => x.id === openPackage); if (p) editPackage(p); });

  $('pd-upload').addEventListener('click', async () => {
    const file = $('pd-file').files[0];
    const version = $('pd-version').value.trim();
    if (!file || !version) { showNotice('Choose the new installer and type its version.'); return; }
    const bar = $('pd-progress');
    bar.hidden = false; bar.value = 0;
    try {
      await upload(`packages/${openPackage}/file?${new URLSearchParams({ fileName: file.name, version })}`, file, (f) => { bar.value = f; });
      showNotice(`Version ${version} uploaded. PCs in its groups get it at their next check-in.`);
    } catch { return; } finally { bar.hidden = true; }
    loadPackages();
  });

  $('pd-delete').addEventListener('click', () => { const p = state.packages.find((x) => x.id === openPackage); if (p) deletePackage(p); });

  // ---------- Scripts ----------

  let editingScript = null;

  async function loadScripts() {
    state.scripts = await api('scripts');
    const admin = canAct();
    $('scripts').replaceChildren(...state.scripts.map((s) => clickableRow(el('tr', {},
      el('td', { class: 'name' }, s.name),
      el('td', {}, s.description ?? el('span', { class: 'muted' }, '–')),
      el('td', {}, `${s.timeoutSeconds} s`),
      el('td', {}, ago(s.updatedAt), el('span', { class: 'sub-line' }, `by ${s.updatedBy}`)),
      el('td', { class: 'actions-cell' }, admin ? el('button', { type: 'button', class: 'btn small', onclick: () => openScript(s) }, icon('play'), 'Run') : null,
        moreMenu([
          { label: admin ? 'Open' : 'View', icon: admin ? 'pencil' : 'eye', onclick: () => openScript(s) },
          admin ? '-' : null,
          admin ? { label: 'Delete script', icon: 'trash-2', danger: true, onclick: async () => {
            if (!await ask(`Delete the script "${s.name}"?`, 'Scheduled jobs that run it stop working.', { ok: 'Delete script', danger: true })) return;
            await api(`scripts/${s.id}`, { method: 'DELETE' });
            if (editingScript?.id === s.id) newScript();
            loadScripts();
          } } : null,
        ], `Actions for ${s.name}`))), () => openScript(s))));
    $('no-scripts').hidden = state.scripts.length > 0;
    $('sc-count-mine').textContent = state.scripts.length;
    if (!state.library) loadLibrary().then((all) => { $('sc-count-lib').textContent = all.length; }).catch(() => {});
    const pickValue = $('sf-pick').value;
    $('sf-pick').replaceChildren(el('option', { value: '' }, 'A new script'),
      state.scripts.length ? el('optgroup', { label: 'My scripts' }, ...state.scripts.map((x) => el('option', { value: x.id }, x.name))) : null);
    try {
      const library = await loadLibrary();
      $('sf-pick').append(el('optgroup', { label: 'Ready-made' }, ...library.map((x) => el('option', { value: `lib:${x.id}` }, x.title))));
    } catch { /* the list still works without them */ }
    $('sf-pick').value = editingScript ? String(editingScript.id) : pickValue.startsWith('lib:') ? pickValue : '';
  }

  // Ready-made scripts that ship with DeviceHaven
  let libraryCategory = 'All';
  async function loadLibrary() {
    if (!state.library) state.library = await api('script-library');
    return state.library;
  }
  function scriptTags(x) {
    return [
      x.changes ? el('span', { class: 'pill tag warn' }, 'Changes things') : el('span', { class: 'pill tag' }, 'Only looks'),
      x.needsRestart ? el('span', { class: 'pill tag' }, 'Needs a restart') : null,
    ];
  }
  async function renderLibrary() {
    const all = await loadLibrary();
    const admin = canAct();
    const cats = ['All', ...new Set(all.map((x) => x.category))];
    $('sl-cats').replaceChildren(...cats.map((c) => el('button', { type: 'button', role: 'tab', 'aria-selected': String(c === libraryCategory),
      onclick: () => { libraryCategory = c; renderLibrary(); } }, c, ' ', el('span', { class: 'count' }, c === 'All' ? all.length : all.filter((x) => x.category === c).length))));
    const words = $('sl-search').value.trim().toLowerCase().split(/\s+/).filter(Boolean);
    const shown = all.filter((x) => (libraryCategory === 'All' || x.category === libraryCategory)
      && words.every((w) => `${x.title} ${x.description} ${x.category}`.toLowerCase().includes(w)));
    $('script-library').replaceChildren(...shown.map((x) => clickableRow(el('tr', {},
      el('td', { class: 'name' }, x.title),
      el('td', {}, x.category),
      el('td', { class: 'wrap-cell' }, x.description, el('div', { class: 'tag-line' }, ...scriptTags(x))),
      el('td', { class: 'actions-cell' },
        admin ? el('button', { type: 'button', class: 'btn small', onclick: () => openLibraryScript(x) }, icon('play'), 'Run') : null,
        moreMenu([
          { label: admin ? 'Open' : 'View the script', icon: admin ? 'pencil' : 'eye', onclick: () => openLibraryScript(x) },
          admin ? { label: 'Add to my scripts', icon: 'plus', onclick: () => addLibraryScript(x) } : null,
        ], `Actions for ${x.title}`))), () => openLibraryScript(x))));
    $('no-library').hidden = shown.length > 0;
    $('sc-count-lib').textContent = all.length;
  }
  $('sl-search').addEventListener('input', () => renderLibrary());

  function showScriptTab(tab) {
    for (const b of $('sc-tabs').querySelectorAll('button')) b.setAttribute('aria-selected', String(b.dataset.tab === tab));
    $('sl-card').hidden = tab !== 'library';
    $('sm-card').hidden = tab === 'library';
    if (tab === 'library') renderLibrary().catch(() => {});
  }
  for (const b of $('sc-tabs').querySelectorAll('button')) b.addEventListener('click', () => showScriptTab(b.dataset.tab));

  async function addLibraryScript(x) {
    const existing = (state.scripts ?? []).find((s) => s.name === x.title);
    if (existing && !await ask(`You already have a script called "${x.title}".`, 'Add another copy anyway?', { ok: 'Add a copy' })) return;
    await api('scripts', { method: 'POST', body: JSON.stringify({ name: x.title, description: x.description, body: x.body, timeoutSeconds: x.timeoutSeconds }) });
    await loadScripts();
    toast(`Added ${x.title} to your scripts. Change it there however you like.`, 'ok');
  }

  /** Opens a ready-made script in the editor as a new, unsaved script. */
  async function openLibraryScript(x, ids = null) {
    await openScript(null, ids);
    fillFromLibrary(x);
  }
  function fillFromLibrary(x) {
    editingScript = null;
    $('sf-pick').value = `lib:${x.id}`;
    $('sf-title').textContent = x.title;
    $('sf-name').value = x.title;
    $('sf-desc').value = x.description;
    $('sf-body').value = x.body;
    $('sf-timeout').value = x.timeoutSeconds;
    drawerTitle(x.title);
  }

  /** Opens the script editor in a side panel, ready to run on the given PCs. */
  async function openScript(script, ids = null) {
    if (!state.scripts) { try { await loadScripts(); } catch { /* shown */ } }
    if (script) editScript(script); else newScript();
    await pcCheckboxes('sf-pcs', ids);
    if (!inDrawer($('script-form'))) openDrawer($('script-form'), script ? script.name : 'New script', { wide: true });
  }
  $('sf-open').addEventListener('click', () => openScript(null));
  $('sf-pick').addEventListener('change', () => {
    const value = $('sf-pick').value;
    const ready = value.startsWith('lib:') ? state.library?.find((x) => `lib:${x.id}` === value) : null;
    const picked = state.scripts.find((x) => String(x.id) === value);
    if (ready) fillFromLibrary(ready); else if (picked) editScript(picked); else newScript();
  });

  function editScript(s) {
    editingScript = s;
    $('sf-title').textContent = s.name;
    $('sf-name').value = s.name;
    $('sf-desc').value = s.description ?? '';
    $('sf-timeout').value = s.timeoutSeconds;
    $('sf-body').value = s.body;
    $('sf-pick').value = String(s.id);
    drawerTitle(s.name);
  }

  function newScript() {
    editingScript = null;
    $('sf-title').textContent = 'New script';
    for (const id of ['sf-name', 'sf-desc', 'sf-body']) $(id).value = '';
    $('sf-timeout').value = 300;
    $('sf-pick').value = '';
    drawerTitle('New script');
  }
  $('sf-new').addEventListener('click', newScript);

  $('sf-save').addEventListener('click', async () => {
    if (!$('sf-name').value.trim() || !$('sf-body').value.trim()) { showNotice('Give the script a name and some PowerShell.'); return; }
    const body = JSON.stringify({ name: $('sf-name').value.trim(), description: $('sf-desc').value.trim() || null, body: $('sf-body').value, timeoutSeconds: Number($('sf-timeout').value) });
    const r = editingScript
      ? await api(`scripts/${editingScript.id}`, { method: 'PUT', body })
      : await api('scripts', { method: 'POST', body });
    await loadScripts();
    const saved = state.scripts.find((s) => s.id === (editingScript?.id ?? r.id));
    if (saved) { editingScript = saved; $('sf-title').textContent = saved.name; $('sf-pick').value = String(saved.id); drawerTitle(saved.name); }
    toast(`Saved ${saved?.name ?? 'the script'} to your scripts.`, 'ok');
  });

  $('script-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const deviceIds = chosenDevices('sf-pcs');
    if (deviceIds && deviceIds.length === 0) { showNotice('Pick at least one PC.'); return; }
    const count = deviceIds ? deviceIds.length : state.devices.filter((d) => !d.revoked).length;
    const name = $('sf-name').value.trim() || 'Quick script';
    if (!await ask(`Run "${name}" on ${plural(count, 'PC')}?`, 'It runs as SYSTEM, with full control of each PC.', { ok: 'Run now' })) return;
    const r = await api('scripts/run', { method: 'POST', body: JSON.stringify({ name, body: $('sf-body').value, timeoutSeconds: Number($('sf-timeout').value), deviceIds }) });
    closeDrawer();
    if (r?.request) { toast(r.message, 'ok', true); loadApprovalBadge(); return; }
    if ($('view-scripts').hidden) location.hash = 'scripts';
    setTimeout(() => showScriptResults(name, r.jobs), 0);
  });

  function showScriptResults(name, jobs) {
    $('script-results-card').hidden = false;
    $('sr-title').textContent = `Results: ${name}`;
    $('sr-note').textContent = 'PCs with a live connection answer within seconds; others at their next check-in.';
    const host = (id) => state.devices.find((d) => d.id === id)?.hostname ?? id;
    $('script-results').replaceChildren(...jobs.map((j) => {
      const status = el('span', { class: 'pill' }, j.blocked ? 'Blocked on this PC' : 'Waiting for the PC');
      const out = el('pre', { class: 'output', hidden: '' });
      const row = el('div', { class: 'result' }, el('div', { class: 'result-head' }, host(j.deviceId), status), out);
      waitForCommand(j.commandId, (c) => {
        if (c.status === 'sent') status.textContent = 'Running…';
        if (c.status === 'done' || c.status === 'failed') {
          status.className = `pill ${c.status === 'done' ? 'approved' : 'failed'}`;
          status.textContent = c.status === 'done' ? `Finished: ${c.result}` : `Failed: ${c.result ?? ''}`;
          out.textContent = c.output || '(no output)';
          out.hidden = false;
        }
      }, 65 * 60 * 1000).catch(() => {});
      return row;
    }));
    $('script-results-card').scrollIntoView({ behavior: 'smooth', block: 'start' });
  }

  // ---------- Messages and restarts ----------

  async function openMessage(ids = null) {
    await pcCheckboxes('msg-targets', ids);
    openDrawer($('message-form'), ids?.length === 1 ? `Message ${hostOf(ids[0])}` : 'Send a message');
  }

  async function openRestart(ids = null) {
    await pcCheckboxes('restart-targets', ids);
    openDrawer($('restart-form'), ids?.length === 1 ? `Restart ${hostOf(ids[0])}` : 'Restart PCs');
  }

  $('message-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const deviceIds = chosenDevices('msg-targets');
    if (deviceIds && deviceIds.length === 0) { showNotice('Pick at least one PC.'); return; }
    const r = await api('commands/broadcast', { method: 'POST', body: JSON.stringify({
      kind: 'notify', title: $('msg-title').value.trim() || null, message: $('msg-body').value.trim(), deviceIds }) });
    $('msg-body').value = '';
    closeDrawer();
    toast(`Message sent to ${plural(r.devices, 'PC')}. It shows at their next check-in, or within seconds on a live connection.`, 'ok');
  });

  $('restart-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const deviceIds = chosenDevices('restart-targets');
    if (deviceIds && deviceIds.length === 0) { showNotice('Pick at least one PC.'); return; }
    const force = $('restart-how').value === 'force';
    const warn = Number($('restart-warn').value);
    if (force && !await ask(`Force ${deviceIds?.length === 1 ? hostOf(deviceIds[0]) : deviceIds ? plural(deviceIds.length, 'PC') : 'every PC'} to restart?`,
      warn === 0 ? 'It restarts straight away. Anything unsaved is lost.' : `It restarts ${warn === 60 ? 'in an hour' : `in ${plural(warn, 'minute')}`} whatever the user does. Anything unsaved is lost.`,
      { ok: 'Force restart', danger: true })) return;
    const r = await api('commands/broadcast', { method: 'POST', body: JSON.stringify({
      kind: 'restart.request', deadlineMinutes: Number($('restart-within').value), forceInMinutes: force ? warn : null,
      message: $('restart-reason').value.trim() || null, deviceIds }) });
    closeDrawer();
    toast(force ? `Forced restart sent to ${plural(r.devices, 'PC')}. Online PCs restart ${warn === 0 ? 'now' : 'after the warning'}; others when they next check in.`
      : `Restart requested on ${plural(r.devices, 'PC')}.`, 'ok');
  });
  $('restart-how').addEventListener('change', () => {
    const force = $('restart-how').value === 'force';
    $('restart-ask-note').hidden = force;
    $('restart-within-wrap').hidden = force;
    $('restart-force-note').hidden = !force;
    $('restart-warn-wrap').hidden = !force;
    $('restart-form').querySelector('button[type=submit]').textContent = force ? 'Force restart' : 'Request restart';
  });

  // ---------- Device details ----------

  async function sendCommand(id, body, doneText) {
    await api(`devices/${id}/commands`, { method: 'POST', body: JSON.stringify(body) });
    toast(doneText, 'ok');
    openDevice(id);
  }

  const jobNames = {
    'inventory.scan': 'Scan inventory', 'updates.scan': 'Look for updates', 'apps.upgrade': 'Install app updates',
    'windows.install': 'Install Windows updates', 'notify': 'Message', 'restart.request': 'Restart request',
    'drivers.vendor': 'Driver and BIOS updates',
  };

  // ---------- Remote screen ----------

  let remote = null;
  const onAMac = /Mac/.test(navigator.platform ?? '');

  async function openRemote(d, viewOnly) {
    if (remote) return;
    const r = await api(`devices/${d.id}/remote`, { method: 'POST', body: JSON.stringify({ viewOnly }) });
    const mac = platformOf(d) === 'macos';
    const it = mac ? 'Mac' : 'PC';
    const canvas = $('rv-canvas');
    const ctx = canvas.getContext('2d', { alpha: false });
    const status = (s) => { $('rv-status').textContent = s; };
    $('rv-title').textContent = `${d.hostname}${viewOnly ? ' (view only)' : ''}`;
    status(r.unattended ? 'Connecting…' : `Asking the person at ${d.hostname} to allow it…`);
    canvas.classList.toggle('view-only', viewOnly);
    $('rv-stage').classList.toggle('fit', $('rv-fit').checked);
    document.querySelector('.rv-control').hidden = viewOnly;
    $('rv-cad').hidden = true;
    for (const id of ['rv-paste', 'rv-copy', 'rv-send-file']) $(id).hidden = false;
    $('rv-chat').hidden = false;
    $('rv-monitor').hidden = true;
    $('rv-command-box').hidden = !mac || viewOnly;
    $('rv-command').checked = !onAMac;
    $('rv-paste').textContent = `Paste to ${it}`;
    $('rv-paste').title = `Put the text on your clipboard onto the ${it}'s clipboard`;
    $('rv-copy').textContent = `Copy from ${it}`;
    $('rv-copy').title = `Copy the ${it}'s clipboard text to yours`;
    $('rv-chat-text').placeholder = `Message to the person at the ${it}`;
    $('rv-log').replaceChildren();
    $('remote-dialog').showModal();

    const ws = new WebSocket(`wss://${location.host}/api/admin/remote/${r.sessionId}`);
    ws.binaryType = 'arraybuffer';
    let screen = null;
    let drawing = Promise.resolve();
    remote = { ws, viewOnly, it };
    const stage = $('rv-stage');
    stage.querySelector('.rv-pointer')?.remove();
    // The PC's pointer, drawn here so it moves without waiting for a new picture (agents from 0.13.1).
    const pointer = el('div', { class: 'rv-pointer', hidden: '' });
    pointer.innerHTML = '<svg viewBox="0 0 16 24" width="16" height="24" aria-hidden="true"><path d="M1 1v19l5-5 3.5 7.5 3-1.4L9 13.7h7z" fill="#fff" stroke="#000" stroke-width="1.2" stroke-linejoin="round"/></svg>';
    stage.append(pointer);
    let cursor = null, overCanvas = false;
    canvas.style.cursor = '';
    function placePointer() {
      const show = cursor && cursor.s !== 'none' && (viewOnly || !overCanvas);
      pointer.hidden = !show;
      if (!show) return;
      const c = canvas.getBoundingClientRect(), st = stage.getBoundingClientRect();
      const scale = c.width / canvas.width;
      pointer.style.transform = `translate(${c.left - st.left + stage.scrollLeft + cursor.x * scale}px, ${c.top - st.top + stage.scrollTop + cursor.y * scale}px)`;
    }

    const send = (m) => { if (ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify(m)); };
    // On a Mac, copy, paste and the like use Command, where other keyboards have Ctrl.
    const swapKeys = () => mac && $('rv-command').checked;
    const keyCode = (code) => (!swapKeys() ? code
      : { ControlLeft: 'MetaLeft', ControlRight: 'MetaRight', MetaLeft: 'ControlLeft', MetaRight: 'ControlRight' }[code] ?? code);

    // Version 2: every change from one capture in one message, decoded side by side, then "done" back to the PC
    // so it never gets far ahead of what this browser can show.
    async function drawBatch(buf) {
      const dv = new DataView(buf);
      const frame = dv.getUint32(1, true), count = dv.getUint16(5, true);
      const jobs = [];
      let p = 7;
      try {
        for (let i = 0; i < count && p + 13 <= buf.byteLength; i++) {
          const x = dv.getUint16(p, true), y = dv.getUint16(p + 2, true), w = dv.getUint16(p + 4, true), h = dv.getUint16(p + 6, true);
          const enc = dv.getUint8(p + 8), len = dv.getUint32(p + 9, true);
          const bytes = new Uint8Array(buf, p + 13, Math.min(len, buf.byteLength - p - 13));
          p += 13 + len;
          jobs.push(enc === 1
            ? createImageBitmap(new Blob([bytes], { type: 'image/jpeg' })).then((img) => ({ x, y, img }))
            : new Response(new Blob([bytes]).stream().pipeThrough(new DecompressionStream('deflate-raw'))).arrayBuffer()
              .then((px) => ({ x, y, data: new ImageData(new Uint8ClampedArray(px), w, h) })));
        }
        for (const part of await Promise.allSettled(jobs)) {
          if (part.status !== 'fulfilled') continue;
          const v = part.value;
          if (v.img) { ctx.drawImage(v.img, v.x, v.y); v.img.close(); } else ctx.putImageData(v.data, v.x, v.y);
        }
      } finally {
        send({ t: 'ack', f: frame });
      }
    }

    // Version 3: what moves comes as H.264 video that this browser decodes (WebCodecs). Only the areas that
    // changed are drawn from each picture, so the sharp parts already here stay sharp; exact pixels follow
    // (as version 2 batches) once an area stops changing.
    const videoOk = ('VideoDecoder' in window && window.isSecureContext)
      ? VideoDecoder.isConfigSupported({ codec: 'avc1.4D0033', optimizeForLatency: true }).then((s) => !!s.supported, () => false)
      : Promise.resolve(false);
    let videoOff = false, videoFailures = 0, videoNote = '';
    const askCaps = () => videoOk.then((ok) => send({ t: 'caps', v: ok && !videoOff ? 3 : 2 }));   // again = "a key frame, please"
    let decoder = null, decoderId = '', needKey = true, askedAt = 0;
    const waiting = new Map();   // frame → the areas to draw from it
    let settled = [];

    function videoDone(frame) {
      waiting.delete(frame);
      send({ t: 'ack', f: frame });
      if (!waiting.size) { for (const r of settled) r(); settled = []; }
    }
    function resetVideo(askForKey) {
      if (decoder && decoder.state !== 'closed') { try { decoder.close(); } catch { /* already closed */ } }
      decoder = null; decoderId = ''; needKey = true;
      for (const f of [...waiting.keys()]) videoDone(f);
      if (askForKey && performance.now() - askedAt > 1000) { askedAt = performance.now(); askCaps(); }
    }
    function videoFailed() {
      // Three decoder errors: this browser can't show this PC's video after all, so ask for pictures.
      if (++videoFailures >= 3 && !videoOff) {
        videoOff = true;
        chatNote('Smooth video stopped working in this browser, so the picture now updates in parts.');
      }
      resetVideo(true);
    }
    function videoSettled() {
      if (!waiting.size) return Promise.resolve();
      return Promise.race([new Promise((r) => settled.push(r)), new Promise((r) => setTimeout(r, 500))]);
    }
    function codecOf(data) {
      for (let i = 0; i + 6 < data.length; i++) {
        if (data[i] === 0 && data[i + 1] === 0 && data[i + 2] === 1 && (data[i + 3] & 0x1f) === 7) {
          return `avc1.${[data[i + 4], data[i + 5], data[i + 6]].map((b) => b.toString(16).padStart(2, '0')).join('').toUpperCase()}`;
        }
      }
      return null;
    }
    function showFrame(vf) {
      const job = waiting.get(vf.timestamp);
      try {
        if (job && job.w === canvas.width && job.h === canvas.height) {
          const s = canvas.width / vf.displayWidth >= 1.5 ? 2 : 1;   // big screens come at half size
          for (const [x, y, w, h] of job.areas) ctx.drawImage(vf, x / s, y / s, w / s, h / s, x, y, w, h);
        }
      } finally {
        vf.close();
        if (job) videoDone(vf.timestamp);
      }
    }
    function drawVideo(buf) {
      const dv = new DataView(buf);
      const frame = dv.getUint32(1, true), key = (dv.getUint8(5) & 1) === 1;
      const fw = dv.getUint16(6, true), fh = dv.getUint16(8, true), n = dv.getUint16(10, true);
      const areas = [];
      let p = 12;
      for (let i = 0; i < n && p + 8 <= buf.byteLength; i++, p += 8) {
        areas.push([dv.getUint16(p, true), dv.getUint16(p + 2, true), dv.getUint16(p + 4, true), dv.getUint16(p + 6, true)]);
      }
      const data = new Uint8Array(buf, p);
      try {
        if (key) {
          const codec = codecOf(data) ?? 'avc1.4D0033';
          const id = `${codec}/${fw}x${fh}`;
          if (!decoder || decoder.state === 'closed' || id !== decoderId) {
            resetVideo(false);
            decoder = new VideoDecoder({ output: showFrame, error: videoFailed });
            decoder.configure({
              codec, codedWidth: fw, codedHeight: fh, optimizeForLatency: true,
              // What the PC makes (RemoteVideo.ToNv12), whatever the encoder wrote in the stream.
              colorSpace: { primaries: 'bt709', transfer: 'bt709', matrix: 'bt709', fullRange: false },
            });
            decoderId = id;
          }
          needKey = false;
        }
        if (!decoder || needKey) { send({ t: 'ack', f: frame }); resetVideo(true); return; }
        waiting.set(frame, { areas, w: canvas.width, h: canvas.height });
        decoder.decode(new EncodedVideoChunk({ type: key ? 'key' : 'delta', timestamp: frame, data }));
      } catch {
        if (waiting.has(frame)) videoDone(frame); else send({ t: 'ack', f: frame });
        videoFailed();
      }
    }

    async function drawTile(buf) {
      const dv = new DataView(buf);
      if (dv.getUint8(0) !== 1) return;
      const x = dv.getUint16(1, true), y = dv.getUint16(3, true), w = dv.getUint16(5, true), h = dv.getUint16(7, true);
      const stream = new Blob([new Uint8Array(buf, 9)]).stream().pipeThrough(new DecompressionStream('deflate-raw'));
      const px = new Uint8ClampedArray(await new Response(stream).arrayBuffer());
      if (px.length !== w * h * 4) return;
      for (let i = 0; i < px.length; i += 4) { const b = px[i]; px[i] = px[i + 2]; px[i + 2] = b; px[i + 3] = 255; }   // BGRA → RGBA
      ctx.putImageData(new ImageData(px, w, h), x, y);
    }

    ws.onmessage = (e) => {
      if (typeof e.data === 'string') {
        const m = JSON.parse(e.data);
        if (m.t === 'status') status(m.s);
        if (m.t === 'info') {
          $('rv-cad').hidden = viewOnly || !m.cad;
          for (const id of ['rv-paste', 'rv-copy', 'rv-send-file']) $(id).hidden = !m.extras;
          $('rv-chat').hidden = !m.extras;
          if (m.signin) chatNote('Nobody is signed in (or the PC is locked), so chat, clipboard and files are off. Use Ctrl+Alt+Del to sign in.');
        }
        if (m.t === 'cur') {
          cursor = m;
          if (!viewOnly) canvas.style.cursor = m.s === 'none' ? 'default' : m.s;
          placePointer();
        }
        if (m.t === 'hello') {
          resetVideo(false);
          askCaps();   // video if this browser can decode H.264, else batches, JPEG and our own pointer; older agents ignore it
          screen = m;
          canvas.width = m.w;
          canvas.height = m.h;
          status(m.viewOnly ? 'Connected (view only)' : `Connected. Click the picture to control the ${it}.`);
          const monitors = m.monitors ?? [];
          if (monitors.length > 1) {
            $('rv-monitor').replaceChildren(
              ...monitors.map((mon, i) => el('option', { value: i }, `Screen ${i + 1}${mon.primary ? ' (main)' : ''} · ${mon.w}×${mon.h}`)),
              ...(m.all === false ? [] : [el('option', { value: -1 }, 'All screens')]));
            $('rv-monitor').value = String(m.m);
            $('rv-monitor').hidden = false;
          }
          chatNote(`Connected to ${d.hostname}.`);
          canvas.focus();
        }
        if (m.t === 'video') {
          const note = m.on
            ? `Smooth video is on, made by the ${it}'s ${m.hw ? (mac ? 'video chip' : 'graphics card') : 'processor'}.`
            : `This ${it} can't make video, so the picture updates in parts.`;
          if (note !== videoNote) { videoNote = note; chatNote(note); }
        }
        if (m.t === 'size') {
          resetVideo(false);
          canvas.width = m.w;
          canvas.height = m.h;
          ctx.fillStyle = '#05090F';
          ctx.fillRect(0, 0, m.w, m.h);
          screen = { ...screen, w: m.w, h: m.h };
        }
        if (m.t === 'note' || m.t === 'failed') chatNote(m.s);
        if (m.t === 'chat') chatLine(`${d.hostname}`, m.s, false);
        if (m.t === 'clip') gotClipboard(m.s);
        if (m.t === 'filedone') fileDone(m.id, true, mac ? `Saved on the Mac as ${m.name}, in the DeviceHaven folder in their home folder` : `Saved on the PC as Downloads\\DeviceHaven\\${m.name}`);
        if (m.t === 'fileerror') fileDone(m.id, false, m.message);
        return;
      }
      const data = e.data;
      const kind = new Uint8Array(data, 0, 1)[0];
      // In order; exact pixels wait for the video pictures before them, so an older picture never covers them.
      drawing = drawing.then(() => (kind === 3 ? drawVideo(data) : kind === 2 ? videoSettled().then(() => drawBatch(data)) : drawTile(data))).catch(() => {});
    };
    ws.onclose = (e) => {
      resetVideo(false);
      status(e.reason ? `Ended: ${e.reason}` : 'Session ended');
      chatNote(e.reason ? `Ended: ${e.reason}` : 'Session ended.');
      remote = null;
    };

    // Mouse and keyboard (not in view-only sessions)
    const at = (e) => {
      const rect = canvas.getBoundingClientRect();
      return { x: Math.round((e.clientX - rect.left) * canvas.width / rect.width), y: Math.round((e.clientY - rect.top) * canvas.height / rect.height) };
    };
    let lastMove = 0;
    const handlers = {
      mousemove: (e) => { overCanvas = true; if (viewOnly || !screen) return; const now = performance.now(); if (now - lastMove < 16) return; lastMove = now; send({ t: 'm', ...at(e) }); },
      mouseenter: () => { overCanvas = true; placePointer(); },
      mouseleave: () => { overCanvas = false; placePointer(); },
      mousedown: (e) => { if (viewOnly || !screen) return; canvas.focus(); e.preventDefault(); send({ t: 'b', b: e.button, d: true, ...at(e) }); },
      mouseup: (e) => { if (viewOnly || !screen) return; e.preventDefault(); send({ t: 'b', b: e.button, d: false, ...at(e) }); },
      contextmenu: (e) => e.preventDefault(),
      wheel: (e) => { if (viewOnly || !screen) return; e.preventDefault(); send({ t: 'w', d: Math.sign(e.deltaY) * 120 }); },
      keydown: (e) => { if (viewOnly || !screen) return; e.preventDefault();
        send({ t: 'k', c: keyCode(e.code), d: true });
        // Browsers on a Mac never say that a key was let go while Command is held.
        if (onAMac && e.metaKey && !/^(Meta|Shift|Control|Alt)/.test(e.code)) send({ t: 'k', c: keyCode(e.code), d: false });
      },
      keyup: (e) => { if (viewOnly || !screen) return; e.preventDefault(); send({ t: 'k', c: keyCode(e.code), d: false }); },
    };
    for (const [name, fn] of Object.entries(handlers)) canvas.addEventListener(name, fn, name === 'wheel' ? { passive: false } : undefined);
    stage.addEventListener('scroll', placePointer);
    window.addEventListener('resize', placePointer);
    remote.cleanup = () => {
      for (const [name, fn] of Object.entries(handlers)) canvas.removeEventListener(name, fn);
      stage.removeEventListener('scroll', placePointer);
      window.removeEventListener('resize', placePointer);
      pointer.remove();
      canvas.style.cursor = '';
    };
    remote.send = send;
    remote.placePointer = placePointer;
  }

  function chatLine(who, text, mine) {
    const log = $('rv-log');
    log.append(el('div', { class: `msg ${mine ? 'me' : 'them'}`, title: who }, text));
    log.scrollTop = log.scrollHeight;
  }

  function chatNote(text) {
    const log = $('rv-log');
    log.append(el('div', { class: 'msg note' }, text));
    log.scrollTop = log.scrollHeight;
  }

  // ---------- Clipboard and files during a session ----------

  $('rv-monitor').addEventListener('change', () => remote?.send({ t: 'monitor', i: Number($('rv-monitor').value) }));

  $('rv-paste').addEventListener('click', async () => {
    if (!remote) return;
    let text;
    try { text = await navigator.clipboard.readText(); } catch { showNotice('Your browser didn\'t allow reading the clipboard.'); return; }
    if (!text) { showNotice('Your clipboard has no text.'); return; }
    if (new Blob([JSON.stringify({ t: 'clip', s: text })]).size > 8000) { showNotice('That\'s too much text to paste in one go (about 2,500 characters at most). Send it as a file instead.'); return; }
    remote.send({ t: 'clip', s: text });
    chatNote(remote.it === 'Mac' ? 'Your clipboard text is now on the Mac\'s clipboard. Press Command+V there to paste it.'
      : 'Your clipboard text is now on the PC\'s clipboard. Press Ctrl+V there to paste it.');
    $('rv-canvas').focus();
  });

  $('rv-copy').addEventListener('click', () => { remote?.send({ t: 'clipget' }); });
  $('rv-cad').addEventListener('click', () => { remote?.send({ t: 'cad' }); $('rv-canvas').focus(); });

  async function gotClipboard(text) {
    const it = remote?.it ?? 'PC';
    if (!text) { chatNote(`The ${it}'s clipboard has no text.`); return; }
    try {
      await navigator.clipboard.writeText(text);
      chatNote(`Copied ${text.length.toLocaleString()} characters from the ${it}'s clipboard to yours.`);
    } catch {
      chatNote(`Your browser blocked the copy. Here is the ${it}'s clipboard text:`);
      chatLine(`${it} clipboard`, text, false);
    }
  }

  const sending = new Map();

  $('rv-send-file').addEventListener('click', () => $('rv-file').click());
  $('rv-file').addEventListener('change', async () => {
    const file = $('rv-file').files[0];
    $('rv-file').value = '';
    if (!file || !remote) return;
    if (file.size > 200 * 1048576) { showNotice('Files up to 200 MB can be sent.'); return; }
    const id = Math.random().toString(36).slice(2, 10);
    const note = el('div', { class: 'msg note' }, `Sending ${file.name}… 0%`);
    $('rv-log').append(note);
    sending.set(id, note);
    const ws = remote.ws;
    remote.send({ t: 'file', id, name: file.name, size: file.size });
    // Small pieces (the server only passes short messages from the console), paced so the browser's buffer stays small.
    const piece = 5400;
    for (let at = 0; at < file.size; at += piece) {
      if (!remote || remote.ws !== ws || ws.readyState !== WebSocket.OPEN || !sending.has(id)) return;
      while (ws.bufferedAmount > 1048576) await new Promise((r) => setTimeout(r, 50));
      const bytes = new Uint8Array(await file.slice(at, at + piece).arrayBuffer());
      let bin = '';
      for (let i = 0; i < bytes.length; i++) bin += String.fromCharCode(bytes[i]);
      ws.send(JSON.stringify({ t: 'chunk', id, d: btoa(bin) }));
      if ((at / piece) % 40 === 0) note.textContent = `Sending ${file.name}… ${Math.floor((at / file.size) * 100)}%`;
    }
    note.textContent = `Sending ${file.name}… finishing`;
    remote?.send({ t: 'fileend', id });
  });

  function fileDone(id, ok, text) {
    const note = sending.get(id);
    sending.delete(id);
    if (note) { note.textContent = text; note.classList.toggle('bad', !ok); } else chatNote(text);
  }

  function closeRemote() {
    if (remote) {
      remote.cleanup?.();
      try { remote.ws.close(); } catch { /* already closed */ }
      remote = null;
    }
    $('remote-dialog').close();
  }

  $('rv-end').addEventListener('click', closeRemote);
  $('remote-dialog').addEventListener('cancel', (e) => { e.preventDefault(); });   // Esc goes to the PC, not here
  $('rv-fit').addEventListener('change', () => { $('rv-stage').classList.toggle('fit', $('rv-fit').checked); remote?.placePointer?.(); });
  $('rv-chat').addEventListener('submit', (e) => {
    e.preventDefault();
    const s = $('rv-chat-text').value.trim();
    if (!s || !remote) return;
    remote.send({ t: 'chat', s });
    $('rv-chat-text').value = '';
    chatLine('You', s, true);
  });

  /** Processes, services, event log, apps and scripts for one PC. */
  function remoteTools(d) {
    const out = el('div', { class: 'tools-out' });
    const blocked = d.scriptsAllowed === false;
    const note = blocked
      ? el('div', { class: 'callout warn' }, icon('circle-alert', 'sm'), !isWindowsPc(d) ? 'This computer was installed with --allow-scripts 0, so it refuses scripts and remote tools.' : 'This PC was installed with ALLOWSCRIPTS=0, so it refuses scripts and remote tools. App installs still work.')
      : el('p', { class: 'muted small' }, d.live ? 'Live connection: answers within seconds.' : `Answers at its next check-in (within ${state.settings.checkInSeconds} seconds), or within seconds once its live connection is up.`);

    async function run(body, label, render) {
      out.replaceChildren(el('p', { class: 'muted' }, `${label}: waiting for ${d.hostname}…`));
      const r = await api(`devices/${d.id}/tools`, { method: 'POST', body: JSON.stringify(body) });
      const c = await waitForCommand(r.commandId);
      if (c.status !== 'done') { out.replaceChildren(el('div', { class: 'callout warn' }, c.result ?? 'No answer yet. The PC may be offline.')); return; }
      render(c);
    }

    function table(headers, rows, filterable) {
      const body = el('tbody', {}, ...rows.map((r) => r.row));
      const wrap = el('div', { class: 'table-wrap' }, el('table', {}, el('thead', {}, el('tr', {}, ...headers.map((h) => el('th', {}, h)))), body));
      if (!filterable) return [wrap];
      const search = el('input', { type: 'search', placeholder: 'Filter' });
      search.addEventListener('input', () => {
        const t = search.value.toLowerCase();
        rows.forEach((r) => { r.row.hidden = t && !r.text.toLowerCase().includes(t); });
      });
      return [search, wrap];
    }

    const processes = () => run({ kind: 'system.processes' }, 'Processes', (c) => {
      const list = JSON.parse(c.output || '[]');
      out.replaceChildren(...table(['Process', 'PID', 'Memory', 'CPU time', ''], list.map((p) => ({
        text: `${p.name} ${p.pid}`,
        row: el('tr', {}, el('td', { class: 'name' }, p.name), el('td', {}, p.pid), el('td', {}, bytes(p.memoryBytes)), el('td', {}, `${p.cpuSeconds} s`),
          el('td', {}, el('button', { type: 'button', class: 'btn small danger', onclick: async () => {
            if (!await ask(`Stop ${p.name} on ${d.hostname}?`, `Process ${p.pid}. Unsaved work in it will be lost.`, { ok: 'Stop process', danger: true })) return;
            await run({ kind: 'system.kill', pid: p.pid, name: p.name }, `Stopping ${p.name}`, (k) => { showNotice(k.result); processes(); });
          } }, 'Stop'))),
      })), true));
    });

    const services = () => run({ kind: 'system.services' }, 'Services', (c) => {
      const list = JSON.parse(c.output || '[]');
      const act = (s, action) => el('button', { type: 'button', class: 'btn small', onclick: () =>
        run({ kind: 'system.service', name: s.name, action }, `${action} ${s.displayName}`, (k) => { showNotice(k.result); services(); }) }, action[0].toUpperCase() + action.slice(1));
      out.replaceChildren(...table(['Service', 'Status', 'Start type', ''], list.map((s) => ({
        text: `${s.displayName} ${s.name} ${s.status}`,
        row: el('tr', {}, el('td', { class: 'name', title: s.name }, s.displayName), el('td', { class: s.status === 'Running' ? '' : 'warn-cell' }, s.status), el('td', {}, s.startType),
          el('td', {}, el('div', { class: 'row-actions' }, s.status === 'Running' ? act(s, 'restart') : act(s, 'start'), s.status === 'Running' ? act(s, 'stop') : null))),
      })), true));
    });

    // Linux and Macs have one log, so there's nothing to pick.
    const logSelect = el('select', { class: 'group-select', 'aria-label': 'Event log', hidden: isWindowsPc(d) ? null : '' },
      ...(!isWindowsPc(d) ? ['System'] : ['System', 'Application', 'Setup', 'Microsoft-Windows-Windows Defender/Operational', 'Microsoft-Windows-WindowsUpdateClient/Operational'])
        .map((l) => el('option', { value: l }, l.replace('Microsoft-Windows-', '').replace('/Operational', ''))));
    const events = () => run({ kind: 'system.events', log: logSelect.value, hours: 72, errorsOnly: true }, 'Event log', (c) => {
      const list = JSON.parse(c.output || '[]');
      if (list.length === 0) { out.replaceChildren(el('p', { class: 'muted' }, 'No errors or warnings in the last 3 days.')); return; }
      out.replaceChildren(...table(['When', 'Level', 'Source', 'ID', 'Message'], list.map((e) => ({
        text: `${e.source} ${e.message}`,
        row: el('tr', {}, el('td', {}, new Date(e.at).toLocaleString()), el('td', { class: e.level === 'Error' || e.level === 'Critical' ? 'bad-cell' : 'warn-cell' }, e.level),
          el('td', {}, e.source), el('td', {}, e.eventId), el('td', {}, e.message)),
      })), true));
    });

    // Apps from the catalog, and saved scripts
    const appSelect = el('select', { class: 'group-select', 'aria-label': 'App' }, el('option', { value: '' }, 'Choose an app…'));
    const scriptSelect = el('select', { class: 'group-select', 'aria-label': 'Script' }, el('option', { value: '' }, 'Choose a script…'));
    Promise.all([api('catalog'), api('scripts'), loadLibrary()]).then(([cat, scripts, library]) => {
      appSelect.append(...cat.apps.filter((a) => isMacApp(a.id) === (platformOf(d) === 'macos')).map((a) => el('option', { value: a.id }, a.name)));
      if (scripts.length) scriptSelect.append(el('optgroup', { label: 'My scripts' }, ...scripts.map((s) => el('option', { value: s.id }, s.name))));
      const cats = [...new Set(library.map((x) => x.category))];
      scriptSelect.append(...cats.map((c) => el('optgroup', { label: `Ready-made: ${c}` },
        ...library.filter((x) => x.category === c).map((x) => el('option', { value: `lib:${x.id}` }, x.title)))));
    }).catch(() => {});
    const appJob = async (uninstall) => {
      if (!appSelect.value) { showNotice('Choose an app first (add apps on the Apps page).'); return; }
      await api('catalog/jobs', { method: 'POST', body: JSON.stringify({ appIds: [appSelect.value], deviceIds: [d.id], uninstall }) });
      showNotice(`${uninstall ? 'Removing' : 'Installing'} ${appSelect.selectedOptions[0].textContent} on ${d.hostname}.`);
    };
    const runScript = async () => {
      if (!scriptSelect.value) { showNotice('Choose a script first.'); return; }
      const name = scriptSelect.selectedOptions[0].textContent;
      if (!await ask(`Run "${name}" on ${d.hostname}?`, 'It runs as SYSTEM, with full control of the PC.', { ok: 'Run now' })) return;
      out.replaceChildren(el('p', { class: 'muted' }, `Running ${name} on ${d.hostname}…`));
      const lib = scriptSelect.value.startsWith('lib:') ? state.library.find((x) => `lib:${x.id}` === scriptSelect.value) : null;
      const r = await api('scripts/run', { method: 'POST', body: JSON.stringify(lib
        ? { name: lib.title, body: lib.body, timeoutSeconds: lib.timeoutSeconds, deviceIds: [d.id] }
        : { scriptId: Number(scriptSelect.value), deviceIds: [d.id] }) });
      const c = await waitForCommand(r.jobs[0].commandId, null, 65 * 60 * 1000);
      out.replaceChildren(el('p', {}, el('span', { class: `pill ${c.status === 'done' ? 'approved' : 'failed'}` }, `${name}: ${c.result ?? c.status}`)),
        el('pre', { class: 'output' }, c.output || '(no output)'));
    };

    return [
      el('div', {}, el('h2', {}, 'Remote tools'), note),
      el('div', { class: 'tools-bar' },
        el('button', { type: 'button', class: 'btn small', disabled: blocked ? '' : null, onclick: processes }, 'Processes'),
        el('button', { type: 'button', class: 'btn small', disabled: blocked ? '' : null, onclick: services }, 'Services'),
        logSelect,
        el('button', { type: 'button', class: 'btn small', disabled: blocked ? '' : null, onclick: events }, !isWindowsPc(d) ? 'System log' : 'Event log')),
      el('div', { class: 'tools-bar' }, ...(platformOf(d) === 'linux' ? [] : [appSelect,
        el('button', { type: 'button', class: 'btn small', onclick: () => appJob(false) }, 'Install'),
        el('button', { type: 'button', class: 'btn small', onclick: () => appJob(true) }, 'Remove')]),
        scriptSelect,
        el('button', { type: 'button', class: 'btn small', disabled: blocked ? '' : null, onclick: runScript }, 'Run script')),
      out,
    ];
  }

  // ---------- Live PowerShell and files ----------
  // One session per PC page. Its panel is kept while you stay on the PC, so the output and folder survive a refresh.

  let live = null;

  function closeLive() {
    if (!live) return;
    const l = live;
    live = null;
    try { l.ws?.close(); } catch { /* already closed */ }
  }

  function livePanel(d) {
    if (live?.id === d.id) return live.node;
    closeLive();
    live = createLive(d);
    return live.node;
  }

  function createLive(d) {
    // Linux computers and Macs get bash as root, Windows PCs PowerShell as SYSTEM.
    const lin = !isWindowsPc(d);
    const sh = lin ? 'Bash' : 'PowerShell', who = lin ? 'root' : 'SYSTEM', ps = (cwd = '') => lin ? `${cwd || '~'} #` : `PS ${cwd}>`;
    const l = { id: d.id, hostname: d.hostname, ws: null, busy: false, cwd: '', nextId: 1, pending: new Map(), downloads: new Map(), history: [], at: 0, path: null, listing: null };
    const status = el('span', { class: 'conn off' }, 'Not connected');
    const connectBtn = el('button', { type: 'button', class: 'btn primary', onclick: () => connect() }, icon('square-terminal'), 'Connect');
    const endBtn = el('button', { type: 'button', class: 'btn', hidden: '', onclick: () => { try { l.ws?.close(); } catch { /* closed */ } } }, 'Disconnect');

    // The shell
    const out = el('div', { class: 'term-out', tabindex: '0', 'aria-live': 'polite', 'aria-label': `${sh} output` });
    const prompt = el('span', { class: 'term-prompt' }, ps());
    const input = el('textarea', { rows: '1', spellcheck: 'false', autocomplete: 'off', 'aria-label': `${sh} command`, disabled: '', placeholder: 'Connect to type commands' });
    const stopBtn = el('button', { type: 'button', class: 'btn small', disabled: '', title: `Stop the running command (Ctrl+C). Starts a fresh ${sh}.`, onclick: () => stop() }, icon('x'), 'Stop');
    const term = el('div', { class: 'term' }, out, el('form', { class: 'term-in', onsubmit: (e) => { e.preventDefault(); run(); } }, prompt, input));
    const termPane = el('div', { class: 'live-pane' },
      el('div', { class: 'live-tools' }, el('span', { class: 'muted small' }, 'Enter runs it. Shift+Enter adds a line. Up and down go through earlier commands.'), el('span', { class: 'grow' }), stopBtn,
        el('button', { type: 'button', class: 'btn small', onclick: () => out.replaceChildren() }, 'Clear')),
      term);

    // Files
    const pathBox = el('input', { type: 'text', spellcheck: 'false', 'aria-label': 'Folder', placeholder: platformOf(d) === 'macos' ? '/Users' : lin ? '/home' : 'C:\\Users' });
    const fileRows = el('tbody');
    const fileTable = el('div', { class: 'table-wrap bordered files' }, el('table', {}, el('thead', {}, el('tr', {}, el('th', {}, 'Name'), el('th', {}, 'Size'), el('th', {}, 'Modified'), el('th', {}, ''))), fileRows));
    const transfers = el('div', { class: 'transfers' });
    const upload = el('input', { type: 'file', multiple: '', hidden: '' });
    const filesNote = el('p', { class: 'muted small' });
    const filesPane = el('div', { class: 'live-pane', hidden: '' },
      el('div', { class: 'live-tools' },
        el('button', { type: 'button', class: 'btn small icon', title: lin ? 'Top folder (/)' : 'Drives', 'aria-label': lin ? 'Top folder' : 'Drives', onclick: () => list('') }, icon('hard-drive')),
        el('button', { type: 'button', class: 'btn small icon', title: 'Up a folder', 'aria-label': 'Up a folder', onclick: () => list(l.listing?.parent ?? '') }, icon('arrow-left')),
        el('form', { class: 'grow path-form', onsubmit: (e) => { e.preventDefault(); list(pathBox.value.trim()); } }, pathBox),
        el('button', { type: 'button', class: 'btn small icon', title: 'Refresh', 'aria-label': 'Refresh', onclick: () => list(l.path ?? '') }, icon('refresh-cw')),
        el('button', { type: 'button', class: 'btn small', onclick: () => newFolder() }, icon('plus'), 'New folder'),
        el('button', { type: 'button', class: 'btn small primary', onclick: () => { if (!l.path) { toast('Open a folder first.'); return; } upload.click(); } }, icon('upload'), 'Upload'),
        upload),
      transfers, fileTable, filesNote);
    upload.addEventListener('change', () => { const files = [...upload.files]; upload.value = ''; sendFiles(files); });
    filesPane.addEventListener('dragover', (e) => { if (l.path && e.dataTransfer?.types.includes('Files')) { e.preventDefault(); filesPane.classList.add('drop'); } });
    filesPane.addEventListener('dragleave', () => filesPane.classList.remove('drop'));
    filesPane.addEventListener('drop', (e) => { e.preventDefault(); filesPane.classList.remove('drop'); if (l.path) sendFiles([...e.dataTransfer.files]); });

    const tabs = el('div', { class: 'tabs', role: 'tablist' },
      el('button', { type: 'button', role: 'tab', 'aria-selected': 'true', 'data-pane': 'term', onclick: () => pick('term') }, icon('square-terminal', 'sm'), sh),
      el('button', { type: 'button', role: 'tab', 'aria-selected': 'false', 'data-pane': 'files', onclick: () => pick('files') }, icon('hard-drive', 'sm'), 'Files'));
    function pick(pane) {
      tabs.querySelectorAll('button').forEach((b) => b.setAttribute('aria-selected', String(b.dataset.pane === pane)));
      termPane.hidden = pane !== 'term';
      filesPane.hidden = pane !== 'files';
      if (pane === 'files' && l.ws?.readyState === WebSocket.OPEN && l.path === null) list('');
      if (pane === 'term' && !input.disabled) input.focus();
    }

    const blocked = d.scriptsAllowed === false;
    const intro = el('div', { class: 'empty-state live-intro' }, icon('square-terminal'),
      el('strong', {}, blocked ? `Switched off on this ${lin ? 'computer' : 'PC'}` : `${sh} and files on ${d.hostname}`),
      el('span', {}, blocked ? (lin ? 'It was installed with --allow-scripts 0, so it refuses the shell and file access.' : 'It was installed with ALLOWSCRIPTS=0, so it refuses PowerShell and file access.')
        : `Runs as ${who}, like scripts. Nobody at the ${lin ? 'computer' : 'PC'} is asked, and every command and file is recorded in the audit log.`),
      blocked ? null : connectBtn);
    const body = el('div', { class: 'live-body', hidden: '' }, tabs, termPane, filesPane);
    l.node = el('div', { class: 'card live' },
      el('div', { class: 'card-head' }, el('div', {}, el('h2', {}, `${sh} and files`), el('p', { class: 'muted small' }, `A live session through this server. The ${lin ? 'computer' : 'PC'} opens no ports.`)),
        el('div', { class: 'row-actions' }, status, endBtn)),
      intro, body);
    l.pick = pick;
    l.ps = ps;
    l.connect = () => { if (!l.ws || l.ws.readyState > WebSocket.OPEN) { if (intro.isConnected) connect(); else reconnect(); } };

    function setStatus(text, cls) { status.textContent = text; status.className = `conn ${cls}`; }
    function line(text, cls = '') {
      const near = out.scrollHeight - out.scrollTop - out.clientHeight < 40;
      out.append(el('div', { class: `term-line ${cls}` }, text));
      while (out.childElementCount > 3000) out.firstElementChild.remove();
      if (near) out.scrollTop = out.scrollHeight;
    }
    function setBusy(busy) {
      l.busy = busy;
      stopBtn.disabled = !busy;
      prompt.textContent = busy ? 'Running…' : ps(l.cwd);
      prompt.classList.toggle('busy', busy);
    }
    function send(m) { if (l.ws?.readyState === WebSocket.OPEN) l.ws.send(JSON.stringify(m)); }
    function call(m) {
      const id = l.nextId++;
      return new Promise((resolve, reject) => { l.pending.set(id, { resolve, reject }); send({ ...m, id }); });
    }

    async function connect() {
      connectBtn.disabled = true;
      setStatus('Connecting…', 'wait');
      let r;
      try { r = await api(`devices/${d.id}/shell`, { method: 'POST' }); } catch { connectBtn.disabled = false; setStatus('Not connected', 'off'); return; }
      const ws = new WebSocket(`wss://${location.host}/api/admin/remote/${r.sessionId}`);
      ws.binaryType = 'arraybuffer';
      l.ws = ws;
      ws.onmessage = (e) => {
        if (live !== l) return;
        if (typeof e.data !== 'string') { gotChunk(e.data); return; }
        const m = JSON.parse(e.data);
        switch (m.t) {
          case 'status': setStatus(m.s === 'Connected' ? `Starting ${sh}…` : m.s, 'wait'); break;
          case 'ready':
            if (intro.isConnected) { intro.remove(); body.hidden = false; endBtn.hidden = false; line(`Connected to ${d.hostname} as ${who}.`, 'note'); }
            setStatus('Connected', 'on');
            l.cwd = m.cwd;
            input.disabled = false;
            input.placeholder = '';
            setBusy(false);
            if (!termPane.hidden) input.focus();
            if (!filesPane.hidden && l.path === null) list('');
            break;
          case 'out': for (const t of m.s.split('\n')) line(t, m.err ? 'err' : ''); break;
          case 'note': line(m.s, 'note'); break;
          case 'ls': l.pending.get(m.id)?.resolve(m); l.pending.delete(m.id); break;
          case 'done': l.pending.get(m.id)?.resolve(m); l.pending.delete(m.id); break;
          case 'err':
            if (l.downloads.has(m.id)) { finishDownload(m.id, m.s); break; }
            if (l.pending.has(m.id)) { l.pending.get(m.id).reject(new Error(m.s)); l.pending.delete(m.id); } else toast(m.s, 'error');
            break;
          case 'file': startDownload(m); break;
          case 'fileend': finishDownload(m.id); break;
          default: break;
        }
      };
      ws.onclose = (e) => {
        if (live !== l) return;
        for (const p of l.pending.values()) p.reject(new Error('The session ended.'));
        l.pending.clear();
        for (const id of [...l.downloads.keys()]) finishDownload(id, 'The session ended.');
        input.disabled = true;
        setBusy(false);
        prompt.textContent = ps();
        endBtn.hidden = true;
        setStatus('Not connected', 'off');
        if (intro.isConnected) { connectBtn.disabled = false; toast(e.reason || 'The PC didn\'t connect.', 'error'); return; }
        line(e.reason && e.reason !== 'Session ended' ? `Ended: ${e.reason}` : 'Session ended.', 'note');
        body.querySelector('.live-again')?.remove();
        termPane.prepend(el('div', { class: 'callout live-again' }, icon('info', 'sm'), el('span', { class: 'grow' }, 'The session has ended.'),
          el('button', { type: 'button', class: 'btn small', onclick: (ev) => { ev.currentTarget.closest('.live-again').remove(); reconnect(); } }, 'Connect again')));
      };
    }
    async function reconnect() { l.path = null; await connect(); }

    // ----- PowerShell -----
    function run() {
      const text = input.value.replace(/\s+$/, '');
      if (!text || input.disabled) return;
      if (l.busy) { toast('Wait for the running command to finish, or choose Stop.'); return; }
      line(`${l.ps(l.cwd)} ${text}`, 'echo');
      if (l.history[l.history.length - 1] !== text) l.history.push(text);
      l.at = l.history.length;
      input.value = '';
      fit();
      setBusy(true);
      send({ t: 'cmd', s: text });
    }
    function stop() { if (l.busy) { send({ t: 'stop' }); line('^C', 'echo'); } }
    function fit() { input.rows = Math.min(8, Math.max(1, input.value.split('\n').length)); }
    input.addEventListener('input', fit);
    input.addEventListener('keydown', (e) => {
      if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); run(); return; }
      if (e.key === 'c' && e.ctrlKey && l.busy && input.selectionStart === input.selectionEnd) { e.preventDefault(); stop(); return; }
      const first = !input.value.slice(0, input.selectionStart).includes('\n');
      const last = !input.value.slice(input.selectionEnd).includes('\n');
      if (e.key === 'ArrowUp' && first && l.at > 0) { e.preventDefault(); input.value = l.history[--l.at]; fit(); }
      if (e.key === 'ArrowDown' && last && l.at < l.history.length) { e.preventDefault(); l.at++; input.value = l.history[l.at] ?? ''; fit(); }
    });
    out.addEventListener('click', () => { if (!window.getSelection()?.toString()) input.focus(); });

    // ----- Files -----
    const sizeText = (n) => (n == null ? '' : n < 1024 ? `${n} B` : n < 1048576 ? `${(n / 1024).toFixed(n < 10240 ? 1 : 0)} KB` : bytes(n));
    const join = (folder, name) => `${folder.replace(/[\\/]+$/, '')}\\${name}`;

    async function list(path) {
      let r;
      try { r = await call({ t: 'ls', path }); } catch (err) { toast(err.message, 'error'); return; }
      l.path = r.path;
      l.listing = r;
      pathBox.value = r.path;
      pathBox.placeholder = r.path ? '' : 'Drives';
      filesNote.textContent = r.truncated ? `Showing the first ${r.entries.length.toLocaleString()} items.` : '';
      const drives = !r.path;
      fileTable.querySelector('thead tr').replaceChildren(...(drives ? ['Drive', 'Size', 'Free', ''] : ['Name', 'Size', 'Modified', '']).map((h) => el('th', {}, h)));
      fileRows.replaceChildren(...r.entries.map((f) => {
        const full = drives ? f.n : join(r.path, f.n);
        const row = el('tr', { class: f.h ? 'hidden-file' : '' },
          el('td', {}, el('span', { class: 'file-name' }, icon(drives ? 'hard-drive' : f.d ? 'folder' : 'file', 'sm'), drives && f.label ? `${f.n} (${f.label})` : f.n)),
          el('td', {}, f.d && !drives ? '' : sizeText(f.s)),
          el('td', {}, drives ? sizeText(f.free) : f.m ? new Date(f.m).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' }) : ''),
          el('td', { class: 'actions-cell' }, drives ? null : moreMenu([
            f.d ? { label: 'Open', icon: 'chevron-right', onclick: () => list(full) } : { label: 'Download', icon: 'download', onclick: () => download(full, f.s) },
            { label: 'Rename', icon: 'pencil', onclick: () => rename(full, f.n) },
            '-',
            { label: 'Delete', icon: 'trash-2', danger: true, onclick: () => remove(full, f) },
          ], `Actions for ${f.n}`)));
        return clickableRow(row, () => (f.d ? list(full) : download(full, f.s)));
      }));
      if (!r.entries.length) fileRows.replaceChildren(el('tr', {}, el('td', { colspan: 4, class: 'muted' }, drives ? 'No drives reported.' : 'This folder is empty.')));
    }

    async function newFolder() {
      if (!l.path) { toast('Open a drive or folder first.'); return; }
      const name = await askText('New folder', 'Name of the new folder', 'New folder');
      if (!name) return;
      try { await call({ t: 'mkdir', path: join(l.path, name) }); toast(`Made ${name}.`, 'ok'); list(l.path); } catch (err) { toast(err.message, 'error'); }
    }
    async function rename(full, name) {
      const to = await askText(`Rename ${name}`, 'New name', name);
      if (!to || to === name) return;
      try { await call({ t: 'ren', path: full, name: to }); list(l.path); } catch (err) { toast(err.message, 'error'); }
    }
    async function remove(full, f) {
      if (!await ask(`Delete ${f.n}?`, f.d ? 'The folder and everything in it is deleted from the PC. It doesn\'t go to the Recycle Bin.' : 'It\'s deleted from the PC. It doesn\'t go to the Recycle Bin.', { ok: 'Delete', danger: true })) return;
      try { await call({ t: 'del', path: full }); toast(`Deleted ${f.n}.`, 'ok'); list(l.path); } catch (err) { toast(err.message, 'error'); }
    }

    function transferRow(name, verb) {
      const bar = el('progress', { max: '1', value: '0' });
      const text = el('span', { class: 'small muted' }, `${verb}…`);
      const row = el('div', { class: 'transfer' }, icon(verb === 'Uploading' ? 'upload' : 'download', 'sm'), el('span', { class: 'grow' }, el('strong', {}, name), ' ', text), bar);
      transfers.append(row);
      return { row, bar, text };
    }

    function download(path, size) {
      const id = l.nextId++;
      const name = path.split('\\').pop();
      l.downloads.set(id, { name, size: size ?? 0, parts: [], got: 0, ui: transferRow(name, 'Downloading') });
      send({ t: 'get', id, path });
    }
    function startDownload(m) { const dl = l.downloads.get(m.id); if (dl) { dl.size = m.size; dl.name = m.name; } }
    function gotChunk(buf) {
      const view = new DataView(buf);
      if (view.getUint8(0) !== 2) return;
      const dl = l.downloads.get(view.getUint32(1, true));
      if (!dl) return;
      dl.parts.push(new Uint8Array(buf, 5));
      dl.got += buf.byteLength - 5;
      dl.ui.bar.value = dl.size ? dl.got / dl.size : 0;
      dl.ui.text.textContent = `${sizeText(dl.got)} of ${sizeText(dl.size)}`;
    }
    function finishDownload(id, error) {
      const dl = l.downloads.get(id);
      if (!dl) return;
      l.downloads.delete(id);
      dl.ui.row.remove();
      if (error) { toast(`${dl.name} couldn't be downloaded: ${error}`, 'error'); return; }
      const url = URL.createObjectURL(new Blob(dl.parts));
      el('a', { href: url, download: dl.name }).click();
      setTimeout(() => URL.revokeObjectURL(url), 30000);
    }

    async function sendFiles(files) {
      for (const file of files) {
        if (file.size > 2 * 1073741824) { toast(`${file.name} is bigger than 2 GB.`, 'error'); continue; }
        const exists = l.listing?.entries.some((e) => e.n.toLowerCase() === file.name.toLowerCase());
        if (exists && !await ask(`Replace ${file.name}?`, `There's already a ${file.name} in ${l.path}.`, { ok: 'Replace', danger: true })) continue;
        const folder = l.path;
        const id = l.nextId++;
        const ui = transferRow(file.name, 'Uploading');
        const finished = new Promise((resolve, reject) => l.pending.set(id, { resolve, reject }));
        send({ t: 'put', id, path: folder, name: file.name, size: file.size, overwrite: !!exists });
        const piece = 5400;
        try {
          for (let at = 0; at < file.size; at += piece) {
            if (!l.ws || l.ws.readyState !== WebSocket.OPEN || !l.pending.has(id)) break;
            while (l.ws.bufferedAmount > 1048576) await new Promise((r) => setTimeout(r, 40));
            const part = new Uint8Array(await file.slice(at, at + piece).arrayBuffer());
            let bin = '';
            for (let i = 0; i < part.length; i++) bin += String.fromCharCode(part[i]);
            l.ws.send(JSON.stringify({ t: 'chunk', id, d: btoa(bin) }));
            if ((at / piece) % 20 === 0) { ui.bar.value = at / file.size; ui.text.textContent = `${sizeText(at)} of ${sizeText(file.size)}`; }
          }
          send({ t: 'putend', id });
          await finished;
          toast(`Uploaded ${file.name}.`, 'ok');
        } catch (err) {
          toast(`${file.name} wasn't uploaded: ${err.message}`, 'error');
        } finally {
          l.pending.delete(id);
          ui.row.remove();
        }
        if (l.path === folder) list(folder);
      }
    }

    return l;
  }

  /** Asks for a short piece of text (a folder name, a new name) in the confirm box. */
  function askText(title, label, value = '') {
    const box = el('input', { type: 'text', value, spellcheck: 'false', 'aria-label': label });
    const done = ask(title, '', { ok: 'Save' });
    $('cf-text').replaceWith(el('div', { id: 'cf-text' }, el('label', {}, label, box)));
    setTimeout(() => { box.focus(); box.select(); }, 30);
    box.addEventListener('keydown', (e) => { if (e.key === 'Enter') { e.preventDefault(); $('cf-ok').click(); } });
    return done.then((ok) => {
      $('cf-text').replaceWith(el('p', { id: 'cf-text' }));
      return ok ? box.value.trim() : null;
    });
  }

  // ---------- Asset details ----------

  const assetOf = (id) => state.assets?.get(id) ?? null;
  const dateText = (iso) => (iso ? new Date(`${iso}T12:00:00`).toLocaleDateString([], { dateStyle: 'medium' }) : null);
  function warrantyState(a) {
    if (!a?.warrantyEnds) return null;
    const days = Math.ceil((new Date(`${a.warrantyEnds}T23:59:59`) - Date.now()) / 86400000);
    if (days < 0) return { cls: 'failed', text: 'Warranty expired' };
    if (days <= 90) return { cls: 'warn', text: `Warranty ends in ${plural(days, 'day')}` };
    return { cls: 'ok', text: 'Under warranty' };
  }

  let editingAsset = null;
  function editAsset(d) {
    const a = assetOf(d.id) ?? {};
    editingAsset = d;
    $('as-tag').value = a.assetTag ?? '';
    $('as-user').value = a.assignedTo ?? '';
    $('as-location').value = a.location ?? '';
    $('as-supplier').value = a.supplier ?? '';
    $('as-bought').value = a.purchaseDate ?? '';
    $('as-price').value = a.purchasePrice ?? '';
    $('as-warranty').value = a.warrantyEnds ?? '';
    $('as-tags').value = (a.tags ?? []).join(', ');
    $('as-notes').value = a.notes ?? '';
    openDrawer($('asset-form'), `Asset details: ${d.hostname}`, { onClose: () => { editingAsset = null; } });
  }

  $('asset-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    if (!editingAsset) return;
    const v = (id) => $(id).value.trim() || null;
    const body = {
      assetTag: v('as-tag'), assignedTo: v('as-user'), location: v('as-location'), supplier: v('as-supplier'),
      purchaseDate: v('as-bought'), warrantyEnds: v('as-warranty'),
      purchasePrice: $('as-price').value === '' ? null : Number($('as-price').value),
      tags: $('as-tags').value.split(',').map((t) => t.trim()).filter(Boolean), notes: v('as-notes'),
    };
    const saved = await api(`devices/${editingAsset.id}/asset`, { method: 'PUT', body: JSON.stringify(body) });
    state.assets ??= new Map();
    state.assets.set(editingAsset.id, saved);
    const id = editingAsset.id;
    toast('Asset details saved.', 'ok');
    closeDrawer();
    renderDevices();
    if (pageDevice === id && !$('view-device').hidden) renderDevicePage(id);
  });

  function assetCard(d) {
    const a = assetOf(d.id);
    const admin = canAct();
    const edit = admin ? el('button', { type: 'button', class: 'btn small', onclick: () => editAsset(d) }, icon('pencil'), a ? 'Edit' : 'Add details') : null;
    if (!a) {
      return el('div', { class: 'card' }, el('div', { class: 'card-head' }, el('div', {}, el('h2', {}, 'Asset'), el('p', { class: 'muted small' }, 'Who has it, where it is, and its warranty.')), edit),
        el('p', { class: 'empty' }, 'No details yet.'));
    }
    const w = warrantyState(a);
    const row = (label, value) => (value == null || value === '' ? null : [el('span', {}, label), el('span', {}, value)]);
    const rows = [
      row('Asset tag', a.assetTag), row('Assigned to', a.assignedTo), row('Location', a.location),
      row('Purchased', dateText(a.purchaseDate)), row('Price', a.purchasePrice != null ? Number(a.purchasePrice).toLocaleString([], { minimumFractionDigits: 2, maximumFractionDigits: 2 }) : null),
      row('Supplier', a.supplier),
      row('Warranty ends', a.warrantyEnds ? el('span', {}, dateText(a.warrantyEnds), ' ', el('span', { class: `pill ${w.cls}` }, w.text)) : null),
      row('Tags', a.tags?.length ? el('span', { class: 'chips static' }, ...a.tags.map((t) => el('span', { class: 'pill' }, t))) : null),
    ].filter(Boolean).flat();
    return el('div', { class: 'card' },
      el('div', { class: 'card-head' }, el('div', {}, el('h2', {}, 'Asset'), el('p', { class: 'muted small' }, `Updated ${ago(a.updatedAt).toLowerCase()} by ${a.updatedBy}`)), edit),
      el('div', { class: 'card-foot d-section' }, el('div', { class: 'kv-list' }, ...rows), a.notes ? el('p', { class: 'asset-notes' }, a.notes) : null));
  }

  // ---------- Charts ----------
  // Small line charts drawn as SVG: one measure each (no second axis), a recessive grid,
  // and a crosshair with a tooltip. Colours: --chart-1 teal, --chart-2 orange.

  const rateText = (bps, axis = false) => {
    const bits = bps * 8;
    if (axis) return bits >= 1e9 ? `${+(bits / 1e9).toFixed(1)} Gb/s` : bits >= 1e6 ? `${+(bits / 1e6).toFixed(1)} Mb/s` : bits >= 1e3 ? `${Math.round(bits / 1e3)} kb/s` : `${Math.round(bits)} b/s`;
    if (bits >= 1e9) return `${(bits / 1e9).toFixed(1)} Gbit/s`;
    if (bits >= 1e6) return `${(bits / 1e6).toFixed(bits >= 1e8 ? 0 : 1)} Mbit/s`;
    if (bits >= 1e3) return `${Math.round(bits / 1e3)} kbit/s`;
    return `${Math.round(bits)} bit/s`;
  };

  function svgEl(tag, attrs = {}) {
    const n = document.createElementNS(SVGNS, tag);
    for (const [k, v] of Object.entries(attrs)) n.setAttribute(k, v);
    return n;
  }

  /** A line chart. series: [{ name, cls, values }], times: Date[], max: fixed top (e.g. 100) or null to fit. */
  function lineChart({ title, series, times, max = null, format, area = true }) {
    const W = 640, H = 200, L = 58, R = 14, T = 12, B = 26;
    const all = series.flatMap((s) => s.values).filter((v) => v != null);
    let top = max ?? Math.max(1, ...all) * 1.15;
    if (max == null) { const mag = 10 ** Math.floor(Math.log10(top)); top = Math.ceil(top / mag) * mag; }
    const t0 = times[0].getTime(), t1 = times[times.length - 1].getTime();
    const x = (t) => L + (t1 === t0 ? (W - L - R) / 2 : ((t.getTime() - t0) / (t1 - t0)) * (W - L - R));
    const y = (v) => T + (1 - v / top) * (H - T - B);
    const svg = svgEl('svg', { viewBox: `0 0 ${W} ${H}`, class: 'chart', role: 'img', 'aria-label': title });
    for (let i = 0; i <= 4; i++) {
      const v = (top / 4) * i;
      svg.append(svgEl('line', { x1: L, x2: W - R, y1: y(v), y2: y(v), class: i === 0 ? 'axis' : 'grid' }));
      const label = svgEl('text', { x: L - 8, y: y(v) + 4, class: 'tick', 'text-anchor': 'end' });
      label.textContent = format(v, true);
      svg.append(label);
    }
    const span = t1 - t0;
    const fmt = span > 2 * 86400000 ? { month: 'short', day: 'numeric' } : { hour: 'numeric', minute: '2-digit' };
    for (let i = 0; i <= 4; i++) {
      const t = new Date(t0 + (span * i) / 4);
      const label = svgEl('text', { x: x(t), y: H - 6, class: 'tick', 'text-anchor': i === 0 ? 'start' : i === 4 ? 'end' : 'middle' });
      label.textContent = t.toLocaleString([], fmt);
      svg.append(label);
    }
    const gapMs = Math.max(...times.slice(1).map((t, i) => t - times[i]), 0) > 0
      ? Math.min(...times.slice(1).map((t, i) => t - times[i]).filter((d) => d > 0)) * 3 : Infinity;
    for (const s of series) {
      // Gaps (a PC switched off) break the line instead of drawing across them.
      let d = '', fill = '', run = [];
      const flush = () => {
        if (run.length === 0) return;
        d += run.map(([px, py], i) => `${i ? 'L' : 'M'}${px.toFixed(1)},${py.toFixed(1)}`).join('');
        if (area) fill += `M${run[0][0].toFixed(1)},${y(0)}` + run.map(([px, py]) => `L${px.toFixed(1)},${py.toFixed(1)}`).join('') + `L${run[run.length - 1][0].toFixed(1)},${y(0)}Z`;
        run = [];
      };
      s.values.forEach((v, i) => {
        if (v == null) { flush(); return; }
        if (i > 0 && times[i] - times[i - 1] > gapMs) flush();
        run.push([x(times[i]), y(Math.min(v, top))]);
      });
      flush();
      if (area && series.length === 1) svg.append(svgEl('path', { d: fill, class: `area ${s.cls}` }));
      svg.append(svgEl('path', { d, class: `line ${s.cls}` }));
    }
    // Direct labels at the end of each line when there's more than one.
    if (series.length > 1) {
      series.forEach((s) => {
        const last = [...s.values].reverse().find((v) => v != null);
        if (last == null) return;
        const label = svgEl('text', { x: W - R - 2, y: y(Math.min(last, top)) - 6, class: 'direct', 'text-anchor': 'end' });
        label.textContent = s.name;
        svg.append(label);
      });
    }
    // Crosshair and tooltip.
    const cross = svgEl('line', { y1: T, y2: H - B, class: 'cross', visibility: 'hidden' });
    const dots = series.map((s) => svgEl('circle', { r: 4, class: `dot ${s.cls}`, visibility: 'hidden' }));
    svg.append(cross, ...dots);
    const tip = el('div', { class: 'chart-tip', hidden: '' });
    const hit = svgEl('rect', { x: L, y: T, width: W - L - R, height: H - T - B, class: 'hit' });
    svg.append(hit);
    const move = (e) => {
      const box = svg.getBoundingClientRect();
      const px = ((e.clientX - box.left) / box.width) * W;
      let best = 0;
      times.forEach((t, i) => { if (Math.abs(x(t) - px) < Math.abs(x(times[best]) - px)) best = i; });
      const cx = x(times[best]);
      cross.setAttribute('x1', cx); cross.setAttribute('x2', cx); cross.setAttribute('visibility', 'visible');
      series.forEach((s, i) => {
        const v = s.values[best];
        dots[i].setAttribute('visibility', v == null ? 'hidden' : 'visible');
        if (v != null) { dots[i].setAttribute('cx', cx); dots[i].setAttribute('cy', y(Math.min(v, top))); }
      });
      tip.replaceChildren(el('strong', {}, times[best].toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' })),
        ...series.map((s) => el('div', { class: 'tip-row' }, el('span', { class: `swatch ${s.cls}` }), series.length > 1 ? `${s.name}: ` : '',
          s.values[best] == null ? 'No data' : format(s.values[best]), s.extra ? s.extra(best) : null)));
      tip.hidden = false;
      const left = (cx / W) * box.width;
      tip.style.left = `${Math.min(Math.max(left + 12, 0), box.width - 190)}px`;
      tip.style.top = '8px';
    };
    hit.addEventListener('pointermove', move);
    hit.addEventListener('pointerleave', () => { tip.hidden = true; cross.setAttribute('visibility', 'hidden'); dots.forEach((d) => d.setAttribute('visibility', 'hidden')); });
    const legend = series.length > 1 ? el('div', { class: 'legend' }, ...series.map((s) => el('span', {}, el('span', { class: `swatch ${s.cls}` }), s.name))) : null;
    return el('div', { class: 'card chart-card' }, el('div', { class: 'card-head' }, el('h2', {}, title), legend), el('div', { class: 'chart-wrap' }, svg, tip));
  }

  // ---------- Performance tab ----------

  let perfRange = '24h';
  /** The configurations that reach this PC, and how each stands on it. Loaded when the tab first opens. */
  function deviceConfigsPane(d) {
    const body = el('div', {}, el('p', { class: 'empty' }, 'Loading…'));
    const card = el('div', { class: 'card' },
      el('div', { class: 'card-head' }, el('div', {}, el('h2', {}, 'Configurations on this PC'),
        el('p', { class: 'muted small' }, 'From its group and from configurations deployed to it by name. The higher priority wins when two set the same thing.'))),
      body);
    api(`devices/${d.id}/configurations`).then((list) => {
      body.replaceChildren(list.length
        ? simpleTable(['Configuration', 'Type', 'Priority', 'Status', 'Details'], list.map((c) => el('tr', {},
          el('td', {}, el('a', { class: 'name', href: '#configurations', onclick: () => setTimeout(() => openConfig(state.configurations?.find((x) => x.id === c.id) ?? null), 300) }, c.name)),
          el('td', {}, c.typeName),
          el('td', {}, c.priority >= 90 ? 'High' : c.priority <= 10 ? 'Low' : 'Normal'),
          el('td', {}, el('span', { class: `pill ${statusClass[c.status] ?? ''}` }, statusNames[c.status] ?? c.status)),
          el('td', { class: 'wrap-cell' }, c.message ?? ''))))
        : el('div', { class: 'empty-state' }, icon('sliders'), el('strong', {}, 'No configurations reach this PC'), el('span', {}, 'Deploy one to its group or to this PC on the Configurations page.')));
    }).catch(() => body.replaceChildren(el('p', { class: 'empty' }, 'Couldn\'t load the configurations.')));
    return card;
  }

  function performancePane(d) {
    const box = el('div', {}, el('div', { class: 'card' }, el('p', { class: 'empty' }, 'Loading…')));
    const draw = async () => {
      let r;
      try { r = await api(`devices/${d.id}/performance?range=${perfRange}`); } catch { return; }
      const ranges = [['1h', 'Last hour'], ['24h', '24 hours'], ['7d', '7 days'], ['30d', '30 days']];
      const tabs = el('div', { class: 'tabs', role: 'tablist' }, ...ranges.map(([k, label]) => el('button', {
        type: 'button', role: 'tab', 'aria-selected': String(k === perfRange), onclick: () => { perfRange = k; draw(); } }, label)));
      if (!r.points.length) {
        box.replaceChildren(el('div', { class: 'toolbar' }, tabs), el('div', { class: 'card' }, el('div', { class: 'empty-state' }, icon('activity'),
          el('strong', {}, 'No performance data yet'), el('span', {}, 'PCs with agent 0.11 or newer send it every minute. Older agents update themselves from your server.'))));
        return;
      }
      const p = r.points;
      const times = p.map((x) => new Date(x.at));
      const l = r.latest;
      const pct = (v, axis) => `${Math.round(v)}%`;
      const stat = (label, value, note) => el('div', { class: 'card stat' }, el('div', { class: 'label' }, label), el('div', { class: 'value' }, value), el('div', { class: 'note' }, note));
      const recent = (k) => (l ? `${Math.round(l[k])}%` : '–');
      const peak = Math.max(...p.map((x) => x.cpuMax));
      box.replaceChildren(
        el('div', { class: 'toolbar' }, tabs, el('span', { class: 'muted small' }, l ? `Latest minute ${ago(l.at).toLowerCase()}` : 'Nothing in the last hour')),
        el('div', { class: 'stats' },
          stat('CPU now', recent('cpu'), `Peak ${Math.round(peak)}% in this range`),
          stat('Memory in use', recent('memory'), `Highest ${Math.round(Math.max(...p.map((x) => x.memoryMax)))}%`),
          stat('Free on the system drive', recent('diskFree'), `Lowest ${Math.round(Math.min(...p.map((x) => x.diskFree)))}%`),
          stat('Network now', l ? rateText(l.netIn + l.netOut) : '–', l ? `${rateText(l.netIn)} in, ${rateText(l.netOut)} out` : '')),
        el('div', { class: 'grid2 charts' },
          lineChart({ title: 'CPU', series: [{ name: 'CPU', cls: 's1', values: p.map((x) => x.cpu), extra: (i) => el('span', { class: 'muted' }, ` (peak ${Math.round(p[i].cpuMax)}%)`) }], times, max: 100, format: pct }),
          lineChart({ title: 'Memory in use', series: [{ name: 'Memory', cls: 's1', values: p.map((x) => x.memory) }], times, max: 100, format: pct }),
          lineChart({ title: 'Network', series: [{ name: 'In', cls: 's1', values: p.map((x) => x.netIn) }, { name: 'Out', cls: 's2', values: p.map((x) => x.netOut) }], times, format: (v, axis) => rateText(v, axis), area: false }),
          lineChart({ title: 'Free space on the system drive', series: [{ name: 'Free', cls: 's1', values: p.map((x) => x.diskFree) }], times, max: 100, format: pct })),
        el('details', { class: 'card data-table' }, el('summary', {}, 'Show the numbers as a table'),
          simpleTable(['Time', 'CPU', 'CPU peak', 'Memory', 'Free space', 'In', 'Out'], [...p].reverse().map((x) => el('tr', {},
            el('td', {}, new Date(x.at).toLocaleString([], { dateStyle: 'short', timeStyle: 'short' })), el('td', {}, pct(x.cpu)), el('td', {}, pct(x.cpuMax)),
            el('td', {}, pct(x.memory)), el('td', {}, pct(x.diskFree)), el('td', {}, rateText(x.netIn)), el('td', {}, rateText(x.netOut)))))));
    };
    draw();
    return box;
  }

  // ---------- Defender ----------

  const sevClass = (s) => ({ Severe: 'failed', High: 'failed', Moderate: 'warn', Low: '' }[s] ?? '');
  const defenderActionNames = { quick: 'quick scan', full: 'full scan', update: 'definition update', remove: 'threat removal' };

  async function defenderAction(action, ids) {
    const what = defenderActionNames[action];
    if (action === 'full' && !await ask(`Start a full scan on ${ids ? plural(ids.length, 'PC') : 'every PC'}?`, 'It checks every file and can take an hour or more. The PC stays usable but slower.', { ok: 'Start full scan' })) return;
    if (action === 'remove' && !await ask(`Remove the threats Defender found on ${ids ? plural(ids.length, 'PC') : 'every PC'}?`, 'Defender deletes or quarantines what it found, as it would by itself.', { ok: 'Remove threats' })) return;
    const r = await api('defender/actions', { method: 'POST', body: JSON.stringify({ action, deviceIds: ids }) });
    toast(`Asked ${plural(r.devices, 'PC')} for a ${what}. Results show here when they report back.`, 'ok');
  }

  async function renameDevice(d) {
    const name = await askText(`Name for ${d.computerName}`,
      'Shown in the console instead of the computer name, for example "Dad\'s laptop". Windows keeps its own name. Leave empty to show the computer name.',
      d.displayName ?? '');
    if (name === null) return;
    await api(`devices/${d.id}/name`, { method: 'PUT', body: JSON.stringify({ name: name || null }) });
    state.devices = await api('devices');
    toast(name ? `Renamed to ${name}.` : `Showing ${d.computerName} again.`, 'ok');
    show(location.hash.slice(1));
  }

  function defenderMenu(id, hostname) {
    return moreMenu([
      { label: 'Quick scan', icon: 'scan-search', onclick: () => defenderAction('quick', [id]) },
      { label: 'Full scan', icon: 'scan-search', onclick: () => defenderAction('full', [id]) },
      { label: 'Update definitions', icon: 'refresh-cw', onclick: () => defenderAction('update', [id]) },
      { label: 'Remove threats', icon: 'trash-2', onclick: () => defenderAction('remove', [id]) },
      '-',
      { label: 'Open the PC', icon: 'chevron-right', href: `#device/${id}` },
    ], `Defender actions for ${hostname}`);
  }

  async function loadDefender() {
    const r = await api('defender');
    const admin = canAct();
    const reporting = r.devices.filter((d) => d.report && !d.report.error);
    const stat = (name, label, value, cls, note) => el('div', { class: 'card stat' }, el('div', { class: 'label' }, icon(name), label), el('div', { class: `value ${cls}` }, value), el('div', { class: 'note' }, note));
    $('df-stats').replaceChildren(
      stat('shield-check', 'Real-time protection on', `${r.protectedCount}`, r.protectedCount === reporting.length && reporting.length ? 'ok' : '', `Of ${plural(reporting.length, 'PC')} reporting`),
      stat('triangle-alert', 'Active threats', String(r.activeThreats), r.activeThreats ? 'bad' : 'ok', r.activeThreats ? 'Need dealing with' : 'None'),
      stat('refresh-cw', 'Definitions out of date', String(r.outdated), r.outdated ? 'warn' : '', 'Older than 3 days'),
      stat('monitor', 'Not reporting', String(r.devices.length - reporting.length), '', 'Another antivirus, or an older agent'));
    const threats = r.devices.flatMap((d) => (d.report?.detections ?? []).map((t) => ({ ...t, device: d }))).sort((a, b) => new Date(b.detectedAt) - new Date(a.detectedAt));
    $('df-threats').replaceChildren(...threats.map((t) => el('tr', {},
      el('td', {}, ago(t.detectedAt)),
      el('td', {}, el('a', { class: 'name', href: `#device/${t.device.id}` }, t.device.hostname)),
      el('td', {}, el('span', { class: 'name' }, t.threat), el('span', { class: 'sub-line' }, t.category)),
      el('td', {}, el('span', { class: `pill ${sevClass(t.severity)}` }, t.severity)),
      el('td', {}, el('span', { class: `pill ${t.active ? 'failed' : 'ok'}` }, t.active ? `${t.status}: needs attention` : t.status)),
      el('td', { class: 'small' }, t.resource ? el('code', { class: 'wrap' }, t.resource.replace(/^file:_/, '')) : '–'),
      el('td', { class: 'actions-cell' }, admin ? defenderMenu(t.device.id, t.device.hostname) : null))));
    $('df-no-threats').hidden = threats.length > 0;
    const when = (iso) => (iso ? ago(iso) : 'Never');
    $('df-devices').replaceChildren(...r.devices.map((d) => {
      const rep = d.report;
      const on = rep?.realTime;
      return el('tr', {},
        el('td', {}, el('a', { class: 'name', href: `#device/${d.id}` }, d.hostname), el('span', { class: 'sub-line' }, d.group)),
        el('td', {}, !rep ? el('span', { class: 'muted' }, 'Not reported') : rep.error ? el('span', { class: 'muted', title: rep.error }, 'Not available')
          : el('span', { class: `status ${on ? 'ok' : 'warn'}` }, on ? 'On' : 'Off')),
        el('td', {}, rep?.signatureVersion ?? '–', rep?.signatureAgeDays != null ? el('span', { class: `sub-line ${rep.signatureAgeDays > 3 ? 'warn' : ''}` }, rep.signatureAgeDays === 0 ? 'Updated today' : `${plural(rep.signatureAgeDays, 'day')} old`) : null),
        el('td', {}, rep ? when(rep.quickScanAt) : '–'),
        el('td', {}, rep ? when(rep.fullScanAt) : '–'),
        el('td', {}, rep?.tamperProtected == null ? '–' : rep.tamperProtected ? 'On' : el('span', { class: 'warn' }, 'Off')),
        el('td', { class: 'actions-cell' }, admin && rep && !rep.error ? defenderMenu(d.id, d.hostname) : null));
    }));
    $('nav-threats').textContent = r.activeThreats;
    $('nav-threats').hidden = !r.activeThreats;
  }
  $('df-scan').addEventListener('click', async () => {
    if (!await ask('Quick scan every PC?', 'A quick scan checks the places threats usually hide and takes a few minutes. People can keep working.', { ok: 'Quick scan every PC' })) return;
    defenderAction('quick', null);
  });
  $('df-update').addEventListener('click', () => defenderAction('update', null));

  /** Defender's card on a PC's Security tab. */
  function defenderCard(d) {
    const box = el('div', {});
    api('defender').then((r) => {
      const rep = r.devices.find((x) => x.id === d.id)?.report;
      const admin = canAct();
      if (!rep) { box.replaceChildren(cardWith('Microsoft Defender', null, el('p', { class: 'empty' }, 'Not reported yet. PCs need agent 0.11 or newer.'))); return; }
      if (rep.error) { box.replaceChildren(cardWith('Microsoft Defender', null, el('p', { class: 'empty' }, `Not available: ${rep.error}`))); return; }
      const row = (label, value) => [el('span', {}, label), el('span', {}, value)];
      const actions = admin ? el('div', { class: 'row-actions left' },
        el('button', { type: 'button', class: 'btn small', onclick: () => defenderAction('quick', [d.id]) }, icon('scan-search'), 'Quick scan'),
        el('button', { type: 'button', class: 'btn small', onclick: () => defenderAction('full', [d.id]) }, 'Full scan'),
        el('button', { type: 'button', class: 'btn small', onclick: () => defenderAction('update', [d.id]) }, icon('refresh-cw'), 'Update definitions'),
        rep.detections.some((t) => t.active) ? el('button', { type: 'button', class: 'btn small danger', onclick: () => defenderAction('remove', [d.id]) }, 'Remove threats') : null) : null;
      box.replaceChildren(cardWith('Microsoft Defender', rep.realTime ? 'Real-time protection is on.' : 'Real-time protection is off.',
        el('div', { class: 'card-foot d-section' },
          el('div', { class: 'kv-list' }, ...[
            row('Definitions', `${rep.signatureVersion ?? '–'}${rep.signatureAgeDays != null ? ` (${rep.signatureAgeDays === 0 ? 'today' : `${plural(rep.signatureAgeDays, 'day')} old`})` : ''}`),
            row('Last quick scan', rep.quickScanAt ? ago(rep.quickScanAt) : 'Never'),
            row('Last full scan', rep.fullScanAt ? ago(rep.fullScanAt) : 'Never'),
            row('Tamper protection', rep.tamperProtected ? 'On' : 'Off'),
            row('Threats in 30 days', rep.detections.length ? `${rep.detections.length} (${rep.detections.filter((t) => t.active).length} need attention)` : 'None'),
          ].flat()),
          rep.detections.length ? simpleTable(['Found', 'Threat', 'Status'], rep.detections.map((t) => el('tr', {},
            el('td', {}, ago(t.detectedAt)), el('td', { class: 'name' }, t.threat),
            el('td', {}, el('span', { class: `pill ${t.active ? 'failed' : 'ok'}` }, t.status))))) : null,
          actions)));
    }).catch(() => box.replaceChildren());
    return box;
  }

  // ---------- One device's page ----------

  let pageDevice = null;
  let deviceTab = 'overview';
  let nextDeviceTab = null;   // a tab to open the next PC on (the Policies page opens its Policy tab)

  function openDevice(id) {
    if (location.hash === `#device/${id}`) renderDevicePage(id);
    else location.hash = `device/${id}`;
  }

  function scoreRing(score) {
    const C = 2 * Math.PI * 27;
    const svg = document.createElementNS(SVGNS, 'svg');
    svg.setAttribute('viewBox', '0 0 64 64');
    svg.setAttribute('aria-hidden', 'true');
    const circle = (cls) => {
      const c = document.createElementNS(SVGNS, 'circle');
      for (const [k, v] of [['cx', 32], ['cy', 32], ['r', 27], ['class', cls]]) c.setAttribute(k, v);
      return c;
    };
    const fill = circle('fill');
    fill.setAttribute('stroke-dasharray', `0 ${C}`);
    svg.append(circle('track'), fill);
    if (score != null) requestAnimationFrame(() => requestAnimationFrame(() => fill.setAttribute('stroke-dasharray', `${(score / 100) * C} ${C}`)));
    return el('div', { class: `ring ${scoreClass(score)}`, title: score == null ? 'Security score not reported yet' : `Security score ${score} out of 100` },
      svg, el('span', {}, score == null ? '–' : String(score), el('small', {}, 'Security')));
  }

  const fact = (label, value) => el('div', {}, el('span', {}, label), value ?? '–');
  const cardWith = (title, sub, ...body) => el('div', { class: 'card' },
    el('div', { class: 'card-head' }, el('div', {}, el('h2', {}, title), sub ? el('p', { class: 'muted small' }, sub) : null)), ...body);
  const simpleTable = (headers, rows) => el('div', { class: 'table-wrap' }, el('table', {},
    el('thead', {}, el('tr', {}, ...headers.map((h) => el('th', {}, h)))), el('tbody', {}, ...rows)));
  const noInventory = () => el('div', { class: 'card' }, el('div', { class: 'empty-state' }, icon('clock'), el('strong', {}, 'No inventory yet'),
    el('span', {}, 'This PC sends it with its first full scan. Choose Scan now to ask for it.')));

  async function renderDevicePage(id) {
    if (!id) { location.hash = 'devices'; return; }
    const page = $('dv-page');
    if (pageDevice !== id) {
      closeLive();
      deviceTab = nextDeviceTab ?? 'overview';
      nextDeviceTab = null;
      page.replaceChildren(el('div', { class: 'card' }, el('p', { class: 'empty' }, 'Loading…')));
    }
    pageDevice = id;
    let detail, upd, jobs, sec;
    try {
      [detail, upd, jobs, sec] = await Promise.all([api(`devices/${id}`), api(`devices/${id}/updates`), api(`devices/${id}/commands`),
        api(`devices/${id}/security`).catch(() => null), sharedData]);
    } catch {
      page.replaceChildren(el('div', { class: 'card' }, el('div', { class: 'empty-state' }, icon('monitor'), el('strong', {}, 'This PC isn\'t here any more'),
        el('span', {}, 'It may have been removed.'), el('a', { href: '#devices', class: 'btn small' }, 'Back to devices'))));
      return;
    }
    if (pageDevice !== id || $('view-device').hidden) return;
    const d = detail.device;
    const inv = detail.inventory;
    const admin = canAct();
    const on = isOnline(d);
    document.title = `${d.hostname} | DeviceHaven`;

    // Header
    const probs = problemsFor(d.id);
    // Linux computers, and Macs whose agent is older than its remote screen: the main button opens the shell.
    const remoteBtn = admin && !isWindowsPc(d) && !inv?.mac?.remoteScreen
      ? el('button', { type: 'button', class: 'btn primary', onclick: () => openLive(d, 'term') }, icon('square-terminal'), 'Open Bash')
      : admin ? el('div', { class: 'btn-group' },
      el('button', { type: 'button', class: 'btn primary', onclick: () => openRemote(d, false) }, icon('screen-share'), 'Remote screen'),
      el('button', { type: 'button', class: 'btn primary', 'aria-label': 'More ways to connect', onclick: (e) => openMenu(e.currentTarget, [
        { label: 'View only (no control)', icon: 'eye', onclick: () => openRemote(d, true) }]) }, icon('chevron-down'))) : null;
    const head = el('div', { class: 'card dev-head' },
      scoreRing(sec?.score ?? null),
      el('div', {},
        el('div', { class: 'dev-title' }, el('h1', {}, d.hostname),
          d.displayName && d.computerName !== d.hostname ? el('span', { class: 'muted', title: 'Computer name' }, d.computerName) : null,
          el('span', { class: `status ${on ? 'ok' : 'off'}` }, on ? 'Online' : 'Offline'),
          d.live ? el('span', { class: 'pill live', title: 'Live connection: jobs start within seconds' }, 'Live') : null,
          outdated(d) ? el('span', { class: 'pill' }, 'Agent update available') : null,
          d.wipeRequestedAt ? el('span', { class: 'pill bad', title: `Reset sent ${ago(d.wipeRequestedAt).toLowerCase()}` }, 'Erasing') : null,
          d.lostAt && !d.wipeRequestedAt ? el('button', { type: 'button', class: 'pill bad pill-button', title: d.lostMessage ?? '', onclick: () => openLost(d, sec) }, `Lost since ${dayText(d.lostAt)}`) : null,
          ...(warrantyState(assetOf(d.id))?.cls === 'ok' || !warrantyState(assetOf(d.id)) ? [] : [el('span', { class: `pill ${warrantyState(assetOf(d.id)).cls}` }, warrantyState(assetOf(d.id)).text)]),
          ...probs.map((p) => el('span', { class: 'pill warn', title: p.message }, kindNames[p.kind] ?? p.title))),
        el('div', { class: 'dev-meta' },
          el('span', {}, icon(platformIcon(d)), inv ? `${inv.osName}${inv.osBuild ? ` (${inv.osBuild})` : ''}` : d.osName),
          platformOf(d) !== 'windows' ? el('span', { class: 'pill', title: 'Kind of computer' }, platformText(d)) : null,
          inv?.manufacturer || inv?.model ? el('span', {}, icon('cpu'), [inv.manufacturer, inv.model].filter(Boolean).join(' ')) : null,
          assetOf(d.id)?.assignedTo ? el('span', { title: 'Assigned to' }, icon('user'), assetOf(d.id).assignedTo) : inv?.loggedOnUser ? el('span', { title: 'Signed in' }, icon('user'), inv.loggedOnUser) : null,
          assetOf(d.id)?.location ? el('span', { title: 'Location' }, icon('layout-dashboard'), assetOf(d.id).location) : null,
          el('span', {}, icon('wifi'), d.primaryIp ?? inv?.primaryIpv4 ?? d.lastIp ?? 'No address yet'),
          el('span', {}, icon('layers'), el('a', { href: '#groups' }, d.groupName ?? 'Everyone')),
          el('span', {}, icon('clock'), on ? 'Checked in just now' : `Last seen ${ago(d.lastSeen).toLowerCase()}`))),
      el('div', { class: 'dev-actions' }, remoteBtn,
        admin ? el('button', { type: 'button', class: 'btn', onclick: () => scanDevice(d) }, icon('scan-search'), 'Scan now') : null,
        moreMenu((b) => [
          admin ? { label: 'Send message', icon: 'message-square', onclick: () => openMessage([d.id]) } : null,
          admin ? { label: 'Restart', icon: 'rotate-ccw', onclick: () => openRestart([d.id]) } : null,
          admin && platformOf(d) !== 'linux' ? { label: 'Install an app', icon: 'download', onclick: () => openAppJob([d.id]) } : null,
          admin ? { label: !isWindowsPc(d) ? 'Open Bash' : 'Open PowerShell', icon: 'square-terminal', onclick: () => openLive(d, 'term') } : null,
          admin ? { label: 'Browse files', icon: 'hard-drive', onclick: () => openLive(d, 'files') } : null,
          admin ? { label: 'Run a saved script', icon: 'play', onclick: () => openScript(null, [d.id]) } : null,
          admin && !on ? { label: 'Wake up', icon: 'power', onclick: () => wakeDevices([d.id]) } : null,
          admin && outdated(d) ? { label: `Update agent to ${state.agentUpdates.available.version}`, icon: 'download', onclick: async () => {
            await api(`devices/${id}/update-agent`, { method: 'POST' });
            toast(`${d.hostname} will update its agent at its next check-in.`, 'ok');
          } } : null,
          admin ? { label: 'Move to group', icon: 'layers', onclick: () => groupMenu(b, [d.id]) } : null,
          admin ? { label: 'Rename', icon: 'pencil', onclick: () => renameDevice(d) } : null,
          admin ? '-' : null,
          admin && isWindowsPc(d) ? { label: 'Give admin rights for a while', icon: 'shield', onclick: () => openGrant(d, inv) } : null,
          admin && isWindowsPc(d) ? { label: d.lostAt ? 'Lost mode is on' : 'Lost or stolen', icon: 'lock', onclick: () => openLost(d, sec) } : null,
          admin && isWindowsPc(d) ? { label: 'Reinstall Windows, keeping files', icon: 'rotate-ccw', onclick: () => openRefresh(d) } : null,
          admin && isWindowsPc(d) ? { label: 'Reinstall with an image (erases the PC)', icon: 'disc-3', onclick: () => openReinstall(d) } : null,
          admin && isWindowsPc(d) ? { label: 'Capture for an image', icon: 'disc-3', onclick: () => openCapture(d) } : null,
          admin ? { label: 'Remove device', icon: 'trash-2', danger: true, onclick: () => removeDevice(d) } : null,
          !admin ? { label: 'Read-only access', disabled: true } : null,
        ], `More actions for ${d.hostname}`)));

    // Tabs
    const apps = inv?.apps ?? [];
    const tabs = [
      ['overview', 'Overview'], ['performance', 'Performance'], ['security', 'Security'], platformOf(d) === 'macos' ? null : ['vulns', factsOf(d.id)?.vulnerabilities ? `Vulnerabilities (${factsOf(d.id).vulnerabilities})` : 'Vulnerabilities'], platformOf(d) === 'macos' ? null : ['configs', 'Configurations'], platformOf(d) === 'macos' ? null : ['policy', 'Group Policy'], ['updates', `Updates${upd.updates.length ? ` (${upd.updates.length})` : ''}`],
      ['software', `Software${apps.length ? ` (${apps.length})` : ''}`], ['hardware', 'Hardware'], ['diagnostics', 'Diagnostics'],
      admin ? ['tools', 'Remote tools'] : null, ['activity', 'Activity'],
    ].filter(Boolean);
    if (!tabs.some(([k]) => k === deviceTab)) deviceTab = 'overview';
    const panes = {
      overview: overviewPane(d, inv, detail, probs, upd),
      performance: performancePane(d),
      security: sec ? (platformOf(d) === 'macos' ? macSecurityPane(d, sec, inv) : platformOf(d) === 'linux' ? linuxSecurityPane(d, sec, inv) : securityPane(d, sec)) : el('div', { class: 'card' }, el('p', { class: 'empty' }, 'The security report couldn\'t be loaded.')),
      configs: deviceConfigsPane(d),
      policy: devicePolicyPane(d),
      vulns: deviceVulnsPane(d),
      updates: platformOf(d) === 'macos' ? macUpdatesPane(d, inv, upd) : platformOf(d) === 'linux' ? linuxUpdatesPane(d, upd) : updatesPane(d, upd),
      software: softwarePane(inv),
      hardware: hardwarePane(inv),
      diagnostics: diagnosticsPane(d),
      tools: admin ? el('div', {}, livePanel(d), el('div', { class: 'card pad' }, ...remoteTools(d))) : null,
      activity: activityPane(jobs),
    };
    const bar = el('div', { class: 'tabbar', role: 'tablist' }, ...tabs.map(([k, label]) => el('button', {
      type: 'button', role: 'tab', 'aria-selected': String(k === deviceTab), 'data-tab': k,
      onclick: () => {
        deviceTab = k;
        bar.querySelectorAll('button').forEach((x) => x.setAttribute('aria-selected', String(x.dataset.tab === k)));
        for (const [name, pane] of Object.entries(panes)) if (pane) pane.hidden = name !== k;
      },
    }, label)));
    for (const [name, pane] of Object.entries(panes)) if (pane) { pane.classList.add('pane'); pane.hidden = name !== deviceTab; }
    page.replaceChildren(el('div', { class: 'view' }, head, bar, ...Object.values(panes).filter(Boolean)));
  }

  /** Shows a PC's Remote tools tab with PowerShell or Files, connecting if needed. */
  function openLive(d, pane) {
    $('dv-page').querySelector('.tabbar button[data-tab="tools"]')?.click();
    if (live?.id !== d.id) return;
    live.pick(pane);
    live.connect();
  }

  function overviewPane(d, inv, detail, probs, upd) {
    const admin = canAct();
    const facts = el('div', { class: 'facts' },
      fact('Operating system', inv ? `${inv.osName} ${inv.osBuild ?? ''}`.trim() : d.osName),
      fact('Manufacturer', inv?.manufacturer),
      fact('Model', inv?.model),
      fact('Serial number', inv?.serialNumber),
      fact('Processor', inv ? `${inv.cpuName ?? 'Unknown'} (${inv.cpuCores} threads)` : null),
      fact('Memory', inv ? bytes(inv.totalMemoryBytes) : null),
      fact('Signed-in user', inv?.loggedOnUser ?? (inv ? 'Nobody' : null)),
      platformOf(d) === 'macos' ? fact('FileVault', macFileVault(inv)) : !isWindowsPc(d) ? null : fact('Virus protection', inv?.defenderRealTimeOn == null ? 'Unknown or another product' : inv.defenderRealTimeOn ? 'Defender on' : el('span', { class: 'bad' }, 'Defender real-time protection off')),
      fact('IP address', d.primaryIp ?? inv?.primaryIpv4),
      fact('Connected from', d.lastIp),
      fact('Agent version', d.agentVersion),
      fact('Enrolled', new Date(d.enrolledAt).toLocaleDateString([], { dateStyle: 'medium' })),
      fact('Inventory updated', detail.inventoryAt ? ago(detail.inventoryAt) : 'Not yet'));

    const groupSelect = el('select', { 'aria-label': 'Group' }, ...state.groups.map((g) => el('option', { value: g.id }, g.name)));
    groupSelect.value = String(d.groupId);
    groupSelect.disabled = !admin;
    const groupNote = el('p', { class: 'muted small' });
    const describeGroup = (groupId) => {
      const g = state.groups.find((x) => x.id === groupId);
      groupNote.textContent = !g ? '' : groupId === d.groupId && upd.ring ? `Update ring: ${upd.ring}.` : upd.ring ? 'Its update ring may change with the group; see the Updates tab after the change.' : 'No update ring: updates wait for you.';
    };
    describeGroup(d.groupId);
    groupSelect.addEventListener('change', async () => {
      const groupId = Number(groupSelect.value);
      await api(`devices/${d.id}/group`, { method: 'PUT', body: JSON.stringify({ groupId }) });
      describeGroup(groupId);
      toast(`${d.hostname} is now in ${groupSelect.selectedOptions[0].textContent}. Its rules apply from its next check-in.`, 'ok');
      loadDevices();
    });

    const disks = inv?.disks ?? [];
    const storage = disks.length ? el('div', { class: 'bars' }, ...disks.map((k) => {
      const used = k.sizeBytes ? 1 - (k.freeBytes / k.sizeBytes) : 0;
      const fill = el('i', { class: used > 0.9 ? 'bad' : used > 0.8 ? 'warn' : '' });
      fill.style.width = `${Math.round(used * 100)}%`;
      return el('div', { class: 'bar-row' },
        el('span', {}, el('strong', {}, k.name), ' ', k.bitLockerOn == null ? null : el('span', { class: `pill ${k.bitLockerOn ? 'ok' : ''}` }, k.bitLockerOn ? 'BitLocker on' : 'BitLocker off')),
        el('span', { class: 'muted' }, `${bytes(k.freeBytes)} free of ${bytes(k.sizeBytes)}`), el('span', { class: 'track' }, fill));
    })) : el('p', { class: 'empty' }, 'Not reported yet.');

    return el('div', { class: 'dash-grid' },
      el('div', { class: 'pane' },
        probs.length ? cardWith('Needs attention', null, el('div', { class: 'list-rows' }, ...probs.map((p) => el('div', { class: 'list-row' },
          icon('triangle-alert', 'ico-warn'), el('div', { class: 'grow' }, el('strong', {}, kindNames[p.kind] ?? p.title), el('span', { class: 'sub-line' }, p.message)),
          el('span', { class: 'meta' }, `Since ${ago(p.since).toLowerCase()}`))))) : null,
        cardWith('Details', null, facts)),
      el('div', { class: 'pane' },
        assetCard(d),
        cardWith('Group', 'Updates, policies and remote rules come from the PC\'s group.', el('div', { class: 'card-foot' }, groupSelect, groupNote)),
        cardWith('Storage', null, storage)));
  }

  function securityPane(d, r) {
    const admin = canAct();
    const checks = r.checks.filter((c) => c.passed !== null).sort((a, b) => a.passed - b.passed);
    const parts = [];
    const res = r.policy.result;
    parts.push(cardWith('Security checks', r.score == null ? 'Not reported yet. The PC may need the newer agent.' : `Score ${r.score} out of 100. Checks this PC can't report don't count against it.`,
      checks.length ? el('ul', { class: 'checklist' }, ...checks.map((c) =>
        el('li', { class: c.passed ? 'ok' : 'bad' }, el('span', {}, c.title), c.passed ? null : el('small', { class: 'muted' }, c.fix))))
        : el('p', { class: 'empty' }, 'Nothing reported yet.'),
      r.policy.settings + r.policy.registry + r.policy.printers + r.policy.wifi + r.policy.certificates > 0 ? el('div', { class: 'card-foot small' },
        el('strong', {}, 'Group policies: '), policyText[r.policy.state] ?? r.policy.state,
        res ? `. ${res.applied} applied${res.failed ? `, ${res.failed} failed` : ''}, checked ${ago(res.at).toLowerCase()}.` : '',
        r.policy.extrasNeedNewerAgent ? el('p', { class: 'warn-text' }, 'This PC\'s agent is too old for the group\'s printers, Wi-Fi and certificates. Update the agent from the PC\'s menu.') : null,
        res?.errors?.length ? el('pre', { class: 'output' }, res.errors.join('\n')) : null) : null));

    const keys = r.recoveryKeys;
    parts.push(cardWith('BitLocker recovery keys', 'Viewing a key is logged.', keys.length === 0
      ? el('p', { class: 'empty' }, 'None saved. The PC sends its keys with its inventory if BitLocker is on.')
      : simpleTable(['Drive', 'Key ID', 'Recovery key', ''], keys.map((k) => {
        const out = el('code', {}, '••••••-••••••-••••••');
        return el('tr', {},
          el('td', { class: 'name' }, k.volume),
          el('td', {}, el('code', {}, k.protectorId), k.removedAt ? el('span', { class: 'pill' }, 'Replaced') : null),
          el('td', {}, out),
          el('td', { class: 'actions-cell' }, admin ? el('button', { class: 'btn small', type: 'button', onclick: async () => { out.textContent = await revealKey(d.id, k.protectorId); } }, icon('eye'), 'Show') : null));
      }))));

    const ap = r.adminPassword;
    const current = ap.history.find((h) => h.state === 'current');
    const last = ap.history[0];
    const out = el('code', {}, current ? '••••••••••••' : '');
    parts.push(cardWith('Local admin password', ap.enabled ? 'Changed regularly by DeviceHaven. Viewing it is logged.' : null,
      !ap.enabled && ap.history.length === 0
        ? el('p', { class: 'empty' }, 'Not managed. Turn it on in this PC\'s group.')
        : el('div', { class: 'card-foot d-section' },
          el('div', { class: 'kv' }, el('span', {}, 'Account'), el('span', {}, current?.account ?? 'No password set yet')),
          current ? el('div', { class: 'kv' }, el('span', {}, 'Set'), el('span', {}, ago(current.appliedAt))) : null,
          current ? el('div', { class: 'kv' }, el('span', {}, 'Password'), out) : null,
          last?.state === 'requested' ? el('div', { class: 'callout' }, icon('clock', 'sm'), 'A new password is on its way to the PC.') : null,
          last?.state === 'failed' ? el('div', { class: 'callout bad' }, icon('circle-alert', 'sm'), `The last change failed: ${last.message ?? 'no reason given'}`) : null,
          admin ? el('div', { class: 'row-actions left' },
            current ? el('button', { class: 'btn small', type: 'button', onclick: async () => {
              const p = await api(`devices/${d.id}/admin-password/reveal`, { method: 'POST' });
              out.textContent = p.password;
              toast(`Shown. It changes again in ${plural(p.changesInHours, 'hour')}.`);
            } }, icon('eye'), 'Show password') : null,
            ap.enabled ? el('button', { class: 'btn small', type: 'button', onclick: async () => {
              await api(`devices/${d.id}/admin-password/rotate`, { method: 'POST' });
              toast('A new password is on its way to the PC.', 'ok');
            } }, icon('refresh-cw'), 'Change now') : null) : null)));
    parts.splice(1, 0, defenderCard(d));
    return el('div', {}, ...parts);
  }

  function macFileVault(inv) {
    const x = inv?.mac;
    return x?.fileVault == null ? 'Not known' : x.fileVault ? 'On' : el('span', { class: 'bad' }, x.fileVaultNote ? `Off (${x.fileVaultNote})` : 'Off');
  }

  /** What macOS lets DeviceHaven's remote screen do; somebody allows it once, at the Mac. */
  const macScreenText = (x) => (x.screenAllowed == null ? 'Not known until someone signs in' : !x.screenAllowed ? 'Not allowed at the Mac yet: click Remote screen for the steps'
    : x.controlAllowed ? 'Allowed' : 'Allowed to see, not to control yet');

  /** What the security checks say about a Mac. */
  function macSecurityPane(d, r, inv) {
    const x = inv?.mac;
    const checks = r.checks.filter((c) => c.passed !== null).sort((a, b) => a.passed - b.passed);
    const says = (v, yes, no) => (v == null ? 'Not known' : v ? yes : no);
    return el('div', {},
      cardWith('Security checks', !x ? 'Not reported yet.' : r.score == null ? 'Too little to score here.' : `Score ${r.score} out of 100.`,
        checks.length ? el('ul', { class: 'checklist' }, ...checks.map((c) => el('li', { class: c.passed ? 'ok' : 'bad' }, el('span', {}, c.title), c.passed ? null : el('small', { class: 'muted' }, c.fix))))
          : el('p', { class: 'empty' }, 'Nothing reported yet.')),
      x ? cardWith('This Mac', 'As macOS reports it. DeviceHaven only reads these, except the two about updates when its update ring keeps them on.', el('div', { class: 'facts' },
        fact('FileVault', macFileVault(inv)),
        fact('Firewall', says(x.firewallOn, 'On', 'Off')),
        fact('Gatekeeper', says(x.gatekeeper, 'On', 'Off')),
        fact('System Integrity Protection', says(x.sip, 'On', 'Off')),
        fact('Security fixes by themselves', says(x.securityUpdates, 'On', 'Off')),
        fact('macOS updates by themselves', says(x.systemUpdates, 'On', 'Off')),
        fact('Remote Login (SSH)', says(x.sshOn, 'On', 'Off')),
        fact('Screen Sharing', says(x.screenSharingOn, 'On', 'Off')),
        x.remoteScreen ? fact('DeviceHaven remote screen', macScreenText(x)) : null,
        fact('Administrators', x.admins?.length ? x.admins.join(', ') : 'Not known'))) : null);
  }

  /** macOS and app updates waiting on a Mac. */
  function macUpdatesPane(d, inv, upd) {
    const admin = canAct();
    const says = (v) => (v == null ? 'Not known' : v ? 'On' : 'Off');
    const can = (u) => u.approvalStatus !== 'approved' && u.approvalStatus !== 'declined';
    const list = [...upd.updates].sort((a, b) => (a.kind === 'macos' ? 0 : 1) - (b.kind === 'macos' ? 0 : 1) || a.title.localeCompare(b.title));
    // A new macOS is only ever installed on purpose, so "all" leaves it out.
    const isNew = (u) => (u.categories ?? []).includes('New macOS');
    const waiting = list.filter((u) => can(u) && !isNew(u));
    const install = async (updates) => {
      await approve(updates.map((u) => ({ kind: u.kind, key: u.key, deviceIds: [d.id] })));
      openDevice(d.id);
    };
    const pill = (u) => (u.approvalStatus === 'approved' && u.approvalMessage ? [el('span', { class: 'pill warn' }, 'Waiting for the person'), el('span', { class: 'sub-line' }, u.approvalMessage)]
      : u.approvalStatus === 'approved' ? el('span', { class: 'pill approved' }, 'Approved')
        : u.approvalStatus === 'failed' ? [el('span', { class: 'pill failed' }, 'Failed'), el('span', { class: 'sub-line' }, u.approvalMessage ?? '')]
          : u.approvalStatus === 'declined' ? el('span', { class: 'pill paused', title: 'Declined on the Updates page' }, 'Declined') : el('span', { class: 'pill' }, 'Waiting'));
    const about = (u) => (u.kind !== 'macos' ? null : [isNew(u) ? 'A new version of macOS' : null, u.mayRestart ? 'Somebody at the Mac has to start it' : 'Installs by itself'].filter(Boolean).join('. '));
    return el('div', { class: 'card' },
      el('div', { class: 'card-head' },
        el('div', {}, el('h2', {}, list.length ? `${plural(list.length, 'update')} waiting` : 'Up to date'),
          el('p', { class: 'muted small' }, [inv?.osName ?? d.osName ?? 'macOS', upd.scannedAt ? `last checked ${ago(upd.scannedAt).toLowerCase()}` : 'not checked yet, choose Scan now'].join(' · '))),
        admin && waiting.length > 1 ? el('div', { class: 'row-actions' }, el('button', { type: 'button', class: 'btn small primary', onclick: () => install(waiting) }, `Install all ${waiting.length}`)) : null),
      el('div', { class: 'card-foot' }, el('div', { class: 'callout info' }, icon('layers', 'sm'), el('span', {},
        upd.ringId ? ['Update ring: ', el('a', { href: `#ring/${upd.ringId}` }, el('strong', {}, upd.ring)), '. Its macOS and Apps tabs say what installs by itself.'] : 'No update ring covers this Mac. Updates wait for you to install them.'))),
      upd.error ? el('div', { class: 'card-foot' }, el('div', { class: 'callout warn' }, icon('circle-alert', 'sm'), upd.error)) : null,
      list.length ? simpleTable(['Update', 'Installed', 'New', 'Status', ''], list.map((u) => el('tr', {},
        el('td', { class: 'name' }, u.title, about(u) ? el('span', { class: 'sub-line' }, u.severity ? el('span', { class: 'pill warn' }, 'Security') : null, u.severity ? ' ' : null, about(u)) : null),
        el('td', {}, u.currentVersion || '–'), el('td', {}, u.availableVersion || '–'), el('td', {}, pill(u)),
        el('td', { class: 'actions-cell' }, admin && can(u) ? el('button', { type: 'button', class: 'btn small', onclick: () => install([u]) },
          u.approvalStatus === 'failed' ? 'Try again' : u.kind === 'macos' && u.mayRestart ? 'Ask the person' : 'Install') : null))))
        : el('div', { class: 'empty-state' }, icon('circle-check'), el('strong', {}, 'Nothing waiting'), el('span', {}, 'macOS and the apps DeviceHaven knows are up to date.')),
      el('div', { class: 'facts' }, fact('Security fixes by themselves', says(inv?.mac?.securityUpdates)), fact('macOS updates by themselves', says(inv?.mac?.systemUpdates))));
  }

  /** What the security checks say about a Linux computer, and the services that failed on it. */
  function linuxSecurityPane(d, r, inv) {
    const admin = canAct();
    const x = inv?.linux;
    const checks = r.checks.filter((c) => c.passed !== null).sort((a, b) => a.passed - b.passed);
    const says = (v, yes, no) => (v == null ? 'Not known' : v ? yes : no);
    const failed = x?.failedServices ?? [];
    return el('div', {},
      cardWith('Security checks', !x ? 'Not reported yet. It needs a newer agent.' : r.score == null ? 'Too little to score here.' : `Score ${r.score} out of 100.`,
        checks.length ? el('ul', { class: 'checklist' }, ...checks.map((c) => el('li', { class: c.passed ? 'ok' : 'bad' }, el('span', {}, c.title), c.passed ? null : el('small', { class: 'muted' }, c.fix))))
          : el('p', { class: 'empty' }, 'Nothing reported yet.')),
      x ? cardWith('Signing in and firewall', null, el('div', { class: 'facts' },
        fact('SSH', says(x.sshOn, 'On', 'Off')),
        x.sshOn ? fact('SSH passwords', says(x.sshPasswords, 'Accepted', 'Not accepted, keys only')) : null,
        x.sshOn ? fact('root over SSH', { yes: 'With a password', keys: 'With a key only', no: 'Not allowed' }[x.sshRoot] ?? 'Not known') : null,
        fact('Firewall', x.firewallOn == null ? (d.kind === 'container' ? 'Its host\'s firewall protects it' : 'Not known') : x.firewallOn ? `On (${x.firewall})` : 'Off'),
        fact('Updates by itself', says(x.automaticUpdates, 'On (the distribution\'s own)', 'Off (its update ring decides)')))) : null,
      x ? cardWith('Failed services', failed.length ? 'They stopped with an error. The system log on Remote tools says why.' : null,
        failed.length ? simpleTable(['Service', ''], failed.map((name) => el('tr', {}, el('td', { class: 'name' }, name),
          el('td', { class: 'actions-cell' }, admin ? el('button', { type: 'button', class: 'btn small', onclick: async (e) => {
            const b = e.currentTarget;
            b.disabled = true;
            try {
              const job = await api(`devices/${d.id}/tools`, { method: 'POST', body: JSON.stringify({ kind: 'system.service', name, action: 'start' }) });
              toast(`Starting ${name}…`);
              const c = await waitForCommand(job.commandId);
              toast(c.result ?? `${name} was asked to start.`, c.status === 'done' ? 'ok' : 'error');
              if (c.status === 'done') scanDevice(d);
            } finally { b.disabled = false; }
          } }, 'Start again') : null))))
          : el('p', { class: 'empty' }, 'None.')) : null);
  }

  /** Waiting packages on a Linux computer. */
  function linuxUpdatesPane(d, upd) {
    const admin = canAct();
    const can = (u) => u.approvalStatus !== 'approved' && u.approvalStatus !== 'declined';
    const list = [...upd.updates].sort((a, b) => (b.severity ? 1 : 0) - (a.severity ? 1 : 0) || a.title.localeCompare(b.title));
    const waiting = list.filter(can);
    const fixes = waiting.filter((u) => u.severity);
    const install = async (updates) => {
      await approve(updates.map((u) => ({ kind: u.kind, key: u.key, deviceIds: [d.id] })));
      openDevice(d.id);
    };
    const security = list.filter((u) => u.severity).length;
    const pill = (u) => (u.approvalStatus === 'approved' ? el('span', { class: 'pill approved' }, 'Approved')
      : u.approvalStatus === 'failed' ? [el('span', { class: 'pill failed' }, 'Failed'), el('span', { class: 'sub-line' }, u.approvalMessage ?? '')]
        : u.approvalStatus === 'declined' ? el('span', { class: 'pill paused', title: 'Declined on the Updates page' }, 'Declined') : el('span', { class: 'pill' }, 'Waiting'));
    return el('div', { class: 'card' },
      el('div', { class: 'card-head' },
        el('div', {}, el('h2', {}, list.length ? `${plural(list.length, 'package')} waiting${security ? `, ${security} for security` : ''}` : 'Up to date'),
          el('p', { class: 'muted small' }, upd.scannedAt ? `Last checked ${ago(upd.scannedAt).toLowerCase()}` : 'Not checked yet. Choose Scan now.')),
        admin && waiting.length ? el('div', { class: 'row-actions' },
          fixes.length && fixes.length < waiting.length ? el('button', { type: 'button', class: 'btn small', onclick: () => install(fixes) }, `Install ${fixes.length} for security`) : null,
          el('button', { type: 'button', class: 'btn small primary', onclick: () => install(waiting) }, waiting.length === 1 ? 'Install it' : `Install all ${waiting.length}`)) : null),
      el('div', { class: 'card-foot' }, el('div', { class: 'callout info' }, icon('layers', 'sm'), el('span', {},
        upd.ringId ? ['Update ring: ', el('a', { href: `#ring/${upd.ringId}` }, el('strong', {}, upd.ring)), '. Its Linux tab says what installs by itself.'] : 'No update ring covers this computer. Updates wait for you to install them.'))),
      upd.rebootPending ? el('div', { class: 'card-foot' }, el('div', { class: 'callout warn' }, icon('rotate-ccw', 'sm'),
        el('span', { class: 'callout-text' }, 'It needs a restart to use updates that are already installed.'),
        admin ? el('button', { type: 'button', class: 'btn small', onclick: () => openRestart([d.id]) }, 'Restart') : null)) : null,
      upd.error ? el('div', { class: 'card-foot' }, el('div', { class: 'callout warn' }, icon('circle-alert', 'sm'), upd.error)) : null,
      list.length ? simpleTable(['Package', 'Installed', 'New', 'Status', ''], list.map((u) => el('tr', {},
        el('td', { class: 'name' }, u.title, u.severity || u.mayRestart ? el('span', { class: 'sub-line' },
          u.severity ? el('span', { class: 'pill warn' }, 'Security') : null, u.severity && u.mayRestart ? ' ' : null, u.mayRestart ? 'Needs a restart' : null) : null),
        el('td', {}, u.currentVersion ?? '–'), el('td', {}, u.availableVersion ?? '–'), el('td', {}, pill(u)),
        el('td', { class: 'actions-cell' }, admin && can(u) ? el('button', { type: 'button', class: 'btn small', onclick: () => install([u]) }, u.approvalStatus === 'failed' ? 'Try again' : 'Install') : null))))
        : el('div', { class: 'empty-state' }, icon('circle-check'), el('strong', {}, 'Nothing waiting'), el('span', {}, 'Every package is up to date.')));
  }

  function updatesPane(d, upd) {
    const admin = canAct();
    const waiting = upd.updates.filter((u) => u.approvalStatus !== 'approved' && u.approvalStatus !== 'declined');
    const head = el('div', { class: 'card-head' },
      el('div', {}, el('h2', {}, upd.updates.length ? `${plural(upd.updates.length, 'update')} waiting` : 'Up to date'),
        el('p', { class: 'muted small' }, upd.scannedAt ? `Last checked ${ago(upd.scannedAt).toLowerCase()}` : 'Not checked yet. Choose Scan now.')),
      admin && waiting.length > 1 ? el('button', { type: 'button', class: 'btn small primary', onclick: async () => {
        await approve(waiting.map((u) => ({ kind: u.kind, key: u.key, deviceIds: [d.id] })));
        openDevice(d.id);
      } }, `Approve all ${waiting.length}`) : null);
    const home = /\bHome\b/i.test(d.osName ?? '');
    return el('div', { class: 'card' }, head,
      el('div', { class: 'card-foot' }, el('div', { class: 'callout info' }, icon('layers', 'sm'), el('span', {},
        upd.ringId ? ['Update ring: ', el('a', { href: `#ring/${upd.ringId}` }, el('strong', {}, upd.ring)), `. ${upd.ringWhy ?? ''}${upd.ringWhy && !/[.!?]$/.test(upd.ringWhy) ? '.' : ''}`] : upd.ringWhy ?? 'No update ring covers this PC. Updates wait for you to approve them.'))),
      upd.windowsManaged ? el('div', { class: 'card-foot' }, el('div', { class: `callout ${home ? 'warn' : 'info'}` }, icon(home ? 'circle-alert' : 'lock', 'sm'),
        home ? `Only DeviceHaven installs Windows updates on this PC. It runs Windows Home, where Microsoft doesn't officially support that, so check that Settings has no "Check for updates" button here.`
          : 'Only DeviceHaven installs Windows updates on this PC. Windows won\'t install them on its own and the update buttons in Settings are off; approve updates here or on the Updates page.')) : null,
      upd.rebootPending ? el('div', { class: 'card-foot' }, el('div', { class: 'callout warn' }, icon('rotate-ccw', 'sm'), 'Windows says this PC needs a restart to finish installing updates.')) : null,
      upd.error ? el('div', { class: 'card-foot' }, el('div', { class: 'callout warn' }, icon('circle-alert', 'sm'), upd.error)) : null,
      upd.updates.length ? simpleTable(['Update', 'Type', 'Details', 'Status', ''], upd.updates.map((u) => el('tr', {},
        el('td', { class: 'name' }, u.title),
        el('td', {}, u.kind === 'app' ? 'App' : 'Windows'),
        el('td', {}, u.kind === 'app' ? `${u.currentVersion ?? '?'} → ${u.availableVersion ?? '?'}` : [u.kb, u.severity].filter(Boolean).join(', ') || '–'),
        el('td', {}, u.approvalStatus === 'approved' ? el('span', { class: 'pill approved' }, 'Approved')
          : u.approvalStatus === 'failed' ? el('span', { class: 'pill failed', title: u.approvalMessage ?? '' }, 'Failed')
          : u.approvalStatus === 'declined' ? el('span', { class: 'pill paused', title: 'Declined on the Updates page' }, 'Declined') : el('span', { class: 'pill' }, 'Waiting')),
        el('td', { class: 'actions-cell' }, u.approvalStatus === 'approved' || u.approvalStatus === 'declined' || !admin ? null : el('button', { type: 'button', class: 'btn small', onclick: async () => {
          await approve([{ kind: u.kind, key: u.key, deviceIds: [d.id] }]);
          openDevice(d.id);
        } }, 'Approve')))))
        : el('div', { class: 'empty-state' }, icon('circle-check'), el('strong', {}, 'Nothing waiting'), el('span', {}, 'Apps and Windows are up to date on this PC.')));
  }

  function softwarePane(inv) {
    if (!inv) return noInventory();
    const rows = inv.apps.map((a) => ({ text: `${a.name} ${a.publisher ?? ''}`.toLowerCase(), row: el('tr', {},
      el('td', { class: 'name' }, a.name), el('td', {}, a.version ?? '–'), el('td', {}, a.publisher ?? '–')) }));
    const filter = el('input', { type: 'search', placeholder: 'Filter programs', 'aria-label': 'Filter programs' });
    filter.addEventListener('input', () => { const t = filter.value.trim().toLowerCase(); rows.forEach((r) => { r.row.hidden = !!t && !r.text.includes(t); }); });
    return el('div', { class: 'card' },
      el('div', { class: 'card-head' }, el('h2', {}, `Installed programs (${inv.apps.length})`), el('label', { class: 'search' }, filter)),
      simpleTable(['Name', 'Version', 'Publisher'], rows.map((r) => r.row)));
  }

  function hardwarePane(inv) {
    if (!inv) return noInventory();
    const windows = !inv.linux && !inv.mac;
    const cards = [cardWith('Disks', null, simpleTable(['Drive', 'Size', 'Free', windows ? 'BitLocker' : null].filter(Boolean), inv.disks.map((k) => el('tr', {},
      el('td', { class: 'name' }, k.name), el('td', {}, bytes(k.sizeBytes)), el('td', {}, bytes(k.freeBytes)),
      !windows ? null : el('td', {}, k.bitLockerOn == null ? 'Unknown' : k.bitLockerOn ? el('span', { class: 'pill ok' }, 'On') : el('span', { class: 'pill' }, 'Off'))))))];
    if (inv.linux?.pools?.length) cards.push(cardWith('Storage pools', 'ZFS and software RAID', simpleTable(['Pool', 'Kind', 'State', 'Notes'], inv.linux.pools.map((p) => el('tr', {},
      el('td', { class: 'name' }, p.name), el('td', {}, p.kind), el('td', { class: p.healthy ? '' : 'bad-cell' }, p.state), el('td', {}, p.detail ?? '–'))))));
    if (inv.drives?.length) cards.push(cardWith('Drive health', inv.linux?.driveNote ?? null, simpleTable(['Drive', 'Type', 'Size', 'Health', 'Wear', 'Read errors'], inv.drives.map((x) => el('tr', {},
      el('td', { class: 'name' }, x.name), el('td', {}, [x.mediaType, x.busType].filter(Boolean).join(', ') || '–'), el('td', {}, bytes(x.sizeBytes)),
      el('td', { class: x.health === 'Healthy' || x.health === 'Unknown' ? '' : 'bad-cell' }, x.health),
      el('td', { class: x.wearPercent >= 90 ? 'bad-cell' : '' }, x.wearPercent == null ? '–' : `${x.wearPercent}%`),
      el('td', { class: x.readErrors > 0 ? 'bad-cell' : '' }, x.readErrors ?? '–'))))));
    if (inv.batteries?.length) cards.push(cardWith('Battery', null, simpleTable(['Battery', 'Health', 'Holds now', 'When new', 'Charge cycles'], inv.batteries.map((b) => el('tr', {},
      el('td', { class: 'name' }, b.name),
      el('td', { class: b.healthPercent != null && b.healthPercent < 60 ? 'bad-cell' : '' }, b.healthPercent == null ? 'Unknown' : `${b.healthPercent}%`),
      el('td', {}, b.fullChargeCapacityMwh ? `${(b.fullChargeCapacityMwh / 1000).toFixed(1)} Wh` : '–'),
      el('td', {}, b.designCapacityMwh ? `${(b.designCapacityMwh / 1000).toFixed(1)} Wh` : '–'),
      el('td', {}, b.cycleCount ?? '–'))))));
    if (inv.networks?.length) cards.push(cardWith('Network', null, simpleTable(['Adapter', 'Type', 'IPv4', 'Gateway', 'MAC address', 'Speed'], inv.networks.map((n) => el('tr', {},
      el('td', { class: 'name' }, n.name), el('td', {}, n.type), el('td', {}, n.ipv4?.join(', ') || '–'),
      el('td', {}, n.gateway ?? '–'), el('td', {}, n.macAddress ?? '–'),
      el('td', {}, n.speedMbps ? (n.speedMbps >= 1000 ? `${n.speedMbps / 1000} Gbps` : `${n.speedMbps} Mbps`) : '–'))))));
    return el('div', {}, ...cards);
  }

  /** Is this PC healthy, and if not, why? Loaded on its own, so the rest of the page doesn't wait for it. */
  function diagnosticsPane(d) {
    const pane = el('div', {}, el('div', { class: 'card' }, el('p', { class: 'empty' }, 'Checking…')));
    const looks = { ok: ['circle-check', 'ico-ok', 'Healthy'], warning: ['triangle-alert', 'ico-warn', 'Warning'], problem: ['circle-x', 'ico-bad', 'Problem'], unknown: ['circle-dashed', '', 'Not known'] };
    const load = async () => {
      const r = await api(`devices/${d.id}/diagnostics`).catch(() => null);
      if (!r) { pane.replaceChildren(el('div', { class: 'card' }, el('p', { class: 'empty' }, 'The checks couldn\'t be loaded.'))); return; }
      const order = { problem: 0, warning: 1, unknown: 2, ok: 3 };
      const head = el('div', { class: 'card-head' },
        el('div', {}, el('h2', {}, r.summary), el('p', { class: 'muted small' }, 'From what the server knows about this PC. Works while it\'s off, too.')),
        el('button', { type: 'button', class: 'btn small', onclick: load }, icon('refresh-cw'), 'Check again'));
      pane.replaceChildren(
        el('div', { class: 'card' }, head, el('div', { class: 'list-rows diag' }, ...[...r.checks].sort((a, b) => order[a.state] - order[b.state]).map((c) => {
          const [name, cls, label] = looks[c.state] ?? looks.unknown;
          return el('div', { class: 'list-row' }, icon(name, cls), el('div', { class: 'grow' },
            el('strong', {}, c.title, el('span', { class: 'sr-only' }, ` (${label})`)), el('span', { class: 'sub-line' }, c.detail), c.fix ? el('span', { class: 'sub-line fix' }, c.fix) : null));
        }))),
        r.failedJobs.length ? cardWith('Failed jobs', 'In the last 14 days, newest first.', simpleTable(['When', 'Job', 'Why'], r.failedJobs.map((j) =>
          el('tr', {}, el('td', {}, ago(j.at)), el('td', { class: 'name' }, jobNames[j.kind] ?? j.kind), el('td', {}, j.message ?? 'No reason given'))))) : '');
    };
    load();
    return pane;
  }

  function activityPane(jobs) {
    const statusPillFor = (j) => {
      const text = { pending: 'Waiting for check-in', sent: 'Running', done: 'Done', failed: 'Failed' }[j.status] ?? j.status;
      return el('span', { class: `pill ${j.status === 'done' ? 'approved' : j.status === 'failed' ? 'failed' : ''}` }, text);
    };
    return cardWith('Recent jobs', 'Everything sent to this PC, newest first.', jobs.length
      ? simpleTable(['When', 'Job', 'Status', 'Result'], jobs.slice(0, 30).map((j) => el('tr', {},
        el('td', {}, ago(j.createdAt)), el('td', { class: 'name' }, jobNames[j.kind] ?? j.kind), el('td', {}, statusPillFor(j)), el('td', {}, j.result ?? ''))))
      : el('p', { class: 'empty' }, 'Nothing sent to this PC yet.'));
  }

  async function scanDevice(d) {
    await api(`devices/${d.id}/commands`, { method: 'POST', body: JSON.stringify({ kind: 'inventory.scan' }) });
    sendCommand(d.id, { kind: 'updates.scan' }, d.live ? `${d.hostname} is scanning now.` : `${d.hostname} will scan at its next check-in (within ${state.settings.checkInSeconds} seconds).`);
  }

  async function removeDevice(d) {
    if (!await ask(`Remove ${d.hostname}?`, 'It can no longer check in. To add it back, reinstall the agent with a new code.', { ok: 'Remove device', danger: true })) return;
    await api(`devices/${d.id}`, { method: 'DELETE' });
    toast(`Removed ${d.hostname}.`, 'ok');
    selected.delete(d.id);
    if (!$('view-device').hidden) location.hash = 'devices';
    loadDevices();
  }

  // ---------- Add devices ----------

  $('code-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const body = {
      maxUses: Number($('max-uses').value),
      validHours: Number($('valid-hours').value),
      note: $('note').value.trim() || null,
    };
    const r = await api('enrollment-codes', { method: 'POST', body: JSON.stringify(body) });
    $('r-code').textContent = r.code;
    $('r-url').textContent = r.serverUrl;
    $('r-fp').textContent = r.fingerprint;
    $('r-uses').textContent = r.maxUses === 1 ? '1 PC' : `Up to ${r.maxUses} PCs`;
    $('r-exp').textContent = new Date(r.expiresAt).toLocaleString();
    $('r-cmd').textContent = r.installCommand;
    $('r-cmd-net').textContent = r.internetInstallCommand ?? '';
    $('r-internet').hidden = !r.internetInstallCommand;
    $('r-linux').hidden = !r.linuxInstallCommand;
    $('r-cmd-linux').textContent = r.linuxInstallCommand ?? '';
    $('r-linux-net').hidden = !r.internetLinuxInstallCommand;
    $('r-cmd-linux-net').textContent = r.internetLinuxInstallCommand ?? '';
    $('r-mac').hidden = !r.macInstallCommand;
    $('r-cmd-mac').textContent = r.macInstallCommand ?? '';
    $('r-mac-net').hidden = !r.internetMacInstallCommand;
    $('r-cmd-mac-net').textContent = r.internetMacInstallCommand ?? '';
    $('r-no-internet').hidden = !!r.internetInstallCommand;
    $('code-result').hidden = false;
    $('code-wait').hidden = true;
    toast('Code created. Copy the install command now: the code can\'t be shown again.', 'ok');
    loadCodes();
  });

  // Codes handed out recently, and whether a PC ever used them.
  async function loadCodes() {
    const codes = await api('enrollment-codes').catch(() => []);
    $('codes-card').hidden = codes.length === 0;
    const now = Date.now();
    $('codes').replaceChildren(...codes.map((c) => {
      const expired = new Date(c.expiresAt).getTime() <= now;
      const unused = c.uses === 0;
      const status = c.uses >= c.maxUses ? el('span', { class: 'pill ok' }, 'Used')
        : unused && expired ? el('span', { class: 'pill failed', title: 'No PC enrolled with this code before it expired. If you installed the agent with it, that PC couldn\'t reach the server.' }, 'Expired, never used')
        : expired ? el('span', { class: 'pill paused' }, 'Expired')
        : unused && now - new Date(c.createdAt).getTime() > 30 * 60_000
          ? el('span', { class: 'pill warn', title: 'Made over 30 minutes ago and no PC has used it yet. If you already installed the agent with it, that PC can\'t reach the server.' }, 'Not used yet')
          : el('span', { class: 'pill' }, 'Waiting');
      return el('tr', {},
        el('td', { class: 'name' }, c.note || 'No note'),
        el('td', {}, ago(c.createdAt)),
        el('td', { title: c.lastUsedBy ? `Last used by ${c.lastUsedBy}` : '' }, `${c.uses} of ${c.maxUses}${c.lastUsedBy ? ` (${c.lastUsedBy})` : ''}`),
        el('td', {}, status),
        el('td', { class: 'actions-cell' }, expired || c.uses >= c.maxUses ? null : el('button', { type: 'button', class: 'btn small', onclick: async () => {
          if (!await ask('Cancel this code?', 'PCs that haven\'t enrolled with it yet won\'t be able to.', { ok: 'Cancel code', danger: true })) return;
          await api(`enrollment-codes/${c.id}`, { method: 'DELETE' });
          toast('Code cancelled.', 'ok');
          loadCodes();
        } }, 'Cancel')));
    }));
  }

  async function copyText(text, what) {
    try { await navigator.clipboard.writeText(text); toast(`${what} copied.`, 'ok'); }
    catch { toast('Your browser blocked the copy. Select the text and copy it instead.', 'error'); }
  }
  $('copy-cmd-net').addEventListener('click', () => copyText($('r-cmd-net').textContent, 'Install command'));

  async function loadAgentUpdates() {
    const u = state.agentUpdates = await api('agent-updates');
    $('au-version').textContent = u.available ? `Agent ${u.available.version}` : 'None (this server carries no agent installer)';
    $('au-outdated').textContent = u.available ? `${u.outdated} of ${u.total}` : '–';
    document.querySelectorAll('input[name=au-mode]').forEach((r) => { r.checked = r.value === u.mode; r.disabled = !isFullAdmin(); });
  }

  $('agent-update-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const mode = document.querySelector('input[name=au-mode]:checked')?.value;
    if (!mode) return;
    await api('agent-updates', { method: 'PUT', body: JSON.stringify({ mode }) });
    toast('Agent update setting saved.', 'ok');
    loadAgentUpdates();
  });

  // Network settings: home address, where the console opens from, trusted proxies.
  async function loadServerAddresses() {
    const n = await api('server/network').catch(() => null);
    if (!n) return;
    state.network = n;
    $('sa-home-url').value = n.homeUrl ?? '';
    $('sa-home-url').placeholder = n.homeUrl ? '' : n.effectiveHomeUrl;
    $('sa-home-warn').hidden = !n.homeWarning;
    $('sa-home-warn').textContent = n.homeWarning ?? '';
    const cn = (n.consoleNetworks ?? n.effective?.consoleNetworks ?? '').trim().toLowerCase();
    $('sa-console-mode').value = !cn || cn === 'local' ? 'local' : cn === 'any' ? 'any' : 'custom';
    $('sa-console-custom').value = $('sa-console-mode').value === 'custom' ? (n.consoleNetworks ?? n.effective?.consoleNetworks ?? '') : '';
    $('sa-console-custom-wrap').hidden = $('sa-console-mode').value !== 'custom';
    $('sa-proxies').value = n.trustedProxies ?? '';
    const seen = n.proxiesSeen ?? [];
    $('sa-proxy-hint').hidden = seen.length === 0;
    if (seen.length) {
      $('sa-proxy-hint').replaceChildren(icon('info', 'sm'), el('span', { class: 'callout-text' },
        `Requests reach this server through a proxy at ${seen.join(', ')}. If that's your Cloudflare tunnel or Nginx Proxy Manager, trust it so DeviceHaven sees visitors' real addresses.`),
        isFullAdmin() ? el('button', { type: 'button', class: 'btn small', onclick: () => {
          const now = $('sa-proxies').value.split(/[\s,;]+/).filter(Boolean);
          $('sa-proxies').value = [...new Set([...now, ...seen])].join(', ');
        } }, 'Add to trusted') : null);
    }
    for (const id of ['sa-home-url', 'sa-console-mode', 'sa-console-custom', 'sa-proxies']) $(id).disabled = !isFullAdmin();
  }
  $('sa-console-mode').addEventListener('change', () => { $('sa-console-custom-wrap').hidden = $('sa-console-mode').value !== 'custom'; });

  $('address-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const mode = $('sa-console-mode').value;
    const consoleNetworks = mode === 'custom' ? $('sa-console-custom').value.trim() || null : mode === 'any' ? 'any' : null;
    if (mode === 'any' && !$('sa-proxies').value.trim() && !await ask('Open the console from anywhere?',
      'Anyone who can reach this server can then see the sign-in page. They still need a password and two-step code.', { ok: 'Open from anywhere' })) return;
    await api('server/network', { method: 'PUT', body: JSON.stringify({
      homeUrl: $('sa-home-url').value.trim() || null, consoleNetworks, trustedProxies: $('sa-proxies').value.trim() || null }) });
    const r = await api('server/internet-address', { method: 'PUT', body: JSON.stringify({ url: $('sa-internet').value.trim() || null }) });
    $('sa-internet').value = r.internetUrl ?? '';
    state.server = await api('server');
    await loadServerAddresses();
    toast('Saved. PCs pick up new addresses at their next check-in.', 'ok');
  });

  $('copy-cmd').addEventListener('click', () => copyText($('r-cmd').textContent, 'Install command'));
  $('copy-cmd-linux').addEventListener('click', () => copyText($('r-cmd-linux').textContent, 'Linux install command'));
  $('copy-cmd-linux-net').addEventListener('click', () => copyText($('r-cmd-linux-net').textContent, 'Linux install command'));
  $('copy-cmd-mac').addEventListener('click', () => copyText($('r-cmd-mac').textContent, 'Mac install command'));
  $('copy-cmd-mac-net').addEventListener('click', () => copyText($('r-cmd-mac-net').textContent, 'Mac install command'));

  // ---------- Settings ----------

  function fillSettings() {
    if (!state.settings) return;
    $('set-checkin').value = state.settings.checkInSeconds;
    $('set-inventory').value = state.settings.inventoryMinutes;
    $('set-jitter').value = state.settings.jitterPercent;
    $('set-updatescan').value = state.settings.updateScanHours;
    $('set-restart').value = state.settings.restartDeadlineHours;
    $('set-tray').checked = state.settings.showTrayIcon;
    if (state.server) {
      $('sa-port').textContent = state.server.agentPort ? String(state.server.agentPort) : 'Off';
      loadServerAddresses();
      $('sa-internet').value = state.server.internetUrl ?? '';
      $('sa-internet').disabled = !isFullAdmin();
    }
    $('set-live').checked = state.settings.liveConnection !== false;
    $('set-n-updates').checked = state.settings.notifyUpdates !== false;
    $('set-n-restart').checked = state.settings.notifyRestart !== false;
    $('set-n-health').checked = state.settings.notifyHealth !== false;
    $('set-n-messages').checked = state.settings.notifyMessages !== false;
  }

  $('settings-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    state.settings = await api('settings/agent', {
      method: 'PUT',
      body: JSON.stringify({
        ...state.settings,
        checkInSeconds: Number($('set-checkin').value),
        inventoryMinutes: Number($('set-inventory').value),
        jitterPercent: Number($('set-jitter').value),
        updateScanHours: Number($('set-updatescan').value),
        restartDeadlineHours: Number($('set-restart').value),
        showTrayIcon: $('set-tray').checked,
        liveConnection: $('set-live').checked,
        notifyUpdates: $('set-n-updates').checked,
        notifyRestart: $('set-n-restart').checked,
        notifyHealth: $('set-n-health').checked,
        notifyMessages: $('set-n-messages').checked,
      }),
    });
    fillSettings();
    toast('Agent settings saved. PCs pick them up at their next check-in.', 'ok');
  });

  // ---------- Windows app: name, logo, desktop icon, contact details ----------

  let waLogoUrl = null;
  function waPreview() {
    const name = $('wa-name').value.trim() || 'DeviceHaven';
    $('wa-prev-name').textContent = name;
    const accent = /^#[0-9a-f]{6}$/i.test($('wa-accent').value.trim()) ? $('wa-accent').value.trim() : '#0F6CBD';
    for (const box of [$('wa-logo'), $('wa-prev-logo')]) {
      box.style.backgroundColor = accent;
      box.replaceChildren(waLogoUrl ? el('img', { src: waLogoUrl, alt: '' }) : icon('shield-check'));
      box.classList.toggle('has-img', !!waLogoUrl);
    }
  }
  async function loadWindowsApp() {
    state.settings = await api('settings/agent');
    const a = state.settings.app ?? {};
    $('wa-name').value = a.name ?? '';
    $('wa-accent').value = a.accent ?? '';
    $('wa-accent-pick').value = (a.accent ?? '#0F6CBD').toLowerCase();
    $('wa-welcome').value = a.welcome ?? '';
    $('wa-desktop').checked = !!a.desktopIcon;
    $('wa-tray').checked = state.settings.showTrayIcon !== false;
    $('wa-phone').value = a.supportPhone ?? '';
    $('wa-email').value = a.supportEmail ?? '';
    $('wa-web').value = a.supportWeb ?? '';
    $('wa-hours').value = a.supportHours ?? '';
    $('wa-saved').hidden = true;
    await waLoadLogo();
  }
  // The logo as a data: address (the page's security rules don't allow blob: pictures).
  async function waLoadLogo() {
    const hash = state.settings.app?.logoSha256;
    waLogoUrl = null;
    if (hash) {
      try {
        const r = await fetch('/api/admin/settings/app-logo', { headers: { 'X-DeviceHaven': '1' } });
        if (r.ok) {
          const blob = await r.blob();
          waLogoUrl = await new Promise((resolve) => { const fr = new FileReader(); fr.onload = () => resolve(fr.result); fr.onerror = () => resolve(null); fr.readAsDataURL(blob); });
        }
      } catch { /* shown without it */ }
    }
    $('wa-logo-remove').hidden = !hash;
    waPreview();
  }
  for (const id of ['wa-name', 'wa-accent']) $(id).addEventListener('input', waPreview);
  $('wa-accent-pick').addEventListener('input', () => { $('wa-accent').value = $('wa-accent-pick').value.toUpperCase(); waPreview(); });
  $('wa-logo-upload').addEventListener('click', () => $('wa-logo-file').click());
  $('wa-logo-file').addEventListener('change', async () => {
    const f = $('wa-logo-file').files[0];
    $('wa-logo-file').value = '';
    if (!f) return;
    const saved = await api('settings/app-logo', { method: 'PUT', body: f, headers: { 'Content-Type': 'image/png' } });
    // Only the logo changes: anything typed in the form and not saved yet stays.
    state.settings.app = { ...(state.settings.app ?? {}), logoSha256: saved.app?.logoSha256 ?? null };
    toast('Logo saved. PCs pick it up at their next check-in.', 'ok');
    waLoadLogo();
  });
  $('wa-logo-remove').addEventListener('click', async () => {
    if (!await ask('Remove the logo?', 'PCs go back to the DeviceHaven shield.', { ok: 'Remove logo', danger: true })) return;
    await api('settings/app-logo', { method: 'DELETE' });
    state.settings.app = { ...(state.settings.app ?? {}), logoSha256: null };
    waLoadLogo();
  });
  $('wa-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const v = (id) => $(id).value.trim() || null;
    state.settings = await api('settings/agent', {
      method: 'PUT',
      body: JSON.stringify({
        ...state.settings,
        showTrayIcon: $('wa-tray').checked,
        app: {
          ...(state.settings.app ?? {}),
          name: v('wa-name'), accent: v('wa-accent'), welcome: v('wa-welcome'), desktopIcon: $('wa-desktop').checked,
          supportPhone: v('wa-phone'), supportEmail: v('wa-email'), supportWeb: v('wa-web'), supportHours: v('wa-hours'),
        },
      }),
    });
    await loadWindowsApp();
    $('wa-saved').hidden = false;
    toast('Windows app settings saved. PCs pick them up at their next check-in.', 'ok');
  });

  // ---------- Audit ----------

  const auditNames = {
    'admin_password.changed': ['A PC changed its admin password', 'key-round'], 'admin_password.failed': ['An admin password change failed', 'circle-alert'],
    'admin_password.rotate': ['Asked for a new admin password', 'key-round'], 'admin_password.viewed': ['Viewed an admin password', 'eye'],
    'agent_update.requested': ['Asked a PC to update its agent', 'download'], 'agent_updates.mode': ['Changed how agents update', 'settings'],
    'alerts.destination_added': ['Added an alert destination', 'send'], 'alerts.destination_deleted': ['Deleted an alert destination', 'trash-2'],
    'alerts.destination_enabled': ['Resumed an alert destination', 'play'], 'alerts.destination_paused': ['Paused an alert destination', 'pause'],
    'alerts.settings_changed': ['Changed alert settings', 'bell'], 'api_key.created': ['Created an API key', 'key-round'], 'api_key.deleted': ['Deleted an API key', 'trash-2'],
    'apps.install_sent': ['Sent app installs', 'download'], 'apps.uninstall_sent': ['Sent app removals', 'trash-2'],
    'server.update_started': ['Started a server update', 'server'], 'server.updated': ['Updated the server', 'server'], 'server.update_failed': ['A server update didn\'t finish', 'circle-alert'],
    'discovery.scanned': ['Scanned the network', 'radio-tower'], 'discovery.settings': ['Changed network discovery settings', 'settings'], 'discovery.pc_scan': ['Asked a PC to scan its network', 'radio-tower'],
    'discovery.renamed': ['Renamed a device found on the network', 'pencil'], 'discovery.ignored': ['Ignored a device on the network', 'ban'], 'discovery.unignored': ['Stopped ignoring a device on the network', 'eye'],
    'discovery.forgotten': ['Forgot a device found on the network', 'trash-2'], 'discovery.vendor_ignored': ['Ignored a maker\'s devices', 'ban'], 'discovery.vendor_unignored': ['Stopped ignoring a maker\'s devices', 'eye'],
    'discovery.unifi_saved': ['Connected UniFi', 'network'], 'discovery.unifi_removed': ['Removed UniFi', 'trash-2'],
    'backup.created': ['Made a backup', 'database-backup'], 'backup.downloaded': ['Downloaded a backup', 'download'], 'backup.failed': ['A backup failed', 'circle-alert'],
    'rollout.started': ['Started a staged rollout', 'play'], 'rollout.next_stage': ['Moved a rollout to its next stage', 'skip-forward'], 'rollout.finished': ['Finished a staged rollout', 'circle-check'],
    'rollout.auto_paused': ['A rollout paused itself', 'circle-alert'], 'rollout.paused': ['Paused a rollout', 'pause'], 'rollout.resumed': ['Continued a rollout', 'play'], 'rollout.settings': ['Changed staged rollouts', 'settings'],
    'backup.tested': ['Tested a backup', 'circle-check'], 'backup.test_failed': ['A backup test failed', 'circle-alert'],
    'backup.restore_started': ['Started restoring a backup', 'rotate-ccw'], 'backup.restored': ['Restored a backup', 'rotate-ccw'],
    'backup.schedule_changed': ['Changed scheduled backups', 'calendar-clock'], 'bitlocker.key_viewed': ['Viewed a BitLocker recovery key', 'eye'],
    'catalog.added': ['Added an app to the catalog', 'plus'], 'catalog.removed': ['Took an app out of the catalog', 'trash-2'],
    'catalog.self_service_off': ['Stopped offering an app to every PC', 'app-window'], 'catalog.self_service_on': ['Made an app Available to every PC', 'app-window'], 'apps.assignments': ['Changed an app\'s assignments', 'app-window'],
    'device.enrolled': ['A PC enrolled', 'monitor'], 'device.group_changed': ['Moved a PC to another group', 'layers'], 'device.revoked': ['Removed a PC', 'trash-2'],
    'device.wake': ['Sent a wake-up', 'power'], 'enroll.rejected': ['Refused a PC\'s enrolment', 'circle-alert'], 'enrollment_code.created': ['Created an enrolment code', 'key-round'],
    'group.created': ['Created a group', 'layers'], 'group.deleted': ['Deleted a group', 'trash-2'], 'group.policy_changed': ['Changed a group\'s rules', 'layers'],
    'imaging.build_failed': ['An image build failed', 'circle-alert'], 'imaging.build_sent': ['Started an image build', 'disc-3'], 'imaging.built': ['Built an image', 'disc-3'],
    'imaging.drivers_added': ['Added drivers', 'upload'], 'imaging.drivers_fetch': ['Asked a PC to get a driver pack', 'download'], 'imaging.drivers_checked': ['Checked for newer driver packs', 'refresh-cw'], 'imaging.drivers_deleted': ['Deleted drivers', 'trash-2'], 'imaging.image_created': ['Made an image', 'disc-3'],
    'imaging.image_deleted': ['Deleted an image', 'trash-2'], 'imaging.image_updated': ['Changed an image', 'disc-3'], 'imaging.inspect_sent': ['Asked a PC to read an image\'s apps', 'scan-search'],
    'imaging.network_approved': ['Approved a network install', 'disc-3'], 'imaging.network_failed': ['A network install failed', 'circle-alert'],
    'imaging.network_hello': ['A PC started from the network', 'disc-3'], 'imaging.network_installed': ['Finished a network install', 'circle-check'],
    'imaging.network_off': ['Turned network installs off', 'disc-3'], 'imaging.network_on': ['Turned network installs on', 'disc-3'],
    'imaging.network_rejected': ['Cancelled a network install', 'x'], 'imaging.source_added': ['Uploaded a Windows ISO', 'upload'],
    'imaging.source_deleted': ['Deleted a Windows ISO', 'trash-2'], 'imaging.usb_downloaded': ['Downloaded USB files', 'download'], 'imaging.boot_stick_downloaded': ['Downloaded the USB boot stick', 'download'],
    'mfa.enrolled': ['Set up two-step sign-in', 'shield-check'], 'package.added': ['Uploaded a package', 'package'], 'package.deleted': ['Deleted a package', 'trash-2'],
    'package.install_sent': ['Sent a package install', 'download'], 'package.new_version': ['Uploaded a new package version', 'upload'],
    'package.uninstall_sent': ['Sent a package removal', 'trash-2'], 'package.updated': ['Changed a package', 'package'], 'password.changed': ['Changed their password', 'key-round'],
    'remote.clipboard_read': ['Copied a PC\'s clipboard', 'copy'], 'remote.clipboard_sent': ['Pasted to a PC\'s clipboard', 'copy'], 'remote.ctrl_alt_del': ['Sent Ctrl+Alt+Del', 'screen-share'],
    'remote.ended': ['Ended a remote session', 'screen-share'], 'remote.file_sent': ['Sent a file to a PC', 'send'], 'remote.no_answer': ['A remote request got no answer', 'screen-share'],
    'remote.refused': ['A remote request was refused at the PC', 'circle-alert'], 'remote.requested': ['Asked to connect to a PC', 'screen-share'], 'remote.started': ['Started a remote session', 'screen-share'],
    'schedule.created': ['Made a scheduled job', 'calendar-clock'], 'schedule.deleted': ['Deleted a scheduled job', 'trash-2'], 'schedule.ran': ['A scheduled job ran', 'calendar-clock'],
    'schedule.run_now': ['Ran a scheduled job now', 'play'], 'schedule.updated': ['Changed a scheduled job', 'calendar-clock'],
    'script.changed': ['Changed a script', 'square-terminal'], 'script.created': ['Saved a new script', 'square-terminal'], 'script.deleted': ['Deleted a script', 'trash-2'],
    'script.run': ['Ran a script', 'square-terminal'], 'selfservice.install': ['Installed an app someone picked on their PC', 'app-window'], 'selfservice.refused': ['An app someone picked on their PC was refused', 'circle-alert'],
    'server.internet_address': ['Changed the internet address', 'settings'], 'settings.agent.changed': ['Changed agent settings', 'settings'],
    'setup.bad_code': ['Someone entered a wrong setup code', 'circle-alert'], 'signin.code_failed': ['Wrong two-step code', 'circle-alert'], 'signin.failed': ['Wrong password', 'circle-alert'],
    'signin.locked': ['Account locked after wrong passwords', 'lock'], 'signin.ok': ['Signed in', 'user'],
    'updates.approved': ['Approved updates', 'circle-check'], 'updates.auto_approved': ['Group rules approved updates', 'circle-check'],
    'user.created': ['Added a technician', 'user-plus'], 'user.deleted': ['Removed a technician', 'trash-2'], 'user.mfa_reset': ['Reset someone\'s two-step sign-in', 'shield'],
    'user.password_reset': ['Reset someone\'s password', 'key-round'], 'user.reset_from_server': ['Reset an account on the server', 'key-round'], 'user.role_changed': ['Changed someone\'s role', 'users'],
    'shell.requested': ['Asked to open PowerShell on a PC', 'square-terminal'], 'shell.started': ['Opened PowerShell on a PC', 'square-terminal'],
    'shell.ended': ['Closed a PowerShell session', 'square-terminal'], 'shell.no_answer': ['A PowerShell session got no answer', 'circle-alert'],
    'shell.command': ['Ran a PowerShell command', 'square-terminal'], 'shell.file_downloaded': ['Downloaded a file from a PC', 'download'],
    'shell.file_uploaded': ['Sent a file to a PC', 'upload'], 'shell.deleted': ['Deleted a file or folder on a PC', 'trash-2'],
    'shell.renamed': ['Renamed a file or folder on a PC', 'pencil'], 'shell.folder_created': ['Made a folder on a PC', 'folder'],
    'asset.changed': ['Changed a PC\'s asset details', 'pencil'],
    'defender.action': ['Started a Defender action', 'shield'],
    'command.notify': ['Sent a message', 'message-square'], 'command.restart.request': ['Requested a restart', 'rotate-ccw'],
    'command.updates.scan': ['Asked for an update scan', 'scan-search'], 'command.inventory.scan': ['Asked for an inventory scan', 'scan-search'],
  };
  const guid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

  /** An audit entry in plain words. */
  function auditText(a) {
    const [text, name] = auditNames[a.action] ?? [a.action.replace(/^command\./, 'Sent ').replace(/[._]/g, ' ').replace(/^./, (c) => c.toUpperCase()), 'activity'];
    let target = a.target ?? '';
    if (guid.test(target)) target = state.devices.find((d) => d.id === target)?.hostname ?? 'A removed PC';
    target = target.replace(/^(\d+) device\(s\)$/, (_, n) => plural(Number(n), 'PC'));
    return { text, icon: name, target };
  }

  async function loadAudit() {
    state.audit = await api('audit?take=300');
    renderAudit();
    if (state.server) {
      $('i-url').textContent = state.server.serverUrl;
      $('i-fp').textContent = state.server.fingerprint;
    }
  }

  function renderAudit() {
    const term = $('audit-filter').value.trim().toLowerCase();
    const rows = (state.audit ?? []).map((a) => ({ a, t: auditText(a) }))
      .filter(({ a, t }) => !term || `${a.actor} ${t.text} ${t.target} ${a.detail ?? ''} ${a.action}`.toLowerCase().includes(term));
    $('audit').replaceChildren(...rows.map(({ a, t }) => el('tr', {},
      el('td', { title: new Date(a.at).toLocaleString() }, ago(a.at), el('span', { class: 'sub-line' }, new Date(a.at).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' }))),
      el('td', { class: 'name' }, a.actor),
      el('td', {}, el('span', { class: 'event' }, icon(t.icon, 'sm'), t.text)),
      el('td', {}, t.target),
      el('td', { class: 'small muted pre-line' }, a.detail ?? ''))));
  }
  $('audit-filter').addEventListener('input', renderAudit);

  // ---------- Theme ----------

  // ---------- Security score ----------

  const policyText = { none: '–', waiting: 'Waiting for the PC', errors: 'Some failed', applied: 'Applied' };

  async function loadSecurity() {
    const r = await api('security');
    const failing = r.devices.filter((d) => d.score != null && d.score < 60).length;
    state.security = r;
    const good = r.devices.filter((d) => d.score != null && d.score >= 80).length;
    const stat = (name, label, value, cls, note) => el('div', { class: 'card stat' }, el('div', { class: 'label' }, icon(name), label), el('div', { class: `value ${cls}` }, value), el('div', { class: 'note' }, note));
    $('sec-stats').replaceChildren(
      stat('shield-check', 'Average score', r.average != null ? `${r.average}` : '–', scoreClass(r.average), 'Out of 100'),
      stat('circle-check', 'Good (80 and up)', String(good), good ? 'ok' : '', `Of ${plural(r.devices.length, 'PC')}`),
      stat('triangle-alert', 'At risk (under 60)', String(failing), failing ? 'bad' : '', failing ? 'Fix these first' : 'None'));
    $('sec-checks').replaceChildren(...[...r.checks].sort((a, b) => b.failed - a.failed).map((c) => el('tr', {},
      el('td', { class: 'name' }, c.title),
      el('td', {}, el('span', { class: c.passed ? 'result-ok' : 'muted' }, String(c.passed))),
      el('td', {}, el('span', { class: c.failed ? 'result-bad' : 'muted' }, String(c.failed)), c.unknown ? el('span', { class: 'sub-line' }, `${c.unknown} unknown`) : null),
      el('td', { class: 'muted small' }, c.fix))));
    $('sec-devices').replaceChildren(...[...r.devices].sort((a, b) => (a.score ?? 101) - (b.score ?? 101)).map((d) => clickableRow(el('tr', {},
      el('td', {}, el('a', { class: 'name', href: `#device/${d.id}` }, d.hostname)),
      el('td', {}, scoreBadge(d.score, d.score == null ? 'This PC hasn\'t reported enough yet (it may need the newer agent).' : null)),
      el('td', {}, d.group),
      el('td', {}, policyText[d.policy] ?? d.policy),
      el('td', { class: 'muted small' }, d.failing.join(', ') || 'Nothing')), () => openDevice(d.id))));
  }

  $('key-find').addEventListener('submit', async (e) => {
    e.preventDefault();
    const found = await api(`recovery-keys?id=${encodeURIComponent($('key-id').value.trim())}`);
    $('key-results').replaceChildren(found.length === 0 ? el('div', { class: 'callout' }, icon('info', 'sm'), 'No saved key starts with that.')
      : el('div', { class: 'table-wrap bordered' }, el('table', {}, el('tbody', {}, ...found.map((k) => {
        const out = el('code', {}, '');
        return el('tr', {},
          el('td', {}, el('span', { class: 'name' }, k.hostname), el('span', { class: 'sub-line' }, `Drive ${k.volume}, key ID ${k.protectorId}${k.removedAt ? ' (replaced)' : ''}`), out),
          el('td', { class: 'actions-cell' }, canAct() ? el('button', { class: 'btn small', type: 'button', onclick: async () => { out.textContent = (await revealKey(k.deviceId, k.protectorId)) ?? ''; } }, icon('eye'), 'Show key') : null));
      })))));
  });
  $('key-open').addEventListener('click', () => { $('key-results').replaceChildren(); $('key-id').value = ''; openDrawer($('key-find'), 'Find a BitLocker recovery key'); });

  async function revealKey(deviceId, protectorId) {
    const r = await api(`devices/${deviceId}/recovery-keys/${encodeURIComponent(protectorId)}/reveal`, { method: 'POST' });
    return r.password;
  }

  // ---------- Backup & restore ----------

  async function loadBackup() {
    const r = await api('backup/schedule');
    const s = r.schedule;
    $('bs-hour').replaceChildren(...Array.from({ length: 24 }, (_, h) => el('option', { value: h }, `${String(h).padStart(2, '0')}:00`)));
    $('bs-on').checked = s.enabled;
    $('bs-hour').value = String(s.hour);
    $('bs-keep').value = s.keep;
    $('bs-folder').value = s.folder ?? '';
    $('bs-folder').placeholder = r.folder;
    $('bs-packages').checked = s.includePackages;
    $('bs-password').value = '';
    $('bs-password').placeholder = r.hasPassword ? 'Unchanged' : 'At least 12 characters';
    $('bs-password-hint').textContent = r.hasPassword ? 'Saved (encrypted). Type a new one to change it.' : 'Needed for scheduled backups. Keep a copy: you need it to restore.';
    showBackupTest(r.lastTest);
    $('bs-files').replaceChildren(...(r.files.length ? r.files.map((f) => el('tr', {},
      el('td', {}, f.name), el('td', {}, bytes(f.sizeBytes)), el('td', {}, ago(f.createdAt)),
      el('td', { class: 'actions-cell' }, el('button', { type: 'button', class: 'btn small', onclick: (e) => testBackup(f.name, e.currentTarget) }, icon('circle-check'), 'Test'), ' ',
        el('a', { class: 'btn small', href: `/api/admin/backup/files/${encodeURIComponent(f.name)}`, download: f.name }, icon('download'), 'Download'))))
      : [el('tr', {}, el('td', { colspan: 4, class: 'muted' }, 'None yet.'))]));
  }

  function showBackupTest(t) {
    $('bs-test').hidden = !t;
    if (!t) return;
    $('bs-test').className = `callout ${t.ok ? 'info' : 'bad'}`;
    $('bs-test').replaceChildren(icon(t.ok ? 'circle-check' : 'circle-alert', 'sm'), el('span', {},
      el('strong', {}, t.ok ? 'The last test passed. ' : 'The last test failed. '),
      `${t.file}, tested ${ago(t.at).toLowerCase()}: ${t.message}${t.devices != null ? ` ${plural(t.devices, 'device')} in it.` : ''}`));
  }

  /** Proves a saved backup can be restored. Asks for its password only when the saved one doesn't open it. */
  async function testBackup(name, button) {
    button.disabled = true;
    const run = (password) => api(`backup/files/${encodeURIComponent(name)}/test`, { method: 'POST', body: JSON.stringify({ password }) });
    try {
      let t = await run(null);
      if (!t.ok && /^Wrong password/.test(t.message)) {
        const answer = askText('This backup has another password', 'Its password');
        $('cf-text').querySelector('input').type = 'password';
        $('cf-ok').textContent = 'Test';
        const password = await answer;
        if (password) t = await run(password);
      }
      showBackupTest(t);
      toast(t.ok ? 'This backup can be restored.' : `This backup can't be restored: ${t.message}`, t.ok ? 'ok' : 'error');
    } finally { button.disabled = false; }
  }

  $('backup-now').addEventListener('submit', async (e) => {
    e.preventDefault();
    const res = await fetch('/api/admin/backup', {
      method: 'POST', credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', 'X-DeviceHaven': '1' },
      body: JSON.stringify({ password: $('bk-password').value, includePackages: $('bk-packages').checked }),
    });
    if (!res.ok) { toast((await res.json().catch(() => ({}))).message ?? 'The backup failed.', 'error'); return; }
    const name = /filename="?([^";]+)/.exec(res.headers.get('Content-Disposition') ?? '')?.[1] ?? 'DeviceHaven.dhbackup';
    const url = URL.createObjectURL(await res.blob());
    el('a', { href: url, download: name }).click();
    setTimeout(() => URL.revokeObjectURL(url), 10000);
    $('bk-password').value = '';
    toast('Backup downloaded. Keep the password safe: it can\'t be recovered.', 'ok');
  });

  $('backup-schedule').addEventListener('submit', async (e) => {
    e.preventDefault();
    await api('backup/schedule', { method: 'PUT', body: JSON.stringify({
      enabled: $('bs-on').checked, folder: $('bs-folder').value.trim() || null, hour: Number($('bs-hour').value),
      keep: Number($('bs-keep').value), includePackages: $('bs-packages').checked, password: $('bs-password').value || null,
    }) });
    toast('Backup schedule saved.', 'ok');
    await loadBackup();
  });

  $('bs-run').addEventListener('click', async () => {
    $('bs-run').disabled = true;
    try { await api('backup/run', { method: 'POST' }); toast('Backup saved.', 'ok'); await loadBackup(); }
    finally { $('bs-run').disabled = false; }
  });

  $('backup-restore').addEventListener('submit', async (e) => {
    e.preventDefault();
    const file = $('rs-file').files[0];
    if (!file) return;
    if (!await ask(`Replace everything on this server with ${file.name}?`, 'Every device, setting and key is replaced by the backup\'s. The server restarts to finish.', { ok: 'Restore and restart', danger: true })) return;
    const xhr = new XMLHttpRequest();
    xhr.open('POST', '/api/admin/backup/restore');
    xhr.setRequestHeader('X-DeviceHaven', '1');
    xhr.setRequestHeader('X-Backup-Password', $('rs-password').value);
    xhr.setRequestHeader('Content-Type', 'application/octet-stream');
    $('rs-progress').hidden = false;
    xhr.upload.onprogress = (p) => { if (p.lengthComputable) $('rs-progress').value = Math.round(100 * p.loaded / p.total); };
    xhr.onload = () => {
      $('rs-progress').hidden = true;
      let body = {};
      try { body = JSON.parse(xhr.responseText); } catch { /* not JSON */ }
      if (xhr.status !== 200) { toast(body.message ?? 'The restore failed.', 'error'); return; }
      toast(`Restoring the backup from ${body.machine} (${new Date(body.createdAt).toLocaleString()}). The server is restarting, and this page reloads in a minute.`, 'ok', true);
      setTimeout(() => location.reload(), 60000);
    };
    xhr.onerror = () => { $('rs-progress').hidden = true; toast('The upload failed.', 'error'); };
    xhr.send(file);
  });

  // ---------- Server updates ----------
  // New DeviceHaven releases, and updating this server. The server can't install anything itself (it runs as its own
  // account): it makes a backup, then asks the package's root helper, which downloads and checks the release, installs
  // it and puts the old version back if the server doesn't come back. This page follows it through the restart.

  const SU_STEPS = [['backup', 'Back up this server'], ['downloading', 'Download from GitHub'], ['checking', 'Check it against SHA256SUMS'],
    ['installing', 'Install'], ['restarting', 'Restart and check the server answers']];
  const SU_AT = { backup: 0, requested: 1, downloading: 1, checking: 2, installing: 3, restarting: 4, 'rolling-back': 4 };
  let suTimer = null;
  let suStatus = null;
  let suWatching = false;
  const suLoadedVersion = () => state.server?.version;

  function showUpdateBadge(r) {
    const on = !!r?.updateAvailable && isFullAdmin();
    const running = r?.run && r.run.ok == null;
    $('top-update').hidden = !on && !running;
    $('top-update-text').textContent = running ? 'Updating the server' : `DeviceHaven ${r?.latest ?? ''} is out`;
    $('nav-serverupdates').hidden = !on;
    $('nav-serverupdates').textContent = on ? 'New' : '';
  }

  async function loadUpdateBadge() {
    if (!isFullAdmin()) { $('top-update').hidden = true; return; }
    try { showUpdateBadge(await api('server/updates')); } catch { /* shown on the page */ }
  }

  async function loadServerUpdates() {
    if (!isFullAdmin()) return;
    drawServerUpdates(await api('server/updates'));
  }

  function suStep(key, label, at, run) {
    const failed = run.ok === false;
    const i = SU_STEPS.findIndex(([k]) => k === key);
    let cls = 'todo';
    let ico = 'circle-dashed';
    if (run.ok === true || i < at) { cls = 'done'; ico = 'circle-check'; }
    else if (i === at) { cls = failed ? 'failed' : 'now'; ico = failed ? 'circle-x' : 'refresh-cw'; }
    return el('li', { class: cls }, icon(ico), el('span', {}, label));
  }

  function drawServerUpdates(r) {
    suStatus = r;
    showUpdateBadge(r);
    const run = r.run;
    const running = run && run.ok == null;
    $('su-releases').href = r.releasesUrl;
    $('su-current').textContent = r.current;
    $('su-latest').textContent = r.latest ?? '';
    $('su-latest').hidden = $('su-arrow').hidden = !r.updateAvailable;
    $('su-summary').textContent = running ? `Updating to ${run.version}.`
      : r.updateAvailable ? `DeviceHaven ${r.latest} is out${r.releasesBehind > 1 ? `: ${plural(r.releasesBehind, 'release')} since yours` : ''}.`
      : r.latest ? 'This server runs the newest version.' : 'Not checked yet.';
    $('su-summary').className = `su-summary ${r.updateAvailable ? 'warn' : r.latest ? 'ok' : ''}`;
    const facts = [['Running', r.current], ['Newest release', r.latest ?? '—'],
      ['Last checked', r.checkedAt ? ago(r.checkedAt) : 'Not yet'], ['Installed as', { deb: 'Linux package (.deb)', msi: 'Windows installer (.msi)', other: 'Something else' }[r.install.method]]];
    if (r.checkError) facts.push(['Last check', r.checkError]);
    if (run && run.ok != null) facts.push(['Last update', `${run.ok ? 'Updated' : 'Didn\'t update'} to ${run.version}, ${ago(run.finishedAt)} by ${run.actor}`]);
    $('su-facts').replaceChildren(...facts.flatMap(([k, v]) => [el('span', {}, k), el('span', { class: k === 'Last check' ? 'bad' : '' }, v)]));

    $('su-update').disabled = !r.install.oneClick || !r.updateAvailable || !!running;
    $('su-update').title = !r.install.oneClick ? (r.install.reason ?? '') : !r.updateAvailable ? 'Already the newest version' : running ? 'An update is under way' : '';
    $('su-check').disabled = !!running;

    // The update in progress, or how the last one went.
    $('su-run').hidden = !run || (!running && r.current !== run.version && run.ok === true);
    if (run) {
      const at = run.ok === true ? SU_STEPS.length : (SU_AT[run.step] ?? (run.ok === false ? -1 : 0));
      $('su-run-title').textContent = running ? `Updating to ${run.version}` : run.ok ? `Updated to ${run.version}` : run.step === 'rolled-back' ? `Put ${run.from} back` : `The update to ${run.version} didn't finish`;
      $('su-steps').replaceChildren(...SU_STEPS.map(([k, label]) => suStep(k, label, at, run)));
      $('su-run-message').textContent = run.message + (run.backup ? ` Backup: ${run.backup}.` : '');
      $('su-run-message').className = `su-run-message ${run.ok === false ? 'bad' : run.ok ? 'ok' : ''}`;
      $('su-run').classList.toggle('failed', run.ok === false);
    }

    // Servers that can't update themselves: how to do it by hand.
    $('su-manual').hidden = r.install.oneClick;
    if (!r.install.oneClick) {
      $('su-manual-reason').textContent = r.install.reason ?? '';
      $('su-manual-steps').replaceChildren(...r.install.steps.map((s) => el('div', { class: 'su-manual-step' },
        el('p', {}, s.label),
        s.command ? el('div', { class: 'su-cmd' }, el('code', {}, s.command),
          el('button', { type: 'button', class: 'btn small ghost', title: 'Copy', 'aria-label': 'Copy the command', onclick: () => copyText(s.command, 'Command') }, icon('copy'))) : null)));
    }

    const rel = r.release;
    $('su-notes-card').hidden = !rel;
    if (rel) {
      $('su-notes-title').textContent = rel.name;
      $('su-notes-link').href = rel.url;
      $('su-notes-when').textContent = `Published ${new Date(rel.publishedAt).toLocaleDateString(undefined, { day: 'numeric', month: 'long', year: 'numeric' })}`;
      $('su-notes').textContent = rel.notes || 'No notes for this release.';
    }

    clearTimeout(suTimer);
    if (running && !suWatching) suTimer = setTimeout(watchServerUpdate, 2000);
  }

  // Follows an update: the server goes away while it restarts, then answers again on the new version.
  async function watchServerUpdate() {
    if (suWatching) return;
    suWatching = true;
    let away = false;
    try {
      for (let i = 0; i < 900; i++) {
        let r = null;
        try {
          const res = await fetch('/api/admin/server/updates', { credentials: 'same-origin', headers: { 'X-DeviceHaven': '1' } });
          if (res.status === 401) { startAuth(); return; }
          if (res.ok) r = await res.json();
        } catch { /* restarting */ }
        if (!r) {
          if (!away) { away = true; $('su-run-message').textContent = 'The server is restarting. This page reconnects by itself…'; $('conn').textContent = 'Reconnecting…'; $('conn').classList.add('down'); }
        } else {
          if (away) { away = false; $('conn').textContent = 'Connected'; $('conn').classList.remove('down'); }
          if (location.hash.startsWith('#serverupdates')) drawServerUpdates(r); else showUpdateBadge(r);
          if (r.run && r.run.ok != null) {
            if (r.run.ok) {
              toast(`DeviceHaven was updated to ${r.current}. The page reloads to load the new console.`, 'ok', true);
              if (suLoadedVersion() && suLoadedVersion() !== r.current) setTimeout(() => location.reload(), 4000);
            } else toast(r.run.message, 'error', true);
            return;
          }
        }
        await new Promise((ok) => { setTimeout(ok, 2000); });
      }
    } finally { suWatching = false; }
  }

  $('su-check').addEventListener('click', async () => {
    $('su-check').disabled = true;
    try {
      const r = await api('server/updates/check', { method: 'POST' });
      drawServerUpdates(r);
      toast(r.checkError ? `Couldn't check: ${r.checkError}` : r.updateAvailable ? `DeviceHaven ${r.latest} is out.` : 'This server runs the newest version.', r.checkError ? 'error' : 'ok');
    } finally { $('su-check').disabled = !!(suStatus?.run && suStatus.run.ok == null); }
  });

  $('su-update').addEventListener('click', () => {
    const r = suStatus;
    if (!r?.updateAvailable) return;
    $('su-form-intro').textContent = `Update this server from ${r.current} to ${r.latest}. It takes a few minutes:`;
    $('su-password-row').hidden = r.backupPasswordSaved;
    $('su-password').required = !r.backupPasswordSaved;
    $('su-password').value = '';
    $('su-sure').checked = false;
    openDrawer($('su-form'), `Update to ${r.latest}`);
  });
  $('su-cancel').addEventListener('click', () => closeDrawer());
  $('su-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const password = $('su-password').value;
    $('su-go').disabled = true;
    try {
      await api('server/updates/install', { method: 'POST', body: JSON.stringify({ backupPassword: password || null }) });
      closeDrawer();
      toast('Making a backup, then updating. You can stay on this page or leave it.', 'ok');
      drawServerUpdates(await api('server/updates'));
      watchServerUpdate();
    } catch { /* the reason is shown */ } finally { $('su-go').disabled = false; }
  });

  function applyTheme(dark) {
    document.documentElement.classList.toggle('dark', dark);
    $('theme').setAttribute('aria-label', dark ? 'Switch to light mode' : 'Switch to dark mode');
    $('theme').replaceChildren(icon(dark ? 'sun' : 'moon'));
  }
  let dark = false;
  try { dark = localStorage.getItem('dh-theme') === 'dark'; } catch { /* storage unavailable */ }
  applyTheme(dark);
  $('theme').addEventListener('click', () => {
    dark = !dark;
    applyTheme(dark);
    try { localStorage.setItem('dh-theme', dark ? 'dark' : 'light'); } catch { /* ignore */ }
  });

  // ---------- Signing in ----------

  async function authCall(path, body, method) {
    const res = await fetch(`/api/auth/${path}`, {
      method: method ?? (body === undefined ? 'GET' : 'POST'),
      headers: { 'Content-Type': 'application/json', 'X-DeviceHaven': '1' },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
    let data = null;
    try { data = await res.json(); } catch { /* empty */ }
    if (!res.ok) throw new Error(data?.message || `Something went wrong (${res.status})`);
    return data;
  }

  const authForms = ['f-setup', 'f-login', 'f-code', 'f-recovery', 'f-codes', 'f-enroll'];
  // Passkeys work only at a named address (not an IP) and in a browser that has them.
  let passkeysHere = false;
  function authShow(id, error) {
    $('shell').hidden = true;
    $('auth').hidden = false;
    authForms.forEach((f) => { $(f).hidden = f !== id; });
    $('auth-error').textContent = error || '';
    $('auth-error').hidden = !error;
    const first = $(id).querySelector('input');
    if (first) first.focus();
  }

  async function startAuth() {
    let status;
    try { status = await authCall('status'); } catch (e) { authShow('f-login', e.message); return; }
    $('li-ms').hidden = !status.microsoft;
    passkeysHere = !!status.passkeys && passkeySupported();
    $('li-pk').hidden = !passkeysHere;
    // Back from Microsoft with a problem: say what it was, once.
    const params = new URLSearchParams(location.search);
    const msError = params.get('signin_error');
    if (msError) history.replaceState(null, '', location.pathname + location.hash);
    if (msError && !status.stage) { authShow('f-login', msError); return; }
    if (status.setupRequired) {
      $('su-code-wrap').hidden = status.setupAllowedHere;
      $('su-code').required = !status.setupAllowedHere;
      authShow('f-setup');
      return;
    }
    if (status.stage === 'code') { showCode(status.methods); return; }
    if (status.stage === 'enroll') { await showEnroll(); return; }
    if (status.stage === 'done') { await enterConsole(); return; }
    authShow('f-login');
  }

  async function showEnroll() {
    try {
      const setup = await authCall('mfa/setup');
      $('en-qr').src = setup.qrPng;
      $('en-secret').textContent = setup.secret.replace(/(.{4})/g, '$1 ').trim();
      $('en-pk-wrap').hidden = !passkeysHere;
      authShow('f-enroll');
    } catch (e) { authShow('f-login', e.message); }
  }

  /** Where to go after each sign-in step. r is the server's answer: { stage, methods?, recoveryCodes?, recoveryCodesLeft? }. */
  function next(r) {
    if (r.recoveryCodes) { showCodes(r.recoveryCodes); return; }
    if (r.stage === 'code') showCode(r.methods);
    else if (r.stage === 'enroll') showEnroll();
    else enterConsole().then(() => {
      if (r.recoveryCodesLeft != null && r.recoveryCodesLeft <= 3) {
        toast(r.recoveryCodesLeft === 0
          ? 'That was your last recovery code. Make new ones in Sign-in and security, under your name at the top right.'
          : `You have ${plural(r.recoveryCodesLeft, 'recovery code')} left. Make new ones in Sign-in and security.`, 'info', true);
      }
    });
  }

  /** The second step, offering each way this person has set up. */
  function showCode(methods) {
    const has = (m) => (methods ?? ['app']).includes(m);
    $('co-app').hidden = !has('app');
    $('co-code').required = has('app');
    $('co-pk-wrap').hidden = !(has('passkey') && passkeysHere);
    $('co-or').hidden = !has('app');
    $('co-pk-text').hidden = has('app');
    $('co-pk-away').hidden = !(has('passkey') && !passkeysHere);
    $('co-pk-away').textContent = passkeySupported()
      ? 'Your passkeys work when you open the console at its web address with a name, not an IP address.'
      : 'This browser can\'t use passkeys. Try another browser, or use another way below.';
    $('co-recovery').hidden = !has('recovery');
    authShow('f-code');
  }

  // ---------- Passkeys in the browser ----------

  const passkeySupported = () => !!(window.isSecureContext && window.PublicKeyCredential && navigator.credentials?.create);
  function fromB64u(text) {
    const b = text.replace(/-/g, '+').replace(/_/g, '/');
    return Uint8Array.from(atob(b + '='.repeat((4 - (b.length % 4)) % 4)), (c) => c.charCodeAt(0));
  }
  function toB64u(buf) {
    let t = '';
    for (const b of new Uint8Array(buf)) t += String.fromCharCode(b);
    return btoa(t).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
  }
  function passkeyProblem(e) {
    if (e?.name === 'NotAllowedError' || e?.name === 'AbortError') return 'The passkey request was cancelled or timed out.';
    if (e?.name === 'InvalidStateError') return 'That passkey is already added to your account.';
    if (e?.name === 'SecurityError') return 'This browser won\'t use passkeys at this address. Open the console at its web address with a name.';
    return e?.message || 'The passkey didn\'t work.';
  }
  /** Asks the browser for a passkey and returns what the server checks. */
  async function passkeyGet(o) {
    let c;
    try {
      c = await navigator.credentials.get({ publicKey: {
        challenge: fromB64u(o.challenge), rpId: o.rpId, timeout: o.timeout, userVerification: o.userVerification,
        allowCredentials: o.allowCredentials.map((x) => ({ type: x.type, id: fromB64u(x.id) })),
      } });
    } catch (e) { throw new Error(passkeyProblem(e)); }
    if (!c) throw new Error('No passkey was chosen.');
    return { id: c.id, clientDataJson: toB64u(c.response.clientDataJSON), authenticatorData: toB64u(c.response.authenticatorData), signature: toB64u(c.response.signature) };
  }
  /** Makes a new passkey in the browser (Windows Hello, a phone, a password manager, a security key). */
  async function passkeyCreate(o) {
    let c;
    try {
      c = await navigator.credentials.create({ publicKey: {
        ...o, challenge: fromB64u(o.challenge), user: { ...o.user, id: fromB64u(o.user.id) },
        excludeCredentials: o.excludeCredentials.map((x) => ({ type: x.type, id: fromB64u(x.id) })),
      } });
    } catch (e) { throw new Error(passkeyProblem(e)); }
    if (!c) throw new Error('No passkey was made.');
    return { id: c.id, clientDataJson: toB64u(c.response.clientDataJSON), attestationObject: toB64u(c.response.attestationObject) };
  }

  async function passkeySignIn(form) {
    try {
      const options = await authCall('passkey/signin-options', {});
      next(await authCall('passkey/signin', await passkeyGet(options)));
    } catch (err) { authShow(form, err.message); }
  }
  $('li-passkey').addEventListener('click', () => passkeySignIn('f-login'));
  $('co-passkey').addEventListener('click', () => passkeySignIn('f-code'));

  $('en-passkey').addEventListener('click', async () => {
    try {
      const options = await authCall('passkey/register-options', {});
      next(await authCall('passkey/register', { ...await passkeyCreate(options), name: null }));
    } catch (err) { authShow('f-enroll', err.message); }
  });

  // ---------- Recovery codes ----------

  $('co-recovery').addEventListener('click', () => authShow('f-recovery'));
  $('rc-back').addEventListener('click', () => authShow('f-code'));
  $('f-recovery').addEventListener('submit', async (e) => {
    e.preventDefault();
    try { next(await authCall('recovery', { code: $('rc-code').value })); }
    catch (err) { authShow('f-recovery', err.message); }
    $('rc-code').value = '';
  });

  /** The list of new recovery codes, with Copy and Download. */
  function codesBlock(codes, username) {
    const text = () => [`DeviceHaven recovery codes for ${username} at ${location.host}`, `Made ${new Date().toLocaleString()}`,
      'Each code signs you in once, instead of your authenticator app or passkey.', '', ...codes].join('\r\n');
    return [
      el('ol', { class: 'recovery-codes' }, ...codes.map((c) => el('li', {}, el('code', {}, c)))),
      el('div', { class: 'row-actions left' },
        el('button', { type: 'button', class: 'btn small', onclick: () => copyText(text(), 'Recovery codes') }, icon('copy', 'sm'), 'Copy'),
        el('button', { type: 'button', class: 'btn small', onclick: () => saveText(text(), 'devicehaven-recovery-codes.txt') }, icon('download', 'sm'), 'Download')),
    ];
  }
  function saveText(text, name) {
    const a = el('a', { href: URL.createObjectURL(new Blob([text], { type: 'text/plain' })), download: name });
    document.body.append(a);
    a.click();
    setTimeout(() => { URL.revokeObjectURL(a.href); a.remove(); }, 1000);
  }

  let codesUser = '';
  function showCodes(codes) {
    const [list, actions] = codesBlock(codes, codesUser || 'you');
    $('cs-list').replaceChildren(...list.children);
    $('cs-actions').replaceChildren(...actions.children);
    $('cs-saved').checked = false;
    authShow('f-codes');
  }
  $('f-codes').addEventListener('submit', (e) => { e.preventDefault(); enterConsole(); });

  $('f-setup').addEventListener('submit', async (e) => {
    e.preventDefault();
    if ($('su-pass').value !== $('su-pass2').value) { authShow('f-setup', 'The two passwords don\'t match.'); return; }
    codesUser = $('su-user').value;
    try { next(await authCall('setup', { username: $('su-user').value, password: $('su-pass').value, setupCode: $('su-code').value.trim() || null })); }
    catch (err) { authShow('f-setup', err.message); }
  });

  $('f-login').addEventListener('submit', async (e) => {
    e.preventDefault();
    codesUser = $('li-user').value;
    try { next(await authCall('login', { username: $('li-user').value, password: $('li-pass').value })); }
    catch (err) { authShow('f-login', err.message); }
    $('li-pass').value = '';
  });

  $('f-code').addEventListener('submit', async (e) => {
    e.preventDefault();
    try { next(await authCall('verify', { code: $('co-code').value })); }
    catch (err) { authShow('f-code', err.message); }
    $('co-code').value = '';
  });

  $('co-back').addEventListener('click', async () => { await authCall('logout', {}).catch(() => {}); authShow('f-login'); });

  $('f-enroll').addEventListener('submit', async (e) => {
    e.preventDefault();
    try { next(await authCall('mfa/enroll', { code: $('en-code').value })); }
    catch (err) { authShow('f-enroll', err.message); }
    $('en-code').value = '';
  });

  $('sign-out').addEventListener('click', async () => {
    await authCall('logout', {}).catch(() => {});
    state.me = null;
    closeDrawer();
    authShow('f-login');
  });

  let started = false;
  async function enterConsole() {
    state.me = await api('me');
    $('me-name').textContent = state.me.name;
    $('me-role').textContent = { admin: 'Admin', technician: state.me.groups ? 'Technician (some groups)' : 'Technician' }[state.me.role]
      ?? (state.me.groups ? 'Read-only (some groups)' : 'Read-only');
    $('me-avatar').textContent = state.me.name.replace(/[^A-Za-z0-9]/g, '').slice(0, 2).toUpperCase() || '?';
    $('me-avatar').title = state.me.name;
    $('pw-user').value = state.me.name;
    $('nav-people').hidden = !isFullAdmin();
    document.body.classList.toggle('read-only', !canAct());
    document.body.classList.toggle('technician', state.me.role === 'technician');
    document.body.classList.toggle('limited', !!state.me.groups);
    $('auth').hidden = true;
    $('shell').hidden = false;
    show(location.hash.slice(1) || 'overview');
    loadDevices();
    loadApprovalBadge();
    loadUpdateBadge();
    if (!started) {
      started = true;
      setInterval(() => { if (state.me) { loadDevices(); loadApprovalBadge(); } }, 30000);
      setInterval(() => { if (state.me) loadUpdateBadge(); }, 30 * 60000);
    }
  }

  // ---------- People & access ----------

  const roleNames = { admin: 'Admin', technician: 'Technician', viewer: 'Read-only' };
  const scopeNames = (ids) => ids.map((id) => state.groups.find((g) => g.id === id)?.name ?? `Group ${id}`).join(', ');

  async function loadPeople() {
    if (!isFullAdmin()) return;
    const [people, keys, ms, approvals] = await Promise.all([api('users'), api('api-keys'), api('sign-in/microsoft').catch(() => null), api('requests').catch(() => null)]);
    if (!state.groups?.length) state.groups = await api('groups');
    $('people').replaceChildren(...people.map((p) => el('tr', {},
      el('td', { class: 'name' }, p.username, p.username === state.me.name ? ' (you)' : ''),
      el('td', {}, el('select', { 'aria-label': `Role for ${p.username}`, onchange: (e) => setRole(p, e.target.value) },
        ...Object.entries(roleNames).map(([v, n]) => el('option', { value: v, ...(p.role === v ? { selected: '' } : {}) }, n)))),
      el('td', {}, p.role === 'admin' ? el('span', { class: 'muted' }, 'Every group') : p.scope ? scopeNames(p.scope) : 'Every group'),
      el('td', {}, p.microsoft ? el('span', { class: 'pill ok' }, 'Microsoft')
        : p.mfaEnrolled ? el('span', { class: 'pill ok' }, 'Password and code') : el('span', { class: 'pill warn' }, 'Code not set up yet')),
      el('td', {}, p.locked ? el('span', { class: 'pill failed' }, 'Locked after wrong passwords') : p.lastLoginAt ? ago(p.lastLoginAt) : 'Never'),
      el('td', { class: 'actions-cell' }, moreMenu([
        p.role === 'admin' ? null : { label: 'Limit to groups', icon: 'layers', onclick: () => openScope(p) },
        p.microsoft ? null : { label: 'Reset password', icon: 'key-round', onclick: () => resetPassword(p) },
        p.microsoft ? null : { label: 'Reset two-step sign-in', icon: 'shield', onclick: () => resetMfa(p) },
        p.username === state.me.name ? null : '-',
        p.username === state.me.name ? null : { label: 'Remove', icon: 'trash-2', danger: true, onclick: () => removePerson(p) },
      ], `Actions for ${p.username}`)))));
    $('keys').replaceChildren(...keys.map((k) => el('tr', {},
      el('td', { class: 'name' }, k.name), el('td', {}, roleNames[k.role] ?? k.role),
      el('td', {}, new Date(k.createdAt).toLocaleDateString([], { dateStyle: 'medium' })), el('td', {}, k.lastUsedAt ? ago(k.lastUsedAt) : 'Never'),
      el('td', { class: 'actions-cell' }, moreMenu([{ label: 'Delete key', icon: 'trash-2', danger: true, onclick: () => removeKey(k) }], `Actions for ${k.name}`)))));
    msSettings = ms;
    $('ms-summary').textContent = !ms ? '' : ms.enabled && ms.ready
      ? `On. People from tenant ${ms.tenantId} can sign in with their work account; Entra handles their two-step sign-in.`
      : 'Off. Let people sign in with their work account from Microsoft Entra ID.';
    $('ms-edit').lastChild.textContent = ms?.enabled ? 'Change' : 'Set up';
    approvalSettings = approvals?.settings ?? { wipe: false, scriptPcs: null };
    const a = approvalSettings;
    $('ap-summary').textContent = !a.wipe && !a.scriptPcs ? 'Off. Risky actions can wait until another admin approves them.'
      : `On: ${[a.wipe ? 'erasing a PC' : null, a.scriptPcs ? `scripts on more than ${plural(a.scriptPcs, 'PC')}` : null].filter(Boolean).join(' and ')} need a second admin.`;
  }

  let msSettings = null;
  let approvalSettings = null;
  let scopeFor = null;

  function groupChecks(box, chosen) {
    box.replaceChildren(...state.groups.map((g) => el('label', { class: 'check' },
      el('input', { type: 'checkbox', value: g.id, ...(chosen?.includes(g.id) ? { checked: '' } : {}) }), g.name)));
  }

  function openScope(p) {
    scopeFor = p;
    $('sc-intro').textContent = `${p.username} only sees and works on PCs in the groups you pick. Their open sessions end so the change applies straight away.`;
    $('sc-all').checked = !p.scope;
    groupChecks($('sc-groups'), p.scope);
    $('sc-groups').hidden = !p.scope;
    openDrawer($('scope-form'), `Groups for ${p.username}`);
  }
  $('sc-all').addEventListener('change', () => { $('sc-groups').hidden = $('sc-all').checked; });
  $('sc-cancel').addEventListener('click', () => closeDrawer());
  $('scope-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const groups = $('sc-all').checked ? null : [...$('sc-groups').querySelectorAll('input:checked')].map((x) => Number(x.value));
    if (groups && !groups.length) { showNotice('Pick at least one group, or Every group.'); return; }
    await api(`users/${scopeFor.id}/scope`, { method: 'PUT', body: JSON.stringify({ groups }) });
    toast(groups ? `${scopeFor.username} is limited to ${scopeNames(groups)}.` : `${scopeFor.username} can see every group.`, 'ok');
    closeDrawer();
    loadPeople();
  });

  $('ms-edit').addEventListener('click', () => {
    const m = msSettings ?? {};
    $('ms-on').checked = !!m.enabled;
    $('ms-tenant').value = m.tenantId ?? '';
    $('ms-client').value = m.clientId ?? '';
    $('ms-secret').value = '';
    $('ms-secret').placeholder = m.secretSet ? 'Saved. Type a new one to replace it' : '';
    $('ms-admins').value = m.adminGroup ?? '';
    $('ms-techs').value = m.technicianGroup ?? '';
    $('ms-viewers').value = m.viewerGroup ?? '';
    $('ms-redirect').textContent = m.redirectUri ?? `https://${location.host}/api/auth/microsoft/callback`;
    openDrawer($('ms-form'), 'Sign in with Microsoft', { wide: true });
  });
  $('ms-cancel').addEventListener('click', () => closeDrawer());
  $('ms-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const secret = $('ms-secret').value.trim();
    const r = await api('sign-in/microsoft', { method: 'PUT', body: JSON.stringify({
      enabled: $('ms-on').checked, tenantId: $('ms-tenant').value, clientId: $('ms-client').value, clientSecret: secret || null,
      adminGroup: $('ms-admins').value, technicianGroup: $('ms-techs').value, viewerGroup: $('ms-viewers').value }) });
    toast(r.enabled ? 'Saved. The sign-in page now shows Sign in with Microsoft. Try it in a private window before you sign out.' : 'Saved. Microsoft sign-in is off.', 'ok', r.enabled);
    closeDrawer();
    loadPeople();
  });

  function syncApprovalForm() { $('ap-scripts-wrap').hidden = !$('ap-scripts-on').checked; }
  $('ap-scripts-on').addEventListener('change', syncApprovalForm);
  $('ap-edit').addEventListener('click', () => {
    const a = approvalSettings ?? {};
    $('ap-wipe').checked = !!a.wipe;
    $('ap-scripts-on').checked = !!a.scriptPcs;
    $('ap-scripts').value = a.scriptPcs ?? 10;
    syncApprovalForm();
    openDrawer($('ap-form'), 'Second-admin approvals');
  });
  $('ap-cancel').addEventListener('click', () => closeDrawer());
  $('ap-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    await api('requests/settings', { method: 'PUT', body: JSON.stringify({ wipe: $('ap-wipe').checked, scriptPcs: $('ap-scripts-on').checked ? Number($('ap-scripts').value) : null }) });
    toast('Saved.', 'ok');
    closeDrawer();
    loadPeople();
  });

  // ---------- Approvals ----------

  const requestStatus = { pending: ['Waiting', 'pending'], approved: ['Approved', 'ok'], rejected: ['Rejected', 'failed'], cancelled: ['Cancelled', 'paused'], expired: ['Expired', 'paused'] };

  async function loadApprovalBadge() {
    if (!canAct()) return;
    try {
      const r = await api('requests');
      const waiting = r.requests.filter((x) => x.status === 'pending' && (isFullAdmin() ? x.requestedBy.toLowerCase() !== state.me.name.toLowerCase() : true)).length;
      $('nav-approvals').textContent = waiting;
      $('nav-approvals').hidden = !waiting;
      return r;
    } catch { return null; }
  }

  async function loadApprovals() {
    const r = await loadApprovalBadge();
    if (!r) return;
    const me = state.me.name.toLowerCase();
    $('approvals').replaceChildren(...r.requests.map((x) => {
      const [label, cls] = requestStatus[x.status] ?? [x.status, ''];
      const mine = x.requestedBy.toLowerCase() === me;
      return el('tr', {},
        el('td', { class: 'wrap-cell' }, el('span', { class: 'name' }, x.summary),
          x.detail ? el('details', { class: 'sub-line' }, el('summary', {}, 'Details'), el('pre', { class: 'output' }, x.detail)) : null,
          x.note ? el('span', { class: 'sub-line' }, `Note: ${x.note}`) : null),
        el('td', {}, x.requestedBy, el('span', { class: 'sub-line' }, ago(x.requestedAt))),
        el('td', {}, el('span', { class: `pill ${cls}` }, label), x.decidedBy && x.status !== 'expired' ? el('span', { class: 'sub-line' }, `by ${x.decidedBy}`) : null),
        el('td', { class: 'actions-cell' }, x.status !== 'pending' ? null : [
          isFullAdmin() && !mine ? el('button', { type: 'button', class: 'btn small primary', onclick: () => decide(x, true) }, icon('check'), 'Approve') : null,
          isFullAdmin() && !mine ? el('button', { type: 'button', class: 'btn small', onclick: () => decide(x, false) }, 'Reject') : null,
          mine ? el('button', { type: 'button', class: 'btn small', onclick: () => cancelRequest(x) }, 'Cancel') : null]));
    }));
    $('no-approvals').hidden = r.requests.length > 0;
    $('approvals').closest('table').hidden = r.requests.length === 0;
    $('no-approvals').replaceChildren(icon('check'), el('strong', {}, 'Nothing waiting'),
      el('span', {}, (r.settings.wipe || r.settings.scriptPcs) ? 'Requests for erasing PCs and big script runs show up here.' : 'Second-admin approvals are off. Turn them on from the Technicians page.'));
  }

  async function decide(x, approve) {
    if (!await ask(approve ? `Approve: ${x.summary}?` : `Reject: ${x.summary}?`,
      approve ? `Asked by ${x.requestedBy}. It happens straight away.` : `${x.requestedBy} sees that you rejected it.`, { ok: approve ? 'Approve' : 'Reject', danger: approve && x.kind === 'wipe' })) return;
    const r = await api(`requests/${x.id}/${approve ? 'approve' : 'reject'}`, { method: 'POST', body: JSON.stringify({}) });
    toast(approve ? (r?.message ?? 'Approved.') : 'Rejected.', 'ok');
    loadApprovals();
  }

  async function cancelRequest(x) {
    await api(`requests/${x.id}`, { method: 'DELETE' });
    toast('Cancelled.', 'ok');
    loadApprovals();
  }

  async function setRole(p, role) {
    try { await api(`users/${p.id}/role`, { method: 'PUT', body: JSON.stringify({ role }) }); } finally { loadPeople(); }
  }

  async function resetPassword(p) {
    if (!await ask(`Give ${p.username} a new temporary password?`, 'They\'re signed out everywhere.', { ok: 'Reset password' })) return;
    const r = await api(`users/${p.id}/reset-password`, { method: 'POST' });
    toast(`New temporary password for ${p.username}: ${r.password}. Give it to them privately. It won't be shown again.`, 'ok', true);
  }

  async function resetMfa(p) {
    if (!await ask(`Reset two-step sign-in for ${p.username}?`, 'Their authenticator app, passkeys and recovery codes are removed. They set it up again the next time they sign in. Their password stays the same.', { ok: 'Reset two-step sign-in' })) return;
    await api(`users/${p.id}/reset-mfa`, { method: 'POST' });
    toast(`${p.username} will set up two-step sign-in again at their next sign-in.`, 'ok');
    loadPeople();
  }

  async function removePerson(p) {
    if (!await ask(`Remove ${p.username}?`, 'They won\'t be able to sign in any more.', { ok: 'Remove', danger: true })) return;
    await api(`users/${p.id}`, { method: 'DELETE' });
    loadPeople();
  }

  async function removeKey(k) {
    if (!await ask(`Delete the API key "${k.name}"?`, 'Anything using it stops working.', { ok: 'Delete key', danger: true })) return;
    await api(`api-keys/${k.id}`, { method: 'DELETE' });
    loadPeople();
  }

  $('person-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const groups = $('np-all').checked || $('np-role').value === 'admin' ? null : [...$('np-groups').querySelectorAll('input:checked')].map((x) => Number(x.value));
    if (groups && !groups.length) { showNotice('Pick at least one group, or Every group.'); return; }
    await api('users', { method: 'POST', body: JSON.stringify({ username: $('np-user').value, password: $('np-pass').value, role: $('np-role').value, groups }) });
    toast(`Added ${$('np-user').value}. They set up two-step sign-in the first time they sign in.`, 'ok');
    e.target.reset();
    closeDrawer();
    loadPeople();
  });

  $('key-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const r = await api('api-keys', { method: 'POST', body: JSON.stringify({ name: $('nk-name').value, role: $('nk-role').value }) });
    const p = $('new-key');
    p.replaceChildren(icon('key-round', 'sm'), el('div', {}, el('strong', {}, 'Copy your new key now. It won\'t be shown again.'), el('br'), el('code', { class: 'wrap' }, r.key)),
      el('button', { type: 'button', class: 'btn small', onclick: () => copyText(r.key, 'API key') }, icon('copy'), 'Copy'));
    p.hidden = false;
    e.target.reset();
    closeDrawer();
    loadPeople();
  });

  $('password-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    try {
      await authCall('password', { currentPassword: $('pw-old').value, newPassword: $('pw-new').value });
      toast('Password changed. Your other sessions have been signed out.', 'ok');
      e.target.reset();
      closeDrawer();
    } catch (err) { toast(err.message, 'error'); }
  });

  // ---------- Your own sign-in and security ----------
  // Password, authenticator app, passkeys and recovery codes. Each change asks for the password again.

  /** Asks for the password (and, for a new passkey, a name) in the confirm box. Resolves null when cancelled. */
  function askPassword(title, text, { ok = 'Continue', danger = false, name = null } = {}) {
    const pass = el('input', { type: 'password', autocomplete: 'current-password', 'aria-label': 'Your password' });
    const nameBox = name === null ? null : el('input', { type: 'text', value: name, maxlength: '64', spellcheck: 'false' });
    const done = ask(title, '', { ok, danger });
    $('cf-text').replaceWith(el('div', { id: 'cf-text', class: 'cf-fields' },
      text ? el('p', {}, text) : null,
      nameBox ? el('label', {}, 'Name', nameBox, el('small', {}, 'So you can tell your passkeys apart, like "Work laptop" or "My phone".')) : null,
      el('label', {}, 'Your password', pass)));
    setTimeout(() => (nameBox ?? pass).focus(), 30);
    for (const box of [pass, nameBox]) box?.addEventListener('keydown', (e) => { if (e.key === 'Enter') { e.preventDefault(); $('cf-ok').click(); } });
    return done.then((yes) => {
      $('cf-text').replaceWith(el('p', { id: 'cf-text' }));
      return yes ? { password: pass.value, name: nameBox?.value.trim() || null } : null;
    });
  }

  async function openSecurity() {
    const body = el('div', { class: 'dest-form sec-panel' }, el('p', { class: 'muted' }, 'Loading…'));
    openDrawer(body, 'Sign-in and security');
    await drawSecurity(body);
  }

  async function drawSecurity(body, notice = null) {
    let a;
    try { a = await authCall('account'); } catch (e) { body.replaceChildren(el('p', { class: 'muted' }, e.message)); return; }
    if (!inDrawer(body)) return;
    const redraw = (n) => drawSecurity(body, n);
    const attempt = async (work) => { try { await work(); } catch (e) { toast(e.message, 'error'); } };
    const section = (iconName, title, status, ...rest) => el('section', { class: 'sec-block' },
      el('div', { class: 'sec-head' }, icon(iconName), el('h3', {}, title), status ? el('span', { class: `pill ${status.cls}` }, status.text) : null),
      ...rest);
    const methods = (a.app ? 1 : 0) + a.passkeys.length;

    // Password
    const password = section('lock', 'Password', null,
      el('p', { class: 'muted small' }, a.microsoft
        ? 'This account is also linked to Microsoft. Signing in with Microsoft uses your organisation\'s own security; everything here is for signing in with your DeviceHaven password.'
        : 'Changing it signs you out everywhere else.'),
      el('div', { class: 'row-actions left' },
        el('button', { type: 'button', class: 'btn small', onclick: () => openDrawer($('password-form'), 'Change your password') }, 'Change password')));

    // Authenticator app
    const appBlock = section('smartphone', 'Authenticator app', a.app ? { cls: 'ok', text: 'Set up' } : { cls: '', text: 'Not set up' },
      el('p', { class: 'muted small' }, 'A 6-digit code from an app such as Microsoft Authenticator, Google Authenticator or 1Password.'));
    const appActions = el('div', { class: 'row-actions left' },
      el('button', { type: 'button', class: 'btn small', onclick: () => attempt(changeApp) }, a.app ? 'Move to a new phone or app' : 'Set up an app'),
      a.app && a.passkeys.length ? el('button', { type: 'button', class: 'btn small ghost danger', onclick: () => attempt(removeApp) }, 'Remove') : null);
    appBlock.append(appActions);

    async function changeApp() {
      const r = await askPassword(a.app ? 'Move to a new authenticator app?' : 'Set up an authenticator app?',
        a.app ? 'Your current app keeps working until you enter a code from the new one.' : '', { ok: 'Continue' });
      if (!r) return;
      const setup = await authCall('account/app', { password: r.password });
      const code = el('input', { inputmode: 'numeric', autocomplete: 'one-time-code', maxlength: '7', required: true });
      const form = el('form', { class: 'sec-setup' },
        el('p', { class: 'small' }, 'Scan this with the new app, then enter the code it shows.'),
        el('img', { src: setup.qrPng, alt: 'QR code for your authenticator app', class: 'qr' }),
        el('details', {}, el('summary', {}, 'Can\'t scan it?'), el('code', { class: 'wrap' }, setup.secret.replace(/(.{4})/g, '$1 ').trim())),
        el('label', {}, 'Code from the app', code),
        el('div', { class: 'row-actions left' },
          el('button', { type: 'submit', class: 'btn primary small' }, 'Save'),
          el('button', { type: 'button', class: 'btn small ghost', onclick: () => redraw() }, 'Cancel')));
      form.addEventListener('submit', (e) => {
        e.preventDefault();
        attempt(async () => {
          await authCall('account/app/confirm', { code: code.value });
          toast(a.app ? 'Your new authenticator app is set up. The old one no longer works.' : 'Authenticator app set up.', 'ok');
          redraw();
        });
      });
      appActions.replaceWith(form);
      code.focus();
    }

    async function removeApp() {
      const r = await askPassword('Remove the authenticator app?', 'You\'ll use a passkey or a recovery code for the second step instead.', { ok: 'Remove app', danger: true });
      if (!r) return;
      await authCall('account/app/remove', { password: r.password });
      toast('Authenticator app removed.', 'ok');
      redraw();
    }

    // Passkeys
    const canAdd = a.passkeysHere && passkeySupported();
    const keys = a.passkeys.length
      ? el('ul', { class: 'sec-list' }, ...a.passkeys.map((k) => el('li', {},
        el('div', { class: 'grow' },
          el('strong', {}, k.name),
          el('div', { class: 'muted small' }, `Added ${ago(k.createdAt)} · Last used ${ago(k.lastUsedAt).toLowerCase()}`),
          k.elsewhere ? el('div', { class: 'muted small' }, `Works at ${k.elsewhere}, not this address.`) : null),
        el('button', { type: 'button', class: 'btn icon ghost small', title: 'Rename', 'aria-label': `Rename ${k.name}`, onclick: () => attempt(() => renameKey(k)) }, icon('pencil', 'sm')),
        el('button', { type: 'button', class: 'btn icon ghost small', title: 'Remove', 'aria-label': `Remove ${k.name}`, onclick: () => attempt(() => removeKey(k)) }, icon('trash-2', 'sm')))))
      : el('p', { class: 'muted small' }, 'None yet.');
    const passkeys = section('fingerprint', 'Passkeys', a.passkeys.length ? { cls: 'ok', text: plural(a.passkeys.length, 'passkey') } : null,
      el('p', { class: 'muted small' }, 'Sign in with Windows Hello, your phone, a password manager or a security key. A passkey that asks for your PIN, fingerprint or face signs you in without your password.'),
      keys,
      canAdd
        ? el('div', { class: 'row-actions left' }, el('button', { type: 'button', class: 'btn small', onclick: () => attempt(addKey) }, icon('plus', 'sm'), 'Add a passkey'))
        : el('p', { class: 'sec-note small' }, a.passkeysHere
          ? 'This browser can\'t make passkeys. Try another browser.'
          : `Passkeys need the console's web address with a name, not an IP address like ${a.address}. Open the console that way to add one.`));

    async function addKey() {
      const r = await askPassword('Add a passkey', '', { ok: 'Continue', name: defaultKeyName() });
      if (!r) return;
      const options = await authCall('passkey/register-options', { password: r.password });
      await authCall('passkey/register', { ...await passkeyCreate(options), name: r.name });
      toast('Passkey added.', 'ok');
      redraw();
    }
    async function renameKey(k) {
      const name = await askText('Rename passkey', 'Name', k.name);
      if (!name || name === k.name) return;
      await authCall(`account/passkeys/${k.id}`, { name }, 'PUT');
      redraw();
    }
    async function removeKey(k) {
      if (methods <= 1) { toast('This is your only way to do the second step of signing in. Add another passkey or an authenticator app first.', 'error'); return; }
      const r = await askPassword(`Remove "${k.name}"?`, 'It won\'t sign you in to DeviceHaven any more. Delete it from the device or password manager too.', { ok: 'Remove passkey', danger: true });
      if (!r) return;
      await authCall(`account/passkeys/${k.id}/remove`, { password: r.password });
      toast('Passkey removed.', 'ok');
      redraw();
    }

    // Recovery codes
    const left = a.recoveryCodesLeft;
    const recovery = section('shield-check', 'Recovery codes',
      left === 0 ? { cls: 'warn', text: 'None left' } : { cls: left <= 3 ? 'warn' : 'ok', text: `${left} left` },
      el('p', { class: 'muted small' }, 'One-time codes for when you don\'t have your phone or passkey. Making new ones stops the old ones working.'),
      el('div', { class: 'row-actions left' }, el('button', { type: 'button', class: 'btn small', onclick: () => attempt(newCodes) }, 'Make new codes')));

    async function newCodes() {
      const r = await askPassword('Make new recovery codes?', 'Your old codes stop working.', { ok: 'Make codes' });
      if (!r) return;
      const { recoveryCodes } = await authCall('account/recovery-codes', { password: r.password });
      redraw({ codes: recoveryCodes });
    }

    const shown = notice?.codes ? el('section', { class: 'sec-block sec-codes' },
      el('h3', {}, 'Your new recovery codes'),
      el('p', { class: 'small' }, 'Save them somewhere safe now. They won\'t be shown again.'),
      ...codesBlock(notice.codes, a.username)) : null;
    body.replaceChildren(...[shown, password, appBlock, passkeys, recovery].filter(Boolean));
  }

  function defaultKeyName() {
    const p = `${navigator.userAgentData?.platform ?? navigator.platform ?? ''}`.toLowerCase();
    if (p.includes('win')) return 'Windows Hello';
    if (p.includes('android')) return 'Android phone';
    if (/iphone|ipad|ios/.test(p)) return 'iPhone';
    if (p.includes('mac')) return 'Mac';
    return 'Passkey';
  }

  function syncPersonForm() {
    $('np-scope-wrap').hidden = $('np-role').value === 'admin';
    $('np-groups').hidden = $('np-all').checked;
  }
  $('np-role').addEventListener('change', syncPersonForm);
  $('np-all').addEventListener('change', syncPersonForm);
  $('person-add').addEventListener('click', () => {
    groupChecks($('np-groups'), []);
    $('np-all').checked = true;
    syncPersonForm();
    openDrawer($('person-form'), 'Add a technician');
  });
  $('key-add').addEventListener('click', () => openDrawer($('key-form'), 'Create an API key'));

  // ---------- Start ----------

  startAuth();
})();
