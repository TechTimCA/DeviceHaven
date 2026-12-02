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
      showNotice(message);
      throw new Error(message);
    }
    return res.status === 204 ? null : res.json();
  }

  function el(tag, props = {}, ...children) {
    const node = document.createElement(tag);
    for (const [k, v] of Object.entries(props)) {
      if (v == null || v === false) continue;
      if (k === 'class') node.className = v;
      else if (k.startsWith('on')) node.addEventListener(k.slice(2), v);
      else node.setAttribute(k, v);
    }
    for (const child of children) {
      if (child == null) continue;
      node.append(child instanceof Node ? child : document.createTextNode(String(child)));
    }
    return node;
  }

  let noticeTimer;
  function showNotice(text, sticky = false) {
    const n = $('notice');
    n.textContent = text;
    n.hidden = false;
    clearTimeout(noticeTimer);
    if (!sticky) noticeTimer = setTimeout(() => { n.hidden = true; }, 7000);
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

  /** A list of PC checkboxes; "All PCs" ticked by default. */
  async function pcCheckboxes(containerId) {
    if (state.devices.length === 0) {
      try { state.devices = await api('devices'); } catch { /* shown when signed in */ }
    }
    const active = state.devices.filter((d) => !d.revoked);
    $(containerId).replaceChildren(
      el('label', {}, el('input', { type: 'checkbox', value: 'all', checked: 'checked', 'data-all': '1' }), `All PCs (${active.length})`),
      ...active.map((d) => el('label', {}, el('input', { type: 'checkbox', value: d.id }), d.hostname)));
  }

  // ---------- Views ----------

  const titles = {
    console: ['Console', 'Every device on your network at a glance'],
    updates: ['Updates', 'App and Windows updates waiting on your PCs'],
    alerts: ['Alerts', 'Problems on your PCs, and where you hear about them'],
    reports: ['Reports', 'Patch status, health, hardware and software, ready to export'],
    apps: ['Apps', 'Install apps on any PC, and choose what people can install themselves'],
    packages: ['Packages', 'Your own MSI and EXE installers, sent to any PC'],
    schedules: ['Schedules', 'Scripts, installs, restarts and wake-ups that run on their own'],
    imaging: ['Imaging', 'Windows set up your way, installed with nobody at the PC'],
    scripts: ['Scripts', 'Run PowerShell on your PCs and see what it prints'],
    groups: ['Groups & policies', 'Updates, settings, admin passwords and remote screen rules for each group of PCs'],
    security: ['Security score', 'How well protected each PC is, and what to fix first'],
    backup: ['Backup & restore', 'An encrypted copy of this server, ready to bring back anywhere'],
    messages: ['Messages & restarts', 'Tell users something, or ask PCs to restart'],
    add: ['Add devices', 'Create a code, then install the agent with the MSI'],
    settings: ['Agent settings', 'How often agents check in and report'],
    audit: ['Security & audit', 'Everything that changed, and the server\'s identity'],
    people: ['People & access', 'Who can sign in, and API keys for other tools'],
  };

  function show(view) {
    if (!titles[view]) view = 'console';
    document.querySelectorAll('.view').forEach((v) => { v.hidden = v.id !== `view-${view}`; });
    document.querySelectorAll('.nav a').forEach((a) => a.classList.toggle('active', a.dataset.view === view));
    $('title').textContent = titles[view][0];
    $('subtitle').textContent = titles[view][1];
    if (view === 'audit') loadAudit();
    if (view === 'settings') { fillSettings(); loadAgentUpdates().catch(() => {}); }
    if (view === 'updates') loadUpdates();
    if (view === 'messages') fillTargets();
    if (view === 'people') loadPeople();
    if (view === 'groups') loadGroups();
    if (view === 'alerts') loadAlerts();
    if (view === 'apps') loadCatalog();
    if (view === 'packages') loadPackages();
    if (view === 'schedules') loadSchedules();
    if (view === 'imaging') loadImaging();
    if (view === 'scripts') loadScripts();
    if (view === 'reports') loadReport(currentReport);
    if (view === 'security') loadSecurity();
    if (view === 'backup') loadBackup();
  }

  window.addEventListener('hashchange', () => show(location.hash.slice(1)));

  // ---------- Console ----------

  async function loadDevices() {
    try {
      [state.devices, state.settings, state.server, state.updates] =
        await Promise.all([api('devices'), api('settings/agent'), api('server'), api('updates')]);
      state.groups = await api('groups');
      state.alerts = await api('alerts');
      state.agentUpdates = await api('agent-updates');
    } catch { return; }
    $('version').textContent = `v${state.server.version}`;
    renderDevices();
  }

  /** Is a newer agent available for this PC? */
  function outdated(d) {
    const v = state.agentUpdates?.available?.version;
    if (!v || !d.agentVersion) return false;
    const a = v.split('.').map(Number), b = d.agentVersion.split('.').map(Number);
    for (let i = 0; i < 3; i++) { if ((a[i] || 0) !== (b[i] || 0)) return (a[i] || 0) > (b[i] || 0); }
    return false;
  }

  function renderDevices() {
    const active = state.devices.filter((d) => !d.revoked);
    const online = active.filter(isOnline).length;
    $('s-total').textContent = active.length;
    $('s-online').textContent = online;
    $('s-offline').textContent = active.length - online;
    $('s-online-note').textContent = active.length ? `${Math.round((online / active.length) * 100)}% of devices` : '';
    $('s-offline-note').textContent = active.length - online ? 'Not checked in recently' : '';
    const waiting = state.updates.length;
    const pcs = new Set(state.updates.flatMap((u) => u.devices.map((d) => d.id))).size;
    $('s-updates').textContent = waiting;
    $('s-updates-note').textContent = waiting ? `On ${pcs} PC${pcs === 1 ? '' : 's'}` : 'All up to date';
    $('nav-updates').textContent = waiting;
    $('nav-updates').hidden = waiting === 0;
    const problems = state.alerts?.active?.length ?? 0;
    $('nav-alerts').textContent = problems;
    $('nav-alerts').hidden = problems === 0;

    const term = $('search').value.trim().toLowerCase();
    const rows = active.filter((d) => !term || `${d.hostname} ${d.osName} ${d.groupName ?? ''} ${d.primaryIp ?? ''} ${d.lastIp ?? ''}`.toLowerCase().includes(term));
    const body = $('devices');
    body.replaceChildren(...rows.map((d) => {
      const on = isOnline(d);
      return el('tr', {},
        el('td', { class: 'name' }, d.hostname),
        el('td', {}, el('span', { class: `status ${on ? 'ok' : 'bad'}` }, on ? 'Online' : 'Offline'),
          d.live ? el('span', { class: 'pill live', title: 'Live connection: jobs start within seconds' }, 'Live') : null),
        el('td', {}, d.groupName ?? 'Everyone'),
        el('td', {}, d.osName),
        el('td', {}, d.agentVersion, outdated(d) ? el('span', { class: 'pill', title: `Agent ${state.agentUpdates.available.version} is available` }, 'Update') : null),
        el('td', {}, ago(d.lastSeen)),
        el('td', {}, d.primaryIp ?? d.lastIp ?? '–'),
        el('td', {}, el('button', { type: 'button', class: 'btn small', onclick: () => openDevice(d.id) }, 'Details')));
    }));
    $('empty').hidden = active.length > 0;
  }

  $('search').addEventListener('input', renderDevices);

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

  async function approve(items) {
    const r = await api('updates/approve', { method: 'POST', body: JSON.stringify({ items }) });
    showNotice(r.installs ? `Approved ${r.installs} install${r.installs === 1 ? '' : 's'}. They start at each PC's next check-in.` : 'Those updates were already approved.');
    await loadDevices();
    loadUpdates();
  }

  async function loadUpdates() {
    state.updates = await api('updates');
    const apps = state.updates.filter((u) => u.kind === 'app');
    const wins = state.updates.filter((u) => u.kind === 'windows');
    const devicesCell = (u) => el('td', { title: u.devices.map((d) => d.hostname).join(', ') },
      u.devices.length === 1 ? u.devices[0].hostname : `${u.devices.length} PCs`);
    const approveBtn = (u) => u.devices.every((d) => d.approvalStatus === 'approved') ? '' :
      el('button', { type: 'button', class: 'btn small', onclick: () => approve([{ kind: u.kind, key: u.key }]) }, 'Approve');

    $('app-updates').replaceChildren(...apps.map((u) => el('tr', {},
      el('td', { class: 'name' }, u.title),
      el('td', {}, `${u.devices[0]?.currentVersion ?? '?'} → ${u.availableVersion ?? '?'}`),
      devicesCell(u), el('td', {}, statusPill(u.devices)), el('td', {}, approveBtn(u)))));
    $('windows-updates').replaceChildren(...wins.map((u) => el('tr', {},
      el('td', { class: 'name' }, u.title), el('td', {}, u.kb ?? '–'), el('td', {}, severityPill(u.severity)),
      devicesCell(u), el('td', {}, statusPill(u.devices)), el('td', {}, approveBtn(u)))));

    $('no-app-updates').hidden = apps.length > 0;
    $('no-windows-updates').hidden = wins.length > 0;
    const pendingApps = apps.filter((u) => u.devices.some((d) => d.approvalStatus !== 'approved'));
    const pendingWins = wins.filter((u) => u.devices.some((d) => d.approvalStatus !== 'approved'));
    $('approve-all-apps').hidden = pendingApps.length < 2;
    $('approve-all-windows').hidden = pendingWins.length < 2;
    $('approve-all-apps').onclick = () => approve(pendingApps.map((u) => ({ kind: u.kind, key: u.key })));
    $('approve-all-windows').onclick = () => approve(pendingWins.map((u) => ({ kind: u.kind, key: u.key })));
  }

  $('scan-all').addEventListener('click', async () => {
    const r = await api('commands/broadcast', { method: 'POST', body: JSON.stringify({ kind: 'updates.scan' }) });
    showNotice(`Asked ${r.devices} PC${r.devices === 1 ? '' : 's'} to look for updates. Results appear here within a few minutes.`);
  });

  // ---------- Groups ----------

  const dayNames = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'];
  const hourName = (h) => (h % 24 === 0 ? 'Midnight' : h === 12 ? 'Noon' : h < 12 ? `${h} am` : `${h - 12} pm`);

  function windowsText(p) {
    if (p.windowsAuto === 'off') return 'You approve';
    const what = p.windowsAuto === 'security' ? 'Security' : 'All';
    return `${what}, after ${p.windowsDelayDays} day${p.windowsDelayDays === 1 ? '' : 's'}${p.skipDrivers ? ', no drivers' : ''}`;
  }
  function appsText(p) {
    if (p.appsAuto === 'off') return 'You approve';
    const what = p.appsAuto === 'all' ? 'All apps' : `${(p.appAllowList ?? []).length} listed app${(p.appAllowList ?? []).length === 1 ? '' : 's'}`;
    return `${what}, after ${p.appDelayDays} day${p.appDelayDays === 1 ? '' : 's'}`;
  }
  function describePolicy(g) {
    const p = g.policy;
    return `Windows: ${windowsText(p).toLowerCase()}. Apps: ${appsText(p).toLowerCase()}. ${g.windowText ? `Installs ${g.windowText}.` : 'Installs any time.'}`;
  }

  async function loadGroups() {
    state.groups = await api('groups');
    const admin = state.me?.role === 'admin';
    $('groups').replaceChildren(...state.groups.map((g) => el('tr', {},
      el('td', { class: 'name' }, g.name),
      el('td', {}, g.deviceCount),
      el('td', {}, windowsText(g.policy)),
      el('td', {}, appsText(g.policy)),
      el('td', {}, g.windowText ?? 'Any time'),
      el('td', {}, el('div', { class: 'row-actions' },
        el('button', { type: 'button', class: 'btn small', onclick: () => editGroup(g) }, admin ? 'Edit' : 'View'),
        g.isDefault || !admin ? null : el('button', { type: 'button', class: 'btn small danger', onclick: () => deleteGroup(g) }, 'Delete'))))));
  }

  async function deleteGroup(g) {
    if (!window.confirm(`Delete the ${g.name} group? Its ${g.deviceCount} PC(s) move to Everyone.`)) return;
    await api(`groups/${g.id}`, { method: 'DELETE' });
    $('group-form').hidden = true;
    showNotice(`Deleted ${g.name}.`);
    loadGroups();
    loadDevices();
  }

  // Fill the hour pickers and day checkboxes once.
  for (const id of ['gf-start', 'gf-end']) {
    $(id).replaceChildren(...Array.from({ length: 24 }, (_, h) => el('option', { value: h }, hourName(h))));
  }
  $('gf-days').replaceChildren(...dayNames.map((name, i) =>
    el('label', {}, el('input', { type: 'checkbox', value: i }), name)));

  let editing = null;
  function syncGroupForm() {
    $('gf-window').hidden = !$('gf-window-on').checked;
    $('gf-list-wrap').hidden = $('gf-apps').value !== 'listed';
    $('gf-win-days').disabled = $('gf-win').value === 'off';
    $('gf-drivers').disabled = $('gf-win').value === 'off';
    $('gf-app-days').disabled = $('gf-apps').value === 'off';
    $('gf-laps-wrap').hidden = !$('gf-laps').checked;
  }
  for (const id of ['gf-window-on', 'gf-apps', 'gf-win', 'gf-laps']) $(id).addEventListener('change', syncGroupForm);
  $('gf-settings-search').addEventListener('input', filterPolicySettings);
  $('gf-settings-on').addEventListener('change', filterPolicySettings);

  let policyCatalog = null;
  /** The group's settings, as "id" or "id=value", shown as a searchable list with a value box where one is needed. */
  async function fillPolicySettings(chosen) {
    policyCatalog ??= await api('policy-catalog');
    const picked = new Map(chosen.map((e) => { const i = e.indexOf('='); return i < 0 ? [e, null] : [e.slice(0, i), e.slice(i + 1)]; }));
    const readOnly = state.me?.role !== 'admin';
    const groups = [...new Set(policyCatalog.map((t) => t.group))];
    $('gf-settings').replaceChildren(...groups.map((g) => {
      const items = policyCatalog.filter((t) => t.group === g);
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
              t.locked ? el('span', { class: 'pill locked', title: 'Windows greys this out and says it\'s managed by your organization' }, '🔒 Locked')
                : el('span', { class: 'pill', title: 'Windows has no lock for this. Group Policy puts it back if someone changes it.' }, 'Enforced')),
            input ? el('label', { class: 'policy-value' }, el('span', { class: 'small muted' }, p.label), input) : null,
            t.description ? el('small', { class: 'muted' }, t.description) : null,
            t.note ? el('small', { class: 'warn-check' }, t.note) : null);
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


  function editGroup(g) {
    editing = g;
    $('group-saved').hidden = true;
    const p = g.policy;
    $('gf-title').textContent = g.name;
    $('gf-name').value = g.name;
    $('gf-name').disabled = g.isDefault;
    $('gf-win').value = p.windowsAuto;
    $('gf-win-days').value = p.windowsDelayDays;
    $('gf-drivers').checked = p.skipDrivers;
    $('gf-apps').value = p.appsAuto;
    $('gf-list').value = (p.appAllowList ?? []).join('\n');
    $('gf-app-days').value = p.appDelayDays;
    $('gf-window-on').checked = !!p.window;
    $('gf-unattended').checked = !!p.remoteUnattended;
    $('gf-signin').checked = !!p.remoteAtSignIn;
    const laps = p.adminPassword ?? { account: 'DHAdmin', length: 20, rotateDays: 30, afterRevealHours: 8 };
    $('gf-laps').checked = !!p.adminPassword?.enabled;
    $('gf-laps-account').value = laps.account;
    $('gf-laps-length').value = laps.length;
    $('gf-laps-days').value = laps.rotateDays;
    $('gf-laps-after').value = laps.afterRevealHours;
    fillPolicySettings(p.settings ?? []);
    $('gf-registry').value = (p.registry ?? []).map((v) => `${v.hive}\\${v.path} | ${v.name} | ${v.type} | ${v.value}`).join('\n');
    const w = p.window ?? { days: [1, 2, 3, 4, 5], startHour: 22, endHour: 5 };
    $('gf-days').querySelectorAll('input').forEach((b) => { b.checked = w.days.includes(Number(b.value)); });
    $('gf-start').value = w.startHour;
    $('gf-end').value = w.endHour;
    const waiting = [...new Set(state.updates.filter((u) => u.kind === 'app').map((u) => u.key))];
    $('gf-list-hint').textContent = waiting.length ? `Apps with updates waiting right now: ${waiting.slice(0, 12).join(', ')}` : '';
    const readOnly = state.me?.role !== 'admin';
    $('group-form').querySelectorAll('input, select, textarea, button[type=submit]').forEach((x) => { if (readOnly) x.disabled = true; });
    syncGroupForm();
    $('group-form').hidden = false;
    $('group-form').scrollIntoView({ behavior: 'smooth', block: 'start' });
  }

  $('gf-cancel').addEventListener('click', () => { $('group-form').hidden = true; editing = null; });

  $('group-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    if (!editing) return;
    const days = [...$('gf-days').querySelectorAll('input:checked')].map((b) => Number(b.value));
    if ($('gf-window-on').checked && days.length === 0) { showNotice('Pick at least one day for the maintenance window.'); return; }
    const policy = {
      windowsAuto: $('gf-win').value,
      windowsDelayDays: Number($('gf-win-days').value),
      skipDrivers: $('gf-drivers').checked,
      appsAuto: $('gf-apps').value,
      appAllowList: $('gf-list').value.split(/[\s,]+/).map((x) => x.trim()).filter(Boolean),
      appDelayDays: Number($('gf-app-days').value),
      window: $('gf-window-on').checked ? { days, startHour: Number($('gf-start').value), endHour: Number($('gf-end').value) } : null,
      remoteUnattended: $('gf-unattended').checked,
      remoteAtSignIn: $('gf-signin').checked,
      adminPassword: $('gf-laps').checked ? {
        enabled: true, account: $('gf-laps-account').value.trim() || 'DHAdmin', length: Number($('gf-laps-length').value),
        rotateDays: Number($('gf-laps-days').value), afterRevealHours: Number($('gf-laps-after').value),
      } : null,
      settings: chosenPolicySettings(),
      registry: [],
    };
    try { policy.registry = parseRegistry($('gf-registry').value); } catch (err) { showNotice(err.message); return; }
    await api(`groups/${editing.id}`, { method: 'PUT', body: JSON.stringify({ name: $('gf-name').value.trim(), policy }) });
    $('group-saved').hidden = false;
    setTimeout(() => { $('group-saved').hidden = true; }, 3000);
    await loadGroups();
    editing = state.groups.find((g) => g.id === editing.id) ?? null;
    if (editing) $('gf-title').textContent = editing.name;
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
    offline: 'PC offline', low_disk: 'Disk almost full', defender_off: 'Virus protection off', bitlocker_off: 'BitLocker off',
    drive_problem: 'Drive may be failing', battery_worn: 'Battery worn', update_failed: 'Update failed', restart_overdue: 'Restart overdue',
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

  async function loadAlerts() {
    const a = state.alerts = await api('alerts');
    const admin = state.me?.role === 'admin';
    $('problems').replaceChildren(...a.active.map((p) => el('tr', {},
      el('td', { class: 'name' }, p.hostname),
      el('td', {}, kindNames[p.kind] ?? p.title),
      el('td', {}, p.message),
      el('td', {}, ago(p.since)),
      el('td', {}, p.alertedAt ? el('span', { class: 'pill approved' }, 'Sent') : el('span', { class: 'pill' }, p.kind === 'restart_overdue' ? 'Waiting' : 'Pending')))));
    $('no-problems').hidden = a.active.length > 0;

    $('destinations').replaceChildren(...a.destinations.map((d) => el('tr', {},
      el('td', { class: 'name' }, d.name),
      el('td', {}, destNames[d.kind] ?? d.kind),
      el('td', {}, el('code', {}, d.target)),
      el('td', { class: d.lastResult ? (/^Sent/.test(d.lastResult) ? 'result-ok' : 'result-bad') : '' }, d.lastResult ? `${d.lastResult} · ${ago(d.lastSentAt)}` : 'Nothing sent yet'),
      el('td', {}, el('div', { class: 'row-actions' },
        d.enabled ? null : el('span', { class: 'pill paused' }, 'Paused'),
        !admin ? null : el('button', { type: 'button', class: 'btn small', onclick: () => testDestination(d) }, 'Send test'),
        !admin ? null : el('button', { type: 'button', class: 'btn small', onclick: () => toggleDestination(d) }, d.enabled ? 'Pause' : 'Resume'),
        !admin ? null : el('button', { type: 'button', class: 'btn small danger', onclick: () => deleteDestination(d) }, 'Delete'))))));
    $('no-destinations').hidden = a.destinations.length > 0;

    const s = a.settings;
    document.querySelectorAll('#alert-rules input[data-kind]').forEach((b) => { b.checked = s.kinds.includes(b.dataset.kind); b.disabled = !admin; });
    $('ar-offline').value = s.offlineHours;
    $('ar-restart').value = s.restartOverdueHours;
    $('ar-resolved').checked = s.notifyResolved;
    for (const id of ['ar-offline', 'ar-restart', 'ar-resolved']) $(id).disabled = !admin;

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
    if (!window.confirm(`Delete ${d.name}? Alerts stop going there.`)) return;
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
    await loadAlerts();
    const added = state.alerts.destinations.find((d) => d.id === r.id);
    if (added) testDestination(added);
  });

  $('alert-rules').addEventListener('submit', async (e) => {
    e.preventDefault();
    const kinds = [...document.querySelectorAll('#alert-rules input[data-kind]:checked')].map((b) => b.dataset.kind);
    await api('alerts/settings', { method: 'PUT', body: JSON.stringify({
      kinds, offlineHours: Number($('ar-offline').value), restartOverdueHours: Number($('ar-restart').value), notifyResolved: $('ar-resolved').checked }) });
    $('rules-saved').hidden = false;
    setTimeout(() => { $('rules-saved').hidden = true; }, 3000);
  });

  // ---------- Reports ----------

  const reportTabs = [['updates', 'Patch status'], ['health', 'Health'], ['hardware', 'Hardware'], ['software', 'Installed software']];
  let currentReport = 'updates';
  let report = null;
  let sort = { col: 0, dir: 1 };
  const badWords = /^(Update failed|Security updates missing|Off|Off or another product|Unhealthy)$|Warning|Unhealthy|read errors|Disk almost full|failing/;
  const warnWords = /^(Updates waiting|Restart needed|Not scanned|Yes)$/;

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

  async function loadCatalog() {
    const data = state.catalog = await api('catalog');
    const admin = state.me?.role === 'admin';
    $('catalog').replaceChildren(...data.apps.map((a) => {
      const self = el('input', { type: 'checkbox', 'aria-label': `Self-service for ${a.name}` });
      self.checked = a.selfService;
      self.disabled = !admin;
      self.addEventListener('change', async () => {
        await api(`catalog/${encodeURIComponent(a.id)}`, { method: 'PUT', body: JSON.stringify({ selfService: self.checked }) });
        showNotice(self.checked ? `${a.name} now appears in the tray menu on every PC (after their next check-in).` : `${a.name} is no longer offered in the tray.`);
      });
      return el('tr', {},
        el('td', { class: 'name' }, a.name),
        el('td', {}, el('code', {}, a.id)),
        el('td', {}, a.publisher ?? '–'),
        el('td', {}, el('label', { class: 'check' }, self, a.selfService ? 'In the tray' : 'Admin only')),
        el('td', {}, admin ? el('button', { type: 'button', class: 'btn small danger', onclick: async () => {
          if (!window.confirm(`Take ${a.name} out of the catalog? It stays installed on PCs that have it.`)) return;
          await api(`catalog/${encodeURIComponent(a.id)}`, { method: 'DELETE' });
          loadCatalog();
        } }, 'Remove from catalog') : ''));
    }));
    $('no-catalog').hidden = data.apps.length > 0;
    const have = new Set(data.apps.map((a) => a.id.toLowerCase()));
    $('cat-suggestions').replaceChildren(...data.suggestions.filter((s) => !have.has(s.id.toLowerCase())).map((s) =>
      el('button', { type: 'button', title: s.id, onclick: async () => {
        await api('catalog', { method: 'POST', body: JSON.stringify({ id: s.id, name: s.name, publisher: s.publisher, selfService: false }) });
        loadCatalog();
      } }, `+ ${s.name}`)));
    $('appjob-apps').replaceChildren(...data.apps.map((a) => el('label', {}, el('input', { type: 'checkbox', value: a.id }), a.name)));
    pcCheckboxes('appjob-pcs');
  }

  $('catalog-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    await api('catalog', { method: 'POST', body: JSON.stringify({ id: $('cat-id').value.trim(), name: $('cat-name').value.trim() || null, selfService: $('cat-self').checked }) });
    $('cat-id').value = ''; $('cat-name').value = ''; $('cat-self').checked = false;
    loadCatalog();
  });

  $('appjob-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const uninstall = e.submitter?.dataset.action === 'uninstall';
    const appIds = [...$('appjob-apps').querySelectorAll('input:checked')].map((b) => b.value);
    if (appIds.length === 0) { showNotice('Pick at least one app.'); return; }
    const deviceIds = chosenDevices('appjob-pcs');
    if (deviceIds && deviceIds.length === 0) { showNotice('Pick at least one PC.'); return; }
    if (uninstall && !window.confirm(`Remove ${appIds.length} app(s) from ${deviceIds ? deviceIds.length : 'every'} PC?`)) return;
    const r = await api('catalog/jobs', { method: 'POST', body: JSON.stringify({ appIds, deviceIds, uninstall }) });
    $('appjob-sent').textContent = `${uninstall ? 'Removing' : 'Installing'} on ${r.devices} PC${r.devices === 1 ? '' : 's'}. Users get a notification when it's done.`;
    $('appjob-sent').hidden = false;
    setTimeout(() => { $('appjob-sent').hidden = true; }, 6000);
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

  async function loadImaging() {
    imaging = await api('imaging');
    if (!state.groups.length) state.groups = await api('groups');
    const admin = state.me?.role === 'admin';
    $('iso-space').textContent = `${gb(imaging.freeBytes)} free on the server`;
    $('isos').replaceChildren(...imaging.sources.map((s) => el('tr', {},
      el('td', { class: 'name', title: `SHA-256 ${s.sha256}` }, s.name, el('div', { class: 'muted small' }, s.fileName)),
      el('td', {}, s.editions.map((e) => e.name).join(', ')),
      el('td', {}, gb(s.sizeBytes)),
      el('td', {}, admin ? el('button', { type: 'button', class: 'btn small danger', onclick: async () => {
        if (!window.confirm(`Delete ${s.name}?`)) return;
        await api(`imaging/sources/${s.id}`, { method: 'DELETE' });
        loadImaging();
      } }, 'Delete') : ''))));
    $('driver-packs').replaceChildren(...imaging.drivers.map((d) => el('tr', {},
      el('td', { class: 'name' }, d.name, el('div', { class: 'muted small' }, d.fileName)),
      el('td', {}, bytes(d.sizeBytes)),
      el('td', {}, admin ? el('button', { type: 'button', class: 'btn small danger', onclick: async () => {
        if (!window.confirm(`Delete ${d.name}?`)) return;
        await api(`imaging/drivers/${d.id}`, { method: 'DELETE' });
        loadImaging();
      } }, 'Delete') : ''))));

    const builders = imaging.builders.filter((b) => b.scriptsAllowed !== false);
    $('images').replaceChildren(...imaging.images.map((i) => {
      const source = imaging.sources.find((s) => s.id === i.sourceId);
      const picker = el('select', { class: 'group-select', 'aria-label': 'Build on' },
        ...builders.map((b) => el('option', { value: b.id }, `${b.hostname}${b.live ? '' : ' (offline)'}`)));
      if (i.builderId && builders.some((b) => b.id === i.builderId)) picker.value = i.builderId;
      const busy = i.status === 'building' || i.status === 'inspecting';
      return el('tr', {},
        el('td', { class: 'name' }, i.name),
        el('td', {}, i.editionName, el('div', { class: 'muted small' }, source?.name ?? 'ISO deleted')),
        el('td', {}, imageStatus(i)),
        el('td', {}, i.builtAt ? `${ago(i.builtAt)} · ${gb(i.files.filter((f) => f.name === 'install.wim').reduce((a, f) => a + f.sizeBytes, 0))}` : '–'),
        el('td', {}, el('div', { class: 'row-actions' },
          admin && !busy && builders.length ? picker : null,
          admin && !busy ? el('button', { type: 'button', class: 'btn small primary', onclick: async () => {
            if (!picker.value) return;
            await api(`imaging/images/${i.id}/build`, { method: 'POST', body: JSON.stringify({ deviceId: picker.value }) });
            showNotice(`Building on ${picker.selectedOptions[0].textContent}. It takes 20–60 minutes and needs about 3 times the ISO's size free on that PC.`);
            loadImaging();
          } }, i.builtVersion ? 'Build again' : 'Build') : null,
          admin && !busy && !i.inspection ? el('button', { type: 'button', class: 'btn small', title: 'Find out exactly which apps this edition installs, so you can choose', onclick: async () => {
            if (!picker.value) return;
            await api(`imaging/images/${i.id}/build`, { method: 'POST', body: JSON.stringify({ deviceId: picker.value, inspect: true }) });
            showNotice(`${picker.selectedOptions[0].textContent} is reading the image's apps. Then open Edit to choose.`);
            loadImaging();
          } }, 'Read its apps') : null,
          i.builtVersion ? el('a', { class: 'btn small', href: `/api/admin/imaging/images/${i.id}/usb`, title: 'A ZIP of the files to copy onto a FAT32 USB drive' }, 'USB files') : null,
          el('button', { type: 'button', class: 'btn small', onclick: () => editImage(i) }, admin ? 'Edit' : 'View'),
          el('button', { type: 'button', class: 'btn small', onclick: async () => {
            const r = await fetch(`/api/admin/imaging/images/${i.id}/log`, { headers: { 'X-DeviceHaven': '1' } });
            const text = await r.text();
            showNotice(text ? text.trim().split('\n').slice(-6).join(' · ') : 'Nothing logged yet.', true);
          } }, 'Log'))));
    }));
    if (!builders.length && admin && imaging.images.length) showNotice('Images are built on a Windows PC with the agent (not installed with ALLOWSCRIPTS=0). Enrol one first.');
    $('no-images').hidden = imaging.images.length > 0;
    if (admin) loadNetwork().catch(() => {});
    clearTimeout(imagingTimer);
    if (imaging.images.some((i) => i.status === 'building' || i.status === 'inspecting'))
      imagingTimer = setTimeout(() => { if (!$('view-imaging').hidden) loadImaging(); }, 5000);
  }

  // Network installs
  let netTimer = null;

  async function loadNetwork() {
    const n = await api('imaging/network');
    $('net-on').checked = n.settings.enabled;
    $('net-image').replaceChildren(...n.bootableImages.map((i) => el('option', { value: i.id }, i.name)));
    if (n.settings.bootImageId) $('net-image').value = n.settings.bootImageId;
    $('net-image').disabled = n.bootableImages.length === 0;
    $('net-ip').textContent = n.addresses.join(' or ') || 'this server\'s address';
    $('net-state').textContent = n.problem ? `Not running: ${n.problem}`
      : n.running ? `Running: answering on UDP port ${n.port}.`
      : n.bootableImages.length ? 'Off.' : 'Build an image first: its build also makes the network boot files.';
    $('net-state').className = `small ${n.problem ? 'warn' : n.running ? 'ok' : 'muted'}`;
    const images = imaging?.images.filter((i) => i.builtVersion > 0) ?? [];
    $('net-sessions').replaceChildren(...n.sessions.map((sess) => {
      const h = sess.hello;
      const imagePick = el('select', { class: 'group-select', 'aria-label': 'Image' }, ...images.map((i) => el('option', { value: i.id }, i.name)));
      const diskPick = el('select', { class: 'group-select', 'aria-label': 'Disk' },
        ...(h.disks.length ? h.disks : [{ number: 0, name: 'Disk 0', sizeBytes: 0 }]).map((d) => el('option', { value: d.number }, `Disk ${d.number}${d.sizeBytes ? ` (${Math.round(d.sizeBytes / 1e9)} GB)` : ''}`)));
      const waiting = sess.status === 'waiting';
      return el('tr', {},
        el('td', { class: 'name' }, el('strong', {}, sess.code)),
        el('td', {}, `${h.manufacturer ?? ''} ${h.model ?? ''}`.trim() || 'Unknown PC', el('div', { class: 'muted small' }, `Serial ${h.serial ?? '?'} · ${h.macs.join(', ')} · ${sess.ip}`)),
        el('td', {}, h.disks.map((d) => `${d.number}: ${d.name ?? ''} ${Math.round(d.sizeBytes / 1e9)} GB`).join('; ') || '–'),
        el('td', { class: sess.failed ? 'warn' : '' }, waiting ? 'Waiting for you' : sess.status === 'rejected' ? 'Cancelled'
          : el('div', {}, `${sess.imageName}: ${sess.step ?? 'starting'} ${sess.percent}%`, el('progress', { class: 'bar', max: 100, value: sess.percent }))),
        el('td', {}, waiting ? el('div', { class: 'row-actions' },
          imagePick, diskPick,
          el('button', { type: 'button', class: 'btn small danger', onclick: async () => {
            if (!imagePick.value) { showNotice('Build an image first.'); return; }
            if (!window.confirm(`Erase disk ${diskPick.value} of the PC showing code ${sess.code} and install ${imagePick.selectedOptions[0].textContent}?`)) return;
            await api(`imaging/network/${sess.id}/approve`, { method: 'POST', body: JSON.stringify({ imageId: imagePick.value, diskNumber: Number(diskPick.value) }) });
            loadNetwork();
          } }, 'Erase and install'),
          el('button', { type: 'button', class: 'btn small', onclick: async () => {
            await api(`imaging/network/${sess.id}/reject`, { method: 'POST' });
            loadNetwork();
          } }, 'Cancel')) : ''));
    }));
    $('net-none').hidden = n.sessions.length > 0;
    clearTimeout(netTimer);
    if (n.settings.enabled) netTimer = setTimeout(() => { if (!$('view-imaging').hidden) loadNetwork().catch(() => {}); }, 4000);
  }

  $('net-save').addEventListener('click', async () => {
    await api('imaging/network', { method: 'PUT', body: JSON.stringify({ enabled: $('net-on').checked, bootImageId: $('net-image').value || null }) });
    loadNetwork();
  });

  // Uploads
  async function imagingUpload(fileInput, bar, path, what) {
    const file = $(fileInput).files[0];
    if (!file) { showNotice(`Choose the ${what} first.`); return; }
    $(bar).hidden = false;
    $(bar).value = 0;
    try {
      await upload(`${path}?${new URLSearchParams({ fileName: file.name })}`, file, (f) => { $(bar).value = f; });
      showNotice(`${file.name} uploaded.`);
      $(fileInput).value = '';
      loadImaging();
    } catch { /* message shown */ } finally { $(bar).hidden = true; }
  }
  $('iso-upload').addEventListener('click', () => imagingUpload('iso-file', 'iso-progress', 'imaging/sources', 'Windows ISO'));
  $('drv-upload').addEventListener('click', () => imagingUpload('drv-file', 'drv-progress', 'imaging/drivers', 'driver ZIP'));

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
  $('if-source').addEventListener('change', () => fillEditions());

  function fillApps(chosen, inspection) {
    const isKept = (name) => imaging.protectedApps.some((p) => name.toLowerCase().startsWith(p.toLowerCase()));
    const known = new Map(imaging.apps.map((a) => [a.name.toLowerCase(), a.title]));
    const list = inspection?.apps?.length
      ? inspection.apps.map((a) => ({ name: a.displayName, title: known.get(a.displayName.toLowerCase()) ?? a.displayName }))
      : imaging.apps.map((a) => ({ name: a.name, title: a.title }));
    $('if-apps-note').textContent = inspection?.apps?.length
      ? `The ${inspection.apps.length} apps this edition actually installs for every user. Greyed-out ones are needed by Windows or DeviceHaven.`
      : 'Apps Windows 11 usually installs for every user. After a first build, this shows exactly what your edition has.';
    $('if-apps').replaceChildren(...list.map((a) => {
      const box = el('input', { type: 'checkbox', value: a.name });
      box.checked = chosen.some((c) => c.toLowerCase() === a.name.toLowerCase());
      box.disabled = isKept(a.name);
      return el('label', { class: isKept(a.name) ? 'kept' : '', title: a.name }, box, a.title);
    }));
  }

  function fillTweaks(chosen) {
    const groups = [...new Set(imaging.tweaks.map((t) => t.group))];
    $('if-tweaks').replaceChildren(...groups.map((g) => el('div', { class: 'tweak-group' },
      el('h4', {}, g),
      el('div', { class: 'tweak-list' }, ...imaging.tweaks.filter((t) => t.group === g).map((t) => {
        const box = el('input', { type: 'checkbox', value: t.id });
        box.checked = chosen.includes(t.id);
        return el('label', {}, box, el('span', {}, t.title, t.description ? el('small', {}, t.description) : null));
      })))));
  }

  function editImage(i) {
    if (!imaging.sources.length) { showNotice('Upload a Windows ISO first (below).'); return; }
    editingImage = i;
    const s = i?.settings ?? {
      removeApps: imaging.apps.filter((a) => a.suggestRemoving).map((a) => a.name),
      tweaks: ['no-suggested-apps', 'min-telemetry', 'no-ad-id', 'no-tailored', 'no-web-search', 'no-finish-setup', 'file-extensions'],
      customRegistry: [], disableFeatures: [], driverIds: [],
      setup: { eraseDisk: true, adminName: 'Admin', computerName: null, timeZone: 'Mountain Standard Time', locale: 'en-US', productKey: null, enroll: true, groupId: 1, enrollDays: 30 },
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
    $('if-features').value = s.disableFeatures.join('\n');
    $('if-registry').value = s.customRegistry.map((v) => `${v.hive}\\${v.path} | ${v.name} | ${v.type} | ${v.value}`).join('\n');
    $('if-erase').checked = s.setup.eraseDisk;
    $('if-admin').value = s.setup.adminName;
    $('if-password').value = '';
    $('if-password').placeholder = i?.hasAdminPassword ? 'Unchanged' : 'At least 8 characters';
    $('if-password').required = !i?.hasAdminPassword;
    $('if-pcname').value = s.setup.computerName ?? '';
    $('if-tz').replaceChildren(...imaging.timeZones.map((z) => el('option', { value: z }, z)));
    $('if-tz').value = s.setup.timeZone;
    $('if-locale').value = s.setup.locale;
    $('if-key').value = s.setup.productKey ?? '';
    $('if-enroll').checked = s.setup.enroll;
    $('if-group').replaceChildren(...state.groups.map((g) => el('option', { value: g.id }, g.name)));
    $('if-group').value = String(s.setup.groupId);
    $('if-days').value = s.setup.enrollDays;
    $('if-enroll-wrap').hidden = !s.setup.enroll;
    $('if-delete').hidden = !i;
    $('if-preview').hidden = !i;
    if (i) $('if-preview').href = `/api/admin/imaging/images/${i.id}/autounattend.xml`;
    $('image-form').hidden = false;
    $('image-form').scrollIntoView({ behavior: 'smooth' });
  }

  $('img-new').addEventListener('click', () => editImage(null));
  $('if-close').addEventListener('click', () => { $('image-form').hidden = true; editingImage = null; });
  $('if-enroll').addEventListener('change', () => { $('if-enroll-wrap').hidden = !$('if-enroll').checked; });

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

  $('image-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    let customRegistry;
    try { customRegistry = parseRegistry($('if-registry').value); } catch (err) { showNotice(err.message); return; }
    const body = {
      name: $('if-name').value.trim(),
      sourceId: $('if-source').value,
      editionIndex: Number($('if-edition').value),
      adminPassword: $('if-password').value || null,
      settings: {
        removeApps: [...$('if-apps').querySelectorAll('input:checked')].map((b) => b.value),
        tweaks: [...$('if-tweaks').querySelectorAll('input:checked')].map((b) => b.value),
        customRegistry,
        disableFeatures: $('if-features').value.split('\n').map((l) => l.trim()).filter(Boolean),
        driverIds: [...$('if-drivers').querySelectorAll('input:checked')].map((b) => b.value),
        setup: {
          eraseDisk: $('if-erase').checked,
          adminName: $('if-admin').value.trim(),
          computerName: $('if-pcname').value.trim() || null,
          timeZone: $('if-tz').value,
          locale: $('if-locale').value,
          productKey: $('if-key').value.trim().toUpperCase() || null,
          enroll: $('if-enroll').checked,
          groupId: Number($('if-group').value),
          enrollDays: Number($('if-days').value),
        },
      },
    };
    const saved = editingImage
      ? await api(`imaging/images/${editingImage.id}`, { method: 'PUT', body: JSON.stringify(body) })
      : await api('imaging/images', { method: 'POST', body: JSON.stringify(body) });
    showNotice(`Saved ${saved.name}. Build it on a Windows PC to make the USB files.`);
    $('image-form').hidden = true;
    editingImage = null;
    loadImaging();
  });

  $('if-delete').addEventListener('click', async () => {
    if (!editingImage || !window.confirm(`Delete the image "${editingImage.name}"? USB drives already made still work until their enrolment code runs out.`)) return;
    await api(`imaging/images/${editingImage.id}`, { method: 'DELETE' });
    $('image-form').hidden = true;
    editingImage = null;
    loadImaging();
  });

  // ---------- Scheduled jobs ----------

  const jobKinds = {
    script: 'Run a script',
    'package.install': 'Install a package',
    'package.uninstall': 'Remove a package',
    restart: 'Restart PCs',
    wake: 'Wake PCs up',
    'updates.scan': 'Check for updates',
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
    const admin = state.me?.role === 'admin';
    $('schedules').replaceChildren(...data.schedules.map((j) => el('tr', { class: j.enabled ? '' : 'muted' },
      el('td', { class: 'name' }, j.name),
      el('td', {}, jobText(j), j.wakeFirst ? el('div', { class: 'muted small' }, 'Wakes PCs 5 minutes first') : null),
      el('td', {}, targetText(j.targets)),
      el('td', {}, whenText(j.when)),
      el('td', {}, j.enabled && j.nextRunAt ? new Date(j.nextRunAt).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' }) : (j.enabled ? '–' : 'Paused')),
      el('td', {}, j.lastRunAt ? ago(j.lastRunAt) : 'Not yet', j.lastResult ? el('div', { class: 'muted small' }, j.lastResult) : null),
      el('td', {}, el('div', { class: 'row-actions' },
        admin ? el('button', { type: 'button', class: 'btn small', onclick: async () => {
          if (!window.confirm(`Run "${j.name}" now?`)) return;
          const r = await api(`schedules/${j.id}/run`, { method: 'POST' });
          showNotice(r.result);
          loadSchedules();
        } }, 'Run now') : null,
        el('button', { type: 'button', class: 'btn small', onclick: () => editSchedule(j) }, admin ? 'Edit' : 'View'))))));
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
    $('sj-restart-wrap').hidden = kind !== 'restart';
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
    $('schedule-form').scrollIntoView({ behavior: 'smooth' });
  }

  $('sj-cancel').addEventListener('click', resetScheduleForm);

  $('schedule-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const kind = $('sj-kind').value;
    const repeat = $('sj-repeat').value;
    const body = {
      name: $('sj-name').value.trim(),
      enabled: $('sj-enabled').checked,
      kind,
      itemId: kind === 'script' ? $('sj-script').value : kind.startsWith('package.') ? $('sj-package').value : null,
      restartMinutes: kind === 'restart' ? Number($('sj-minutes').value) : null,
      message: kind === 'restart' ? $('sj-message').value.trim() : null,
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
    showNotice(saved.nextRunAt ? `Saved. Next run: ${new Date(saved.nextRunAt).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' })}.` : 'Saved.');
    resetScheduleForm();
    loadSchedules();
  });

  $('sj-delete').addEventListener('click', async () => {
    if (!editingSchedule || !window.confirm(`Delete "${editingSchedule.name}"? Jobs it already sent still run.`)) return;
    await api(`schedules/${editingSchedule.id}`, { method: 'DELETE' });
    resetScheduleForm();
    loadSchedules();
  });

  // ---------- Your own packages ----------

  let editingPackage = null;
  let openPackage = null;

  /** Uploads a file as the request body, reporting progress (fetch can't). */
  function upload(path, file, onProgress) {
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
        showNotice(message);
        reject(new Error(message));
      };
      x.onerror = () => { showNotice('The upload stopped: the connection to the server was lost.'); reject(new Error('network')); };
      x.send(file);
    });
  }

  function groupNames(ids) {
    if (!ids.length) return 'Only when you send it';
    return ids.map((id) => state.groups.find((g) => g.id === id)?.name ?? `Group ${id}`).join(', ');
  }

  function packageCounts(p) {
    const parts = [];
    if (p.installed) parts.push(`${p.installed} installed`);
    if (p.waiting) parts.push(`${p.waiting} waiting`);
    if (p.failed) parts.push(`${p.failed} failed`);
    return parts.join(' · ') || '–';
  }

  async function loadPackages() {
    if (!state.groups.length) { try { state.groups = await api('groups'); } catch { /* shown when signed in */ } }
    const data = await api('packages');
    state.packages = data.packages;
    state.packageMaxMB = data.maxMB;
    $('packages').replaceChildren(...data.packages.map((p) => el('tr', {},
      el('td', { class: 'name' }, p.name),
      el('td', {}, p.version),
      el('td', {}, p.kind.toUpperCase()),
      el('td', {}, bytes(p.sizeBytes)),
      el('td', {}, groupNames(p.groupIds)),
      el('td', { class: p.failed ? 'warn' : '' }, packageCounts(p)),
      el('td', {}, el('button', { type: 'button', class: 'btn small', onclick: () => showPackage(p.id) }, 'Open')))));
    $('no-packages').hidden = data.packages.length > 0;
    if (!editingPackage) resetPackageForm();
    if (openPackage) showPackage(openPackage, false);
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
    $('pkg-form').scrollIntoView({ behavior: 'smooth' });
  }

  $('pkg-file').addEventListener('change', () => {
    const f = $('pkg-file').files[0];
    if (!f) return;
    if (!$('pkg-name').value) $('pkg-name').value = f.name.replace(/\.(msi|exe)$/i, '');
    const exe = /\.exe$/i.test(f.name);
    $('pkg-install').placeholder = exe ? 'Required for an EXE, e.g. /S' : '/qn /norestart';
    $('pkg-uninstall').placeholder = exe ? 'e.g. /S' : '/qn /norestart';
  });

  $('pkg-cancel').addEventListener('click', resetPackageForm);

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
    $('pkg-saved').textContent = editingPackage ? 'Saved' : `Uploaded ${saved.name}`;
    $('pkg-saved').hidden = false;
    setTimeout(() => { $('pkg-saved').hidden = true; }, 4000);
    resetPackageForm();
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
    try { data = await api(`packages/${id}`); } catch { openPackage = null; $('pkg-detail').hidden = true; return; }
    const p = data.package;
    openPackage = p.id;
    $('pd-title').textContent = `${p.name} ${p.version}`;
    $('pd-meta').replaceChildren(
      `${p.fileName} · ${p.kind.toUpperCase()} · ${bytes(p.sizeBytes)} · uploaded ${ago(p.addedAt)} by ${p.addedBy}`, el('br'),
      'Install: ', el('code', {}, p.installArgs ?? '/qn /norestart'),
      ' · Programs list name: ', p.detectName ?? p.name, ' · Installs on its own in: ', groupNames(p.groupIds), el('br'),
      'SHA-256 ', el('span', { class: 'fingerprint' }, p.sha256));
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
    $('pkg-detail').hidden = false;
    if (scroll || !$('pd-pcs').children.length) pcCheckboxes('pd-pcs');
    if (scroll) $('pkg-detail').scrollIntoView({ behavior: 'smooth' });
    // Keep the per-PC results fresh while anything is still running.
    clearTimeout(showPackage.timer);
    if (data.devices.some((d) => d.status === 'pending' || d.status === 'sent'))
      showPackage.timer = setTimeout(() => { if (openPackage === p.id && !$('view-packages').hidden) loadPackages(); }, 5000);
  }

  $('pd-close').addEventListener('click', () => { openPackage = null; $('pkg-detail').hidden = true; });

  async function sendPackage(uninstall) {
    const p = state.packages.find((x) => x.id === openPackage);
    if (!p) return;
    const deviceIds = chosenDevices('pd-pcs');
    if (deviceIds && deviceIds.length === 0) { showNotice('Pick at least one PC.'); return; }
    if (uninstall && !window.confirm(`Remove ${p.name} from ${deviceIds ? deviceIds.length : 'every'} PC?`)) return;
    const r = await api(`packages/${p.id}/jobs`, { method: 'POST', body: JSON.stringify({ deviceIds, uninstall }) });
    $('pd-sent').textContent = `${uninstall ? 'Removing from' : 'Installing on'} ${r.devices} PC${r.devices === 1 ? '' : 's'}.`;
    $('pd-sent').hidden = false;
    setTimeout(() => { $('pd-sent').hidden = true; }, 6000);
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

  $('pd-delete').addEventListener('click', async () => {
    const p = state.packages.find((x) => x.id === openPackage);
    if (!p || !window.confirm(`Delete ${p.name}? It stays installed on PCs that have it, but you won't be able to send or remove it from here.`)) return;
    await api(`packages/${p.id}`, { method: 'DELETE' });
    openPackage = null;
    $('pkg-detail').hidden = true;
    loadPackages();
  });

  // ---------- Scripts ----------

  let editingScript = null;

  async function loadScripts() {
    state.scripts = await api('scripts');
    const admin = state.me?.role === 'admin';
    $('scripts').replaceChildren(...state.scripts.map((s) => el('tr', {},
      el('td', { class: 'name' }, s.name),
      el('td', {}, s.description ?? ''),
      el('td', {}, `${s.timeoutSeconds} s`),
      el('td', {}, `${ago(s.updatedAt)} by ${s.updatedBy}`),
      el('td', {}, el('div', { class: 'row-actions' },
        el('button', { type: 'button', class: 'btn small', onclick: () => editScript(s) }, admin ? 'Open' : 'View'),
        admin ? el('button', { type: 'button', class: 'btn small danger', onclick: async () => {
          if (!window.confirm(`Delete the script "${s.name}"?`)) return;
          await api(`scripts/${s.id}`, { method: 'DELETE' });
          if (editingScript?.id === s.id) newScript();
          loadScripts();
        } }, 'Delete') : null)))));
    $('no-scripts').hidden = state.scripts.length > 0;
    pcCheckboxes('sf-pcs');
  }

  function editScript(s) {
    editingScript = s;
    $('sf-title').textContent = s.name;
    $('sf-name').value = s.name;
    $('sf-desc').value = s.description ?? '';
    $('sf-timeout').value = s.timeoutSeconds;
    $('sf-body').value = s.body;
    $('script-form').scrollIntoView({ behavior: 'smooth', block: 'start' });
  }

  function newScript() {
    editingScript = null;
    $('sf-title').textContent = 'New script';
    for (const id of ['sf-name', 'sf-desc', 'sf-body']) $(id).value = '';
    $('sf-timeout').value = 300;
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
    if (saved) { editingScript = saved; $('sf-title').textContent = saved.name; }
    $('sf-saved').hidden = false;
    setTimeout(() => { $('sf-saved').hidden = true; }, 2500);
  });

  $('script-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const deviceIds = chosenDevices('sf-pcs');
    if (deviceIds && deviceIds.length === 0) { showNotice('Pick at least one PC.'); return; }
    const count = deviceIds ? deviceIds.length : state.devices.filter((d) => !d.revoked).length;
    const name = $('sf-name').value.trim() || 'Quick script';
    if (!window.confirm(`Run "${name}" as SYSTEM on ${count} PC${count === 1 ? '' : 's'}?`)) return;
    const r = await api('scripts/run', { method: 'POST', body: JSON.stringify({ name, body: $('sf-body').value, timeoutSeconds: Number($('sf-timeout').value), deviceIds }) });
    showScriptResults(name, r.jobs);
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
          status.textContent = c.status === 'done' ? `Finished · ${c.result}` : `Failed · ${c.result ?? ''}`;
          out.textContent = c.output || '(no output)';
          out.hidden = false;
        }
      }, 65 * 60 * 1000).catch(() => {});
      return row;
    }));
    $('script-results-card').scrollIntoView({ behavior: 'smooth', block: 'start' });
  }

  // ---------- Messages and restarts ----------

  function fillTargets() {
    for (const id of ['msg-targets', 'restart-targets']) {
      const active = state.devices.filter((d) => !d.revoked);
      $(id).replaceChildren(
        el('label', {}, el('input', { type: 'checkbox', value: 'all', checked: 'checked', 'data-all': '1' }), `All devices (${active.length})`),
        ...active.map((d) => el('label', {}, el('input', { type: 'checkbox', value: d.id }), d.hostname)));
    }
  }

  function chosenDevices(containerId) {
    const boxes = [...$(containerId).querySelectorAll('input[type=checkbox]')];
    if (boxes.find((b) => b.dataset.all)?.checked) return null;   // all
    return boxes.filter((b) => b.checked && !b.dataset.all).map((b) => b.value);
  }

  $('message-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const deviceIds = chosenDevices('msg-targets');
    if (deviceIds && deviceIds.length === 0) { showNotice('Pick at least one PC.'); return; }
    const r = await api('commands/broadcast', { method: 'POST', body: JSON.stringify({
      kind: 'notify', title: $('msg-title').value.trim() || null, message: $('msg-body').value.trim(), deviceIds }) });
    $('msg-sent').textContent = `Sent to ${r.devices} PC${r.devices === 1 ? '' : 's'}`;
    $('msg-sent').hidden = false;
    $('msg-body').value = '';
    setTimeout(() => { $('msg-sent').hidden = true; }, 4000);
  });

  $('restart-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const deviceIds = chosenDevices('restart-targets');
    if (deviceIds && deviceIds.length === 0) { showNotice('Pick at least one PC.'); return; }
    const r = await api('commands/broadcast', { method: 'POST', body: JSON.stringify({
      kind: 'restart.request', deadlineMinutes: Number($('restart-within').value), message: $('restart-reason').value.trim() || null, deviceIds }) });
    $('restart-sent').textContent = `Restart requested on ${r.devices} PC${r.devices === 1 ? '' : 's'}`;
    $('restart-sent').hidden = false;
    setTimeout(() => { $('restart-sent').hidden = true; }, 4000);
  });

  // ---------- Device details ----------

  async function sendCommand(id, body, doneText) {
    await api(`devices/${id}/commands`, { method: 'POST', body: JSON.stringify(body) });
    showNotice(doneText);
    openDevice(id);
  }

  const jobNames = {
    'inventory.scan': 'Scan inventory', 'updates.scan': 'Look for updates', 'apps.upgrade': 'Install app updates',
    'windows.install': 'Install Windows updates', 'notify': 'Message', 'restart.request': 'Restart request',
  };

  // ---------- Remote screen ----------

  let remote = null;

  async function openRemote(d, viewOnly) {
    if (remote) return;
    const r = await api(`devices/${d.id}/remote`, { method: 'POST', body: JSON.stringify({ viewOnly }) });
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
    $('rv-log').replaceChildren();
    $('remote-dialog').showModal();

    const ws = new WebSocket(`wss://${location.host}/api/admin/remote/${r.sessionId}`);
    ws.binaryType = 'arraybuffer';
    let screen = null;
    let drawing = Promise.resolve();
    remote = { ws, viewOnly };

    const send = (m) => { if (ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify(m)); };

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
        if (m.t === 'hello') {
          screen = m;
          canvas.width = m.w;
          canvas.height = m.h;
          status(m.viewOnly ? 'Connected (view only)' : 'Connected. Click the picture to control the PC.');
          const monitors = m.monitors ?? [];
          if (monitors.length > 1) {
            $('rv-monitor').replaceChildren(
              ...monitors.map((mon, i) => el('option', { value: i }, `Screen ${i + 1}${mon.primary ? ' (main)' : ''} · ${mon.w}×${mon.h}`)),
              el('option', { value: -1 }, 'All screens'));
            $('rv-monitor').value = String(m.m);
            $('rv-monitor').hidden = false;
          }
          chatNote(`Connected to ${d.hostname}.`);
          canvas.focus();
        }
        if (m.t === 'size') {
          canvas.width = m.w;
          canvas.height = m.h;
          ctx.fillStyle = '#05090F';
          ctx.fillRect(0, 0, m.w, m.h);
          screen = { ...screen, w: m.w, h: m.h };
        }
        if (m.t === 'chat') chatLine(`${d.hostname}`, m.s, false);
        if (m.t === 'clip') gotClipboard(m.s);
        if (m.t === 'filedone') fileDone(m.id, true, `Saved on the PC as Downloads\\DeviceHaven\\${m.name}`);
        if (m.t === 'fileerror') fileDone(m.id, false, m.message);
        return;
      }
      const data = e.data;
      drawing = drawing.then(() => drawTile(data)).catch(() => {});   // in order
    };
    ws.onclose = (e) => {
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
      mousemove: (e) => { if (viewOnly || !screen) return; const now = performance.now(); if (now - lastMove < 30) return; lastMove = now; send({ t: 'm', ...at(e) }); },
      mousedown: (e) => { if (viewOnly || !screen) return; canvas.focus(); e.preventDefault(); send({ t: 'b', b: e.button, d: true, ...at(e) }); },
      mouseup: (e) => { if (viewOnly || !screen) return; e.preventDefault(); send({ t: 'b', b: e.button, d: false, ...at(e) }); },
      contextmenu: (e) => e.preventDefault(),
      wheel: (e) => { if (viewOnly || !screen) return; e.preventDefault(); send({ t: 'w', d: Math.sign(e.deltaY) * 120 }); },
      keydown: (e) => { if (viewOnly || !screen) return; e.preventDefault(); send({ t: 'k', c: e.code, d: true }); },
      keyup: (e) => { if (viewOnly || !screen) return; e.preventDefault(); send({ t: 'k', c: e.code, d: false }); },
    };
    for (const [name, fn] of Object.entries(handlers)) canvas.addEventListener(name, fn, name === 'wheel' ? { passive: false } : undefined);
    remote.cleanup = () => { for (const [name, fn] of Object.entries(handlers)) canvas.removeEventListener(name, fn); };
    remote.send = send;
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
    chatNote('Your clipboard text is now on the PC\'s clipboard. Press Ctrl+V there to paste it.');
    $('rv-canvas').focus();
  });

  $('rv-copy').addEventListener('click', () => { remote?.send({ t: 'clipget' }); });
  $('rv-cad').addEventListener('click', () => { remote?.send({ t: 'cad' }); $('rv-canvas').focus(); });

  async function gotClipboard(text) {
    if (!text) { chatNote('The PC\'s clipboard has no text.'); return; }
    try {
      await navigator.clipboard.writeText(text);
      chatNote(`Copied ${text.length.toLocaleString()} characters from the PC's clipboard to yours.`);
    } catch {
      chatNote('Your browser blocked the copy. Here is the PC\'s clipboard text:');
      chatLine('PC clipboard', text, false);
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
  $('rv-fit').addEventListener('change', () => $('rv-stage').classList.toggle('fit', $('rv-fit').checked));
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
      ? el('div', { class: 'callout warn' }, 'This PC was installed with ALLOWSCRIPTS=0, so it refuses scripts and remote tools. App installs still work.')
      : el('p', { class: 'muted small' }, d.live ? 'Live: answers within seconds.' : `Answers at its next check-in (within ${state.settings.checkInSeconds} s), or within seconds once its live connection is up.`);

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
            if (!window.confirm(`Stop ${p.name} (${p.pid}) on ${d.hostname}? Unsaved work in it will be lost.`)) return;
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

    const logSelect = el('select', { class: 'group-select', 'aria-label': 'Event log' },
      ...['System', 'Application', 'Setup', 'Microsoft-Windows-Windows Defender/Operational', 'Microsoft-Windows-WindowsUpdateClient/Operational']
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
    Promise.all([api('catalog'), api('scripts')]).then(([cat, scripts]) => {
      appSelect.append(...cat.apps.map((a) => el('option', { value: a.id }, a.name)));
      scriptSelect.append(...scripts.map((s) => el('option', { value: s.id }, s.name)));
    }).catch(() => {});
    const appJob = async (uninstall) => {
      if (!appSelect.value) { showNotice('Choose an app first (add apps on the Apps page).'); return; }
      await api('catalog/jobs', { method: 'POST', body: JSON.stringify({ appIds: [appSelect.value], deviceIds: [d.id], uninstall }) });
      showNotice(`${uninstall ? 'Removing' : 'Installing'} ${appSelect.selectedOptions[0].textContent} on ${d.hostname}.`);
    };
    const runScript = async () => {
      if (!scriptSelect.value) { showNotice('Choose a saved script first (write them on the Scripts page).'); return; }
      const name = scriptSelect.selectedOptions[0].textContent;
      if (!window.confirm(`Run "${name}" as SYSTEM on ${d.hostname}?`)) return;
      out.replaceChildren(el('p', { class: 'muted' }, `Running ${name} on ${d.hostname}…`));
      const r = await api('scripts/run', { method: 'POST', body: JSON.stringify({ scriptId: Number(scriptSelect.value), deviceIds: [d.id] }) });
      const c = await waitForCommand(r.jobs[0].commandId, null, 65 * 60 * 1000);
      out.replaceChildren(el('p', {}, el('span', { class: `pill ${c.status === 'done' ? 'approved' : 'failed'}` }, `${name} · ${c.result ?? c.status}`)),
        el('pre', { class: 'output' }, c.output || '(no output)'));
    };

    return [
      el('h3', {}, 'Remote tools'),
      note,
      el('div', { class: 'tools-bar' },
        el('button', { type: 'button', class: 'btn small', disabled: blocked ? '' : null, onclick: processes }, 'Processes'),
        el('button', { type: 'button', class: 'btn small', disabled: blocked ? '' : null, onclick: services }, 'Services'),
        logSelect,
        el('button', { type: 'button', class: 'btn small', disabled: blocked ? '' : null, onclick: events }, 'Event log')),
      el('div', { class: 'tools-bar' }, appSelect,
        el('button', { type: 'button', class: 'btn small', onclick: () => appJob(false) }, 'Install'),
        el('button', { type: 'button', class: 'btn small', onclick: () => appJob(true) }, 'Remove'),
        scriptSelect,
        el('button', { type: 'button', class: 'btn small', disabled: blocked ? '' : null, onclick: runScript }, 'Run script')),
      out,
    ];
  }

  async function openDevice(id) {
    const [detail, upd, jobs] = await Promise.all([api(`devices/${id}`), api(`devices/${id}/updates`), api(`devices/${id}/commands`)]);
    const d = detail.device;
    const inv = detail.inventory;
    $('d-name').textContent = d.hostname;
    const fact = (label, value) => el('div', {}, el('span', {}, label), value ?? '–');
    const parts = [
      el('div', { class: 'facts' },
        fact('Status', isOnline(d) ? 'Online' : 'Offline'),
        fact('Last seen', ago(d.lastSeen)),
        fact('Enrolled', new Date(d.enrolledAt).toLocaleString()),
        fact('Agent version', d.agentVersion),
        fact('Operating system', inv ? `${inv.osName} ${inv.osBuild ?? ''}` : d.osName),
        fact('Manufacturer', inv?.manufacturer),
        fact('Model', inv?.model),
        fact('Serial number', inv?.serialNumber),
        fact('Processor', inv ? `${inv.cpuName ?? 'Unknown'} (${inv.cpuCores} threads)` : null),
        fact('Memory', inv ? bytes(inv.totalMemoryBytes) : null),
        fact('Signed-in user', inv?.loggedOnUser),
        fact('Virus protection', inv?.defenderRealTimeOn == null ? 'Unknown or another product' : inv.defenderRealTimeOn ? 'Defender on' : 'Defender real-time protection OFF'),
        fact('IP address', d.primaryIp ?? inv?.primaryIpv4),
        fact('Connected from', d.lastIp),
        fact('Inventory updated', detail.inventoryAt ? ago(detail.inventoryAt) : 'Not yet')),
    ];
    // Actions
    const msgInput = el('input', { type: 'text', maxlength: '500', placeholder: 'Message to show on this PC' });
    const restartSelect = el('select', {}, ...[['30', '30 minutes'], ['120', '2 hours'], ['240', '4 hours'], ['1440', '24 hours']]
      .map(([v, t]) => el('option', v === '240' ? { value: v, selected: 'selected' } : { value: v }, t)));
    const groupSelect = el('select', { class: 'group-select', 'aria-label': 'Group' },
      ...state.groups.map((g) => el('option', g.id === d.groupId ? { value: g.id, selected: 'selected' } : { value: g.id }, g.name)));
    if (state.me?.role !== 'admin') groupSelect.disabled = true;
    const groupNote = el('span', { class: 'muted small' });
    const describeGroup = (groupId) => {
      const g = state.groups.find((x) => x.id === groupId);
      groupNote.textContent = g ? describePolicy(g) : '';
    };
    describeGroup(d.groupId);
    groupSelect.addEventListener('change', async () => {
      const groupId = Number(groupSelect.value);
      await api(`devices/${id}/group`, { method: 'PUT', body: JSON.stringify({ groupId }) });
      describeGroup(groupId);
      showNotice(`${d.hostname} is now in ${groupSelect.selectedOptions[0].textContent}. Its rules apply from its next check-in.`);
      loadDevices();
    });
    parts.push(el('div', { class: 'inline-form' }, el('span', {}, 'Group'), groupSelect, groupNote));
    parts.push(el('div', { class: 'actions' },
      state.me?.role === 'admin' ? el('button', { type: 'button', class: 'btn small primary', onclick: () => openRemote(d, false) }, 'Remote screen') : null,
      state.me?.role === 'admin' ? el('button', { type: 'button', class: 'btn small', onclick: () => openRemote(d, true) }, 'View only') : null,
      state.me?.role === 'admin' && !isOnline(d) ? el('button', { type: 'button', class: 'btn small', onclick: async () => {
        const r = await api(`devices/${id}/wake`, { method: 'POST' });
        showNotice(r.message);
      } }, 'Wake up') : null,
      outdated(d) && state.me?.role === 'admin' ? el('button', { type: 'button', class: 'btn small primary', onclick: async () => {
        await api(`devices/${id}/update-agent`, { method: 'POST' });
        showNotice(`${d.hostname} will update its agent to ${state.agentUpdates.available.version} at its next check-in.`);
      } }, `Update agent to ${state.agentUpdates.available.version}`) : null,
      el('button', { type: 'button', class: 'btn small', onclick: async () => {
        await api(`devices/${id}/commands`, { method: 'POST', body: JSON.stringify({ kind: 'inventory.scan' }) });
        sendCommand(id, { kind: 'updates.scan' }, `${d.hostname} will rescan at its next check-in (within ${state.settings.checkInSeconds} seconds).`);
      } }, 'Scan now'),
    ));
    parts.push(el('div', { class: 'inline-form' }, msgInput,
      el('button', { type: 'button', class: 'btn small', onclick: () => {
        if (!msgInput.value.trim()) return;
        sendCommand(id, { kind: 'notify', message: msgInput.value.trim() }, `Message sent to ${d.hostname}.`);
      } }, 'Send message')));
    parts.push(el('div', { class: 'inline-form' }, el('span', {}, 'Restart within'), restartSelect,
      el('button', { type: 'button', class: 'btn small', onclick: () =>
        sendCommand(id, { kind: 'restart.request', deadlineMinutes: Number(restartSelect.value) }, `Restart requested on ${d.hostname}.`) }, 'Request restart')));

    // Security: score, BitLocker keys, admin password
    parts.push(await deviceSecurity(d));

    // Remote tools
    if (state.me?.role === 'admin') parts.push(...remoteTools(d));

    // Updates
    parts.push(el('h3', {}, `Updates waiting (${upd.updates.length})`));
    if (upd.rebootPending) parts.push(el('div', { class: 'callout warn' }, 'Windows says this PC needs a restart to finish installing updates.'));
    if (upd.error) parts.push(el('div', { class: 'callout warn' }, upd.error));
    parts.push(el('p', { class: 'muted small' }, upd.scannedAt ? `Last checked ${ago(upd.scannedAt)}` : 'Not checked yet. Choose Scan now.'));
    if (upd.updates.length) {
      const waiting = upd.updates.filter((u) => u.approvalStatus !== 'approved');
      if (waiting.length > 1) parts.push(el('div', {}, el('button', { type: 'button', class: 'btn small primary', onclick: async () => {
        await approve(waiting.map((u) => ({ kind: u.kind, key: u.key, deviceIds: [id] })));
        openDevice(id);
      } }, `Approve all ${waiting.length}`)));
      parts.push(el('div', { class: 'table-wrap' }, el('table', {},
        el('thead', {}, el('tr', {}, el('th', {}, 'Update'), el('th', {}, 'Type'), el('th', {}, 'Details'), el('th', {}, 'Status'), el('th', {}, ''))),
        el('tbody', {}, ...upd.updates.map((u) => el('tr', {},
          el('td', { class: 'name' }, u.title),
          el('td', {}, u.kind === 'app' ? 'App' : 'Windows'),
          el('td', {}, u.kind === 'app' ? `${u.currentVersion ?? '?'} → ${u.availableVersion ?? '?'}` : [u.kb, u.severity].filter(Boolean).join(' · ') || '–'),
          el('td', {}, u.approvalStatus === 'approved' ? el('span', { class: 'pill approved' }, 'Approved')
            : u.approvalStatus === 'failed' ? el('span', { class: 'pill failed', title: u.approvalMessage ?? '' }, 'Failed') : el('span', { class: 'pill' }, 'Waiting')),
          el('td', {}, u.approvalStatus === 'approved' ? '' : el('button', { type: 'button', class: 'btn small', onclick: async () => {
            await approve([{ kind: u.kind, key: u.key, deviceIds: [id] }]);
            openDevice(id);
          } }, 'Approve'))))))));
    }

    if (inv) {
      parts.push(el('h3', {}, 'Disks'));
      parts.push(el('div', { class: 'table-wrap' }, el('table', {},
        el('thead', {}, el('tr', {}, el('th', {}, 'Drive'), el('th', {}, 'Size'), el('th', {}, 'Free'), el('th', {}, 'BitLocker'))),
        el('tbody', {}, ...inv.disks.map((k) => el('tr', {},
          el('td', {}, k.name), el('td', {}, bytes(k.sizeBytes)), el('td', {}, bytes(k.freeBytes)),
          el('td', {}, k.bitLockerOn == null ? 'Unknown' : k.bitLockerOn ? 'On' : 'Off')))))));
      if (inv.drives?.length) {
        parts.push(el('h3', {}, 'Drive health'));
        parts.push(el('div', { class: 'table-wrap' }, el('table', {},
          el('thead', {}, el('tr', {}, el('th', {}, 'Drive'), el('th', {}, 'Type'), el('th', {}, 'Size'), el('th', {}, 'Health'), el('th', {}, 'Wear'), el('th', {}, 'Read errors'))),
          el('tbody', {}, ...inv.drives.map((x) => el('tr', {},
            el('td', {}, x.name), el('td', {}, [x.mediaType, x.busType].filter(Boolean).join(' · ') || '–'), el('td', {}, bytes(x.sizeBytes)),
            el('td', { class: x.health === 'Healthy' ? '' : x.health === 'Unknown' ? '' : 'bad-cell' }, x.health),
            el('td', { class: x.wearPercent >= 90 ? 'bad-cell' : '' }, x.wearPercent == null ? '–' : `${x.wearPercent}%`),
            el('td', { class: x.readErrors > 0 ? 'bad-cell' : '' }, x.readErrors ?? '–')))))));
      }
      if (inv.batteries?.length) {
        parts.push(el('h3', {}, 'Battery'));
        parts.push(el('div', { class: 'table-wrap' }, el('table', {},
          el('thead', {}, el('tr', {}, el('th', {}, 'Battery'), el('th', {}, 'Health'), el('th', {}, 'Holds now'), el('th', {}, 'When new'), el('th', {}, 'Charge cycles'))),
          el('tbody', {}, ...inv.batteries.map((b) => el('tr', {},
            el('td', {}, b.name),
            el('td', { class: b.healthPercent != null && b.healthPercent < 60 ? 'bad-cell' : '' }, b.healthPercent == null ? 'Unknown' : `${b.healthPercent}%`),
            el('td', {}, b.fullChargeCapacityMwh ? `${(b.fullChargeCapacityMwh / 1000).toFixed(1)} Wh` : '–'),
            el('td', {}, b.designCapacityMwh ? `${(b.designCapacityMwh / 1000).toFixed(1)} Wh` : '–'),
            el('td', {}, b.cycleCount ?? '–')))))));
      }
      if (inv.networks?.length) {
        parts.push(el('h3', {}, 'Network'));
        parts.push(el('div', { class: 'table-wrap' }, el('table', {},
          el('thead', {}, el('tr', {}, el('th', {}, 'Adapter'), el('th', {}, 'Type'), el('th', {}, 'IPv4'), el('th', {}, 'Gateway'), el('th', {}, 'MAC address'), el('th', {}, 'Speed'))),
          el('tbody', {}, ...inv.networks.map((n) => el('tr', {},
            el('td', {}, n.name), el('td', {}, n.type), el('td', {}, n.ipv4?.join(', ') || '–'),
            el('td', {}, n.gateway ?? '–'), el('td', {}, n.macAddress ?? '–'),
            el('td', {}, n.speedMbps ? (n.speedMbps >= 1000 ? `${n.speedMbps / 1000} Gbps` : `${n.speedMbps} Mbps`) : '–')))))));
      }
      parts.push(el('h3', {}, `Installed programs (${inv.apps.length})`));
      parts.push(el('div', { class: 'table-wrap' }, el('table', {},
        el('thead', {}, el('tr', {}, el('th', {}, 'Name'), el('th', {}, 'Version'), el('th', {}, 'Publisher'))),
        el('tbody', {}, ...inv.apps.map((a) => el('tr', {},
          el('td', {}, a.name), el('td', {}, a.version ?? '–'), el('td', {}, a.publisher ?? '–')))))));
    }
    if (jobs.length) {
      parts.push(el('h3', {}, 'Recent jobs'));
      parts.push(el('div', { class: 'table-wrap' }, el('table', {},
        el('thead', {}, el('tr', {}, el('th', {}, 'When'), el('th', {}, 'Job'), el('th', {}, 'Status'), el('th', {}, 'Result'))),
        el('tbody', {}, ...jobs.slice(0, 15).map((j) => el('tr', {},
          el('td', {}, ago(j.createdAt)), el('td', {}, jobNames[j.kind] ?? j.kind),
          el('td', {}, { pending: 'Waiting for check-in', sent: 'Running', done: 'Done', failed: 'Failed' }[j.status] ?? j.status),
          el('td', {}, j.result ?? '')))))));
    }
    parts.push(el('div', {}, el('button', { type: 'button', class: 'btn danger', onclick: () => removeDevice(d) }, 'Remove device')));
    $('d-body').replaceChildren(...parts);
    $('device-dialog').showModal();
  }

  async function removeDevice(d) {
    if (!window.confirm(`Remove ${d.hostname}? It will no longer be able to check in. To add it back, reinstall the agent with a new code.`)) return;
    await api(`devices/${d.id}`, { method: 'DELETE' });
    $('device-dialog').close();
    loadDevices();
  }

  $('d-close').addEventListener('click', () => $('device-dialog').close());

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
    $('r-no-internet').hidden = !!r.internetInstallCommand;
    $('code-result').hidden = false;
  });

  $('copy-cmd-net').addEventListener('click', async () => {
    try {
      await navigator.clipboard.writeText($('r-cmd-net').textContent);
      $('copy-cmd-net').textContent = 'Copied';
      setTimeout(() => { $('copy-cmd-net').textContent = 'Copy command'; }, 2000);
    } catch { /* clipboard blocked */ }
  });

  async function loadAgentUpdates() {
    const u = state.agentUpdates = await api('agent-updates');
    $('au-version').textContent = u.available ? `Agent ${u.available.version}` : 'None (this server carries no agent installer)';
    $('au-outdated').textContent = u.available ? `${u.outdated} of ${u.total}` : '–';
    document.querySelectorAll('input[name=au-mode]').forEach((r) => { r.checked = r.value === u.mode; r.disabled = state.me?.role !== 'admin'; });
  }

  $('agent-update-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const mode = document.querySelector('input[name=au-mode]:checked')?.value;
    if (!mode) return;
    await api('agent-updates', { method: 'PUT', body: JSON.stringify({ mode }) });
    $('au-saved').hidden = false;
    setTimeout(() => { $('au-saved').hidden = true; }, 3000);
    loadAgentUpdates();
  });

  $('address-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const r = await api('server/internet-address', { method: 'PUT', body: JSON.stringify({ url: $('sa-internet').value.trim() || null }) });
    $('sa-internet').value = r.internetUrl ?? '';
    state.server = await api('server');
    $('sa-saved').hidden = false;
    setTimeout(() => { $('sa-saved').hidden = true; }, 4000);
  });

  $('copy-cmd').addEventListener('click', async () => {
    try {
      await navigator.clipboard.writeText($('r-cmd').textContent);
      $('copy-cmd').textContent = 'Copied';
      setTimeout(() => { $('copy-cmd').textContent = 'Copy command'; }, 2000);
    } catch { /* clipboard blocked; the text can still be selected */ }
  });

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
      $('sa-home').textContent = state.server.serverUrl;
      $('sa-port').textContent = state.server.agentPort ? String(state.server.agentPort) : 'Off';
      $('sa-console').textContent = state.server.consoleNetworks === 'anywhere' ? 'Anywhere' : 'Your home network, Tailscale and VPN only';
      $('sa-internet').value = state.server.internetUrl ?? '';
      $('sa-internet').disabled = state.me?.role !== 'admin';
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
    $('settings-saved').hidden = false;
    setTimeout(() => { $('settings-saved').hidden = true; }, 2500);
  });

  // ---------- Audit ----------

  async function loadAudit() {
    const entries = await api('audit?take=200');
    $('audit').replaceChildren(...entries.map((a) => el('tr', {},
      el('td', {}, new Date(a.at).toLocaleString()), el('td', {}, a.actor), el('td', {}, a.action),
      el('td', {}, a.target ?? ''), el('td', {}, a.detail ?? ''))));
    if (state.server) {
      $('i-url').textContent = state.server.serverUrl;
      $('i-fp').textContent = state.server.fingerprint;
    }
  }

  // ---------- Theme ----------

  // ---------- Security score ----------

  const scoreClass = (n) => (n == null ? 'muted' : n >= 80 ? 'ok' : n >= 60 ? 'warn' : 'bad');
  const policyText = { none: '–', waiting: 'Waiting for the PC', errors: 'Some failed', applied: 'Applied' };

  async function loadSecurity() {
    const r = await api('security');
    const failing = r.devices.filter((d) => d.score != null && d.score < 60).length;
    $('sec-stats').replaceChildren(
      el('div', { class: 'card stat' }, el('div', { class: 'label' }, 'Average score'), el('div', { class: `value ${scoreClass(r.average)}` }, r.average != null ? `${r.average}` : '–'), el('div', { class: 'note' }, 'out of 100')),
      el('div', { class: 'card stat' }, el('div', { class: 'label' }, 'PCs'), el('div', { class: 'value' }, String(r.devices.length))),
      el('div', { class: 'card stat' }, el('div', { class: 'label' }, 'Below 60'), el('div', { class: `value ${failing ? 'bad' : ''}` }, String(failing)), el('div', { class: 'note' }, failing ? 'Fix these first' : '')));
    $('sec-checks').replaceChildren(...r.checks.map((c) => el('tr', {},
      el('td', {}, c.title),
      el('td', { class: c.passed && !c.failed ? 'ok' : '' }, `${c.passed}`),
      el('td', { class: c.failed ? 'bad-cell' : '' }, `${c.failed}${c.unknown ? ` (${c.unknown} unknown)` : ''}`),
      el('td', { class: 'muted small' }, c.fix))));
    $('sec-devices').replaceChildren(...[...r.devices].sort((a, b) => (a.score ?? 101) - (b.score ?? 101)).map((d) => el('tr', {},
      el('td', {}, el('a', { href: '#', onclick: (e) => { e.preventDefault(); openDevice(d.id); } }, d.hostname)),
      el('td', {}, d.group),
      el('td', { class: `${scoreClass(d.score)}` }, d.score == null ? el('span', { title: 'This PC hasn\'t reported enough yet (it may need the newer agent).' }, 'Not reported') : el('strong', {}, String(d.score))),
      el('td', {}, policyText[d.policy] ?? d.policy),
      el('td', { class: 'muted small' }, d.failing.join(', ') || 'Nothing'))));
  }

  $('key-find').addEventListener('submit', async (e) => {
    e.preventDefault();
    const found = await api(`recovery-keys?id=${encodeURIComponent($('key-id').value.trim())}`);
    $('key-results').replaceChildren(found.length === 0 ? el('p', { class: 'muted' }, 'No saved key starts with that.')
      : el('div', { class: 'table-wrap' }, el('table', {}, el('tbody', {}, ...found.map((k) => {
        const out = el('code', {}, '');
        return el('tr', {},
          el('td', {}, k.hostname, el('div', { class: 'muted small' }, `${k.volume} · ${k.protectorId}${k.removedAt ? ' · replaced' : ''}`)),
          el('td', {}, out),
          el('td', {}, state.me?.role === 'admin' ? el('button', { class: 'btn small', type: 'button', onclick: async () => { out.textContent = (await revealKey(k.deviceId, k.protectorId)) ?? ''; } }, 'Show key') : null));
      })))));
  });

  async function revealKey(deviceId, protectorId) {
    const r = await api(`devices/${deviceId}/recovery-keys/${encodeURIComponent(protectorId)}/reveal`, { method: 'POST' });
    return r.password;
  }

  /** The Security part of a PC's page. */
  async function deviceSecurity(d) {
    const box = el('div', { class: 'd-section' }, el('h3', {}, 'Security'), el('p', { class: 'muted small' }, 'Loading…'));
    (async () => {
      const r = await api(`devices/${d.id}/security`);
      const admin = state.me?.role === 'admin';
      const parts = [el('h3', {}, `Security score: `, el('span', { class: scoreClass(r.score) }, r.score == null ? 'not reported yet' : `${r.score}/100`))];
      parts.push(el('ul', { class: 'checklist' }, ...r.checks.filter((c) => c.passed !== null).map((c) =>
        el('li', { class: c.passed ? 'ok' : 'bad', title: c.passed ? '' : c.fix }, `${c.passed ? '✓' : '✗'} ${c.title}`, c.passed ? null : el('small', { class: 'muted' }, ` · ${c.fix}`)))));
      if (r.policy.settings + r.policy.registry > 0) {
        const res = r.policy.result;
        parts.push(el('p', { class: 'small' }, `Group settings: ${policyText[r.policy.state] ?? r.policy.state}`,
          res ? ` (${res.applied} applied${res.failed ? `, ${res.failed} failed` : ''}, checked ${ago(res.at)})` : '',
          res?.errors?.length ? el('small', { class: 'bad', title: res.errors.join('\n') }, ' · see errors') : null));
      }
      // BitLocker recovery keys
      const keys = r.recoveryKeys;
      parts.push(el('h4', {}, 'BitLocker recovery keys'), keys.length === 0
        ? el('p', { class: 'muted small' }, 'None saved. The PC sends its keys with its inventory if BitLocker is on.')
        : el('table', { class: 'compact' }, el('tbody', {}, ...keys.map((k) => {
          const out = el('code', {}, '');
          return el('tr', {},
            el('td', {}, k.volume),
            el('td', { class: 'small' }, k.protectorId, k.removedAt ? el('span', { class: 'pill' }, 'Replaced') : null),
            el('td', {}, out),
            el('td', {}, admin ? el('button', { class: 'btn small', type: 'button', onclick: async () => { out.textContent = await revealKey(d.id, k.protectorId); } }, 'Show') : null));
        }))));
      // Managed admin password
      const ap = r.adminPassword;
      parts.push(el('h4', {}, 'Local admin password'));
      if (!ap.enabled && ap.history.length === 0) parts.push(el('p', { class: 'muted small' }, 'Not managed. Turn it on in this PC\'s group.'));
      else {
        const current = ap.history.find((h) => h.state === 'current');
        const last = ap.history[0];
        const out = el('code', {}, '');
        parts.push(el('p', { class: 'small' },
          current ? `${current.account}, set ${ago(current.appliedAt)}` : 'No password set yet.',
          last && last.state === 'requested' ? ' · a new one is on its way' : '',
          last && last.state === 'failed' ? el('span', { class: 'bad' }, ` · last change failed: ${last.message ?? ''}`) : null));
        if (admin) parts.push(el('div', { class: 'row-actions' },
          current ? el('button', { class: 'btn small', type: 'button', onclick: async () => {
            const p = await api(`devices/${d.id}/admin-password/reveal`, { method: 'POST' });
            out.textContent = p.password;
            showNotice(`Shown. It changes again in ${p.changesInHours} hours.`);
          } }, 'Show password') : null,
          ap.enabled ? el('button', { class: 'btn small', type: 'button', onclick: async () => {
            await api(`devices/${d.id}/admin-password/rotate`, { method: 'POST' });
            showNotice('A new password is on its way to the PC.');
          } }, 'Change now') : null, out));
      }
      box.replaceChildren(...parts);
    })().catch((err) => box.replaceChildren(el('h3', {}, 'Security'), el('p', { class: 'muted small' }, err.message)));
    return box;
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
    $('bs-files').replaceChildren(...(r.files.length ? r.files.map((f) => el('tr', {},
      el('td', {}, f.name), el('td', {}, bytes(f.sizeBytes)), el('td', {}, ago(f.createdAt)),
      el('td', {}, el('a', { class: 'btn small', href: `/api/admin/backup/files/${encodeURIComponent(f.name)}`, download: f.name }, 'Download'))))
      : [el('tr', {}, el('td', { colspan: 4, class: 'muted' }, 'None yet.'))]));
  }

  $('backup-now').addEventListener('submit', async (e) => {
    e.preventDefault();
    const res = await fetch('/api/admin/backup', {
      method: 'POST', credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', 'X-DeviceHaven': '1' },
      body: JSON.stringify({ password: $('bk-password').value, includePackages: $('bk-packages').checked }),
    });
    if (!res.ok) { showNotice((await res.json().catch(() => ({}))).message ?? 'The backup failed.'); return; }
    const name = /filename="?([^";]+)/.exec(res.headers.get('Content-Disposition') ?? '')?.[1] ?? 'DeviceHaven.dhbackup';
    const url = URL.createObjectURL(await res.blob());
    el('a', { href: url, download: name }).click();
    setTimeout(() => URL.revokeObjectURL(url), 10000);
    $('bk-password').value = '';
    showNotice('Backup downloaded. Keep the password safe: it can\'t be recovered.');
  });

  $('backup-schedule').addEventListener('submit', async (e) => {
    e.preventDefault();
    await api('backup/schedule', { method: 'PUT', body: JSON.stringify({
      enabled: $('bs-on').checked, folder: $('bs-folder').value.trim() || null, hour: Number($('bs-hour').value),
      keep: Number($('bs-keep').value), includePackages: $('bs-packages').checked, password: $('bs-password').value || null,
    }) });
    $('bs-saved').hidden = false;
    setTimeout(() => { $('bs-saved').hidden = true; }, 3000);
    await loadBackup();
  });

  $('bs-run').addEventListener('click', async () => {
    $('bs-run').disabled = true;
    try { await api('backup/run', { method: 'POST' }); showNotice('Backup saved.'); await loadBackup(); }
    finally { $('bs-run').disabled = false; }
  });

  $('backup-restore').addEventListener('submit', (e) => {
    e.preventDefault();
    const file = $('rs-file').files[0];
    if (!file) return;
    if (!confirm(`Replace everything on this server with ${file.name}? The server restarts to finish.`)) return;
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
      if (xhr.status !== 200) { showNotice(body.message ?? 'The restore failed.'); return; }
      showNotice(`Restoring the backup from ${body.machine} (${new Date(body.createdAt).toLocaleString()}). The server is restarting; this page reloads in a minute.`, true);
      setTimeout(() => location.reload(), 60000);
    };
    xhr.onerror = () => { $('rs-progress').hidden = true; showNotice('The upload failed.'); };
    xhr.send(file);
  });

  function applyTheme(dark) {
    document.documentElement.classList.toggle('dark', dark);
    $('theme').setAttribute('aria-label', dark ? 'Switch to light mode' : 'Switch to dark mode');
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

  async function authCall(path, body) {
    const res = await fetch(`/api/auth/${path}`, {
      method: body === undefined ? 'GET' : 'POST',
      headers: { 'Content-Type': 'application/json', 'X-DeviceHaven': '1' },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
    let data = null;
    try { data = await res.json(); } catch { /* empty */ }
    if (!res.ok) throw new Error(data?.message || `Something went wrong (${res.status})`);
    return data;
  }

  const authForms = ['f-setup', 'f-login', 'f-code', 'f-enroll'];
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
    if (status.setupRequired) {
      $('su-code-wrap').hidden = status.setupAllowedHere;
      $('su-code').required = !status.setupAllowedHere;
      authShow('f-setup');
      return;
    }
    if (status.stage === 'code') { authShow('f-code'); return; }
    if (status.stage === 'enroll') { await showEnroll(); return; }
    if (status.stage === 'done') { await enterConsole(); return; }
    authShow('f-login');
  }

  async function showEnroll() {
    try {
      const setup = await authCall('mfa/setup');
      $('en-qr').src = setup.qrPng;
      $('en-secret').textContent = setup.secret.replace(/(.{4})/g, '$1 ').trim();
      authShow('f-enroll');
    } catch (e) { authShow('f-login', e.message); }
  }

  function next(stage) {
    if (stage === 'code') authShow('f-code');
    else if (stage === 'enroll') showEnroll();
    else enterConsole();
  }

  $('f-setup').addEventListener('submit', async (e) => {
    e.preventDefault();
    if ($('su-pass').value !== $('su-pass2').value) { authShow('f-setup', 'The two passwords don\'t match.'); return; }
    try { next((await authCall('setup', { username: $('su-user').value, password: $('su-pass').value, setupCode: $('su-code').value.trim() || null })).stage); }
    catch (err) { authShow('f-setup', err.message); }
  });

  $('f-login').addEventListener('submit', async (e) => {
    e.preventDefault();
    try { next((await authCall('login', { username: $('li-user').value, password: $('li-pass').value })).stage); }
    catch (err) { authShow('f-login', err.message); }
    $('li-pass').value = '';
  });

  $('f-code').addEventListener('submit', async (e) => {
    e.preventDefault();
    try { next((await authCall('verify', { code: $('co-code').value })).stage); }
    catch (err) { authShow('f-code', err.message); }
    $('co-code').value = '';
  });

  $('co-back').addEventListener('click', async () => { await authCall('logout', {}).catch(() => {}); authShow('f-login'); });

  $('f-enroll').addEventListener('submit', async (e) => {
    e.preventDefault();
    try { next((await authCall('mfa/enroll', { code: $('en-code').value })).stage); }
    catch (err) { authShow('f-enroll', err.message); }
    $('en-code').value = '';
  });

  $('sign-out').addEventListener('click', async () => {
    await authCall('logout', {}).catch(() => {});
    state.me = null;
    authShow('f-login');
  });

  let started = false;
  async function enterConsole() {
    state.me = await api('me');
    $('me-name').textContent = state.me.name;
    $('me-role').textContent = state.me.role === 'admin' ? '· Admin' : '· Read-only';
    $('nav-people').hidden = state.me.role !== 'admin';
    document.body.classList.toggle('read-only', state.me.role !== 'admin');
    $('auth').hidden = true;
    $('shell').hidden = false;
    show(location.hash.slice(1) || 'console');
    loadDevices();
    if (!started) { started = true; setInterval(() => { if (state.me) loadDevices(); }, 30000); }
  }

  // ---------- People & access ----------

  async function loadPeople() {
    if (state.me?.role !== 'admin') return;
    const [people, keys] = await Promise.all([api('users'), api('api-keys')]);
    $('people').replaceChildren(...people.map((p) => el('tr', {},
      el('td', { class: 'name' }, p.username, p.username === state.me.name ? ' (you)' : ''),
      el('td', {}, el('select', { 'aria-label': `Role for ${p.username}`, onchange: (e) => setRole(p, e.target.value) },
        el('option', { value: 'admin', ...(p.role === 'admin' ? { selected: '' } : {}) }, 'Admin'),
        el('option', { value: 'viewer', ...(p.role === 'viewer' ? { selected: '' } : {}) }, 'Read-only'))),
      el('td', {}, p.mfaEnrolled ? 'Set up' : el('span', { class: 'warn' }, 'Not yet')),
      el('td', {}, p.locked ? el('span', { class: 'bad' }, 'Locked (too many wrong passwords)') : ago(p.lastLoginAt)),
      el('td', { class: 'row-actions' },
        el('button', { type: 'button', class: 'btn small', onclick: () => resetPassword(p) }, 'Reset password'),
        el('button', { type: 'button', class: 'btn small', onclick: () => resetMfa(p) }, 'Reset two-step'),
        p.username === state.me.name ? null : el('button', { type: 'button', class: 'btn small danger', onclick: () => removePerson(p) }, 'Remove')))));
    $('keys').replaceChildren(...keys.map((k) => el('tr', {},
      el('td', { class: 'name' }, k.name), el('td', {}, k.role === 'admin' ? 'Admin' : 'Read-only'),
      el('td', {}, new Date(k.createdAt).toLocaleDateString()), el('td', {}, ago(k.lastUsedAt)),
      el('td', {}, el('button', { type: 'button', class: 'btn small danger', onclick: () => removeKey(k) }, 'Delete')))));
  }

  async function setRole(p, role) {
    try { await api(`users/${p.id}/role`, { method: 'PUT', body: JSON.stringify({ role }) }); } finally { loadPeople(); }
  }

  async function resetPassword(p) {
    if (!window.confirm(`Give ${p.username} a new temporary password? They'll be signed out everywhere.`)) return;
    const r = await api(`users/${p.id}/reset-password`, { method: 'POST' });
    showNotice(`New temporary password for ${p.username}: ${r.password} — give it to them privately. It won't be shown again.`, true);
  }

  async function resetMfa(p) {
    if (!window.confirm(`Reset two-step sign-in for ${p.username}? They'll set it up again with their phone next time they sign in.`)) return;
    await api(`users/${p.id}/reset-mfa`, { method: 'POST' });
    showNotice(`${p.username} will set up two-step sign-in again at their next sign-in.`);
    loadPeople();
  }

  async function removePerson(p) {
    if (!window.confirm(`Remove ${p.username}? They won't be able to sign in any more.`)) return;
    await api(`users/${p.id}`, { method: 'DELETE' });
    loadPeople();
  }

  async function removeKey(k) {
    if (!window.confirm(`Delete the API key "${k.name}"? Anything using it will stop working.`)) return;
    await api(`api-keys/${k.id}`, { method: 'DELETE' });
    loadPeople();
  }

  $('person-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    await api('users', { method: 'POST', body: JSON.stringify({ username: $('np-user').value, password: $('np-pass').value, role: $('np-role').value }) });
    showNotice(`Added ${$('np-user').value}. They'll set up two-step sign-in the first time they sign in.`);
    e.target.reset();
    loadPeople();
  });

  $('key-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const r = await api('api-keys', { method: 'POST', body: JSON.stringify({ name: $('nk-name').value, role: $('nk-role').value }) });
    const p = $('new-key');
    p.replaceChildren('New key (copy it now, it won\'t be shown again): ', el('code', { class: 'wrap' }, r.key));
    p.hidden = false;
    e.target.reset();
    loadPeople();
  });

  $('password-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    try {
      await authCall('password', { currentPassword: $('pw-old').value, newPassword: $('pw-new').value });
      showNotice('Password changed. Other sessions have been signed out.');
      e.target.reset();
    } catch (err) { showNotice(err.message, true); }
  });

  // ---------- Start ----------

  startAuth();
})();
