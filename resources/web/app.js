'use strict';

(function () {
    const AUTH_REQUIRED = !!(document.body && document.body.getAttribute('data-auth') === 'true');
    const REMOTE_CONTROL_HINT = !!(document.body && document.body.getAttribute('data-remote') === 'true');

    const board = document.getElementById('board');
    const stDot = document.getElementById('st-dot');
    const stTxt = document.getElementById('st-txt');
    const sysIp = document.getElementById('sys-ip');
    const sysUp = document.getElementById('sys-up');
    const btnLogout = document.getElementById('btn-logout');
    const authModal = document.getElementById('auth-modal');
    const pwdInput = document.getElementById('pwd-input');
    const authSubmitBtn = document.getElementById('auth-submit-btn');
    const authErr = document.getElementById('auth-err');
    const telemetryCanvas = document.getElementById('telemetry-canvas');
    const stripLegend = document.getElementById('strip-legend');
    const remoteBar = document.getElementById('remote-bar');
    const remoteThemeSelect = document.getElementById('remote-theme-select');
    const remoteScenarioSelect = document.getElementById('remote-scenario-select');
    const viewBtnGrid = document.getElementById('view-btn-grid');
    const viewBtnDeck = document.getElementById('view-btn-deck');
    const viewBtnCompact = document.getElementById('view-btn-compact');

    const SVG_NS = 'http://www.w3.org/2000/svg';
    const RADIUS = 48;
    const ARC_LEN = 2 * Math.PI * RADIUS * 0.75;
    const MAX_HISTORY = 60;

    let csrfToken = null;
    let ws = null;
    let reconnectTimer = null;
    let remoteLoaded = false;

    const cards = Object.create(null);
    const groupKeys = Object.create(null);
    const keyUsage = Object.create(null);
    const historySeries = Object.create(null);
    const historyOrder = ['CPU.Load', 'GPU.Load', 'MEM.Load'];
    const historyColors = Object.create(null);
    historyColors['CPU.Load'] = '#10b981';
    historyColors['GPU.Load'] = '#38bdf8';
    historyColors['MEM.Load'] = '#f59e0b';

    function text(v) {
        return v === null || v === undefined ? '' : String(v);
    }

    function readingText(item) {
        if (!item) return '--';
        if (item.readingMissing) return text(item.readingStatus) || '--';
        return text(item.readingPrefix) + text(item.v);
    }

    function readingUnit(item) {
        if (!item || item.readingMissing) return '';
        return text(item.u);
    }

    function safeToken(raw) {
        const s = raw === null || raw === undefined ? '' : String(raw);
        return s.replace(/[^A-Za-z0-9_-]/g, '_');
    }

    function keyForGroup(gid) {
        const k = String(gid);
        if (groupKeys[k]) return groupKeys[k];
        const base = safeToken(k) || 'g';
        let cand = base;
        let i = 1;
        while (keyUsage[cand]) {
            cand = base + '_' + i;
            i++;
        }
        keyUsage[cand] = true;
        groupKeys[k] = cand;
        return cand;
    }

    function el(tag, cls) {
        const n = document.createElement(tag);
        if (cls) n.className = cls;
        return n;
    }

    function purgeLegacyPassword() {
        try {
            if (typeof localStorage !== 'undefined' && localStorage && typeof localStorage.removeItem === 'function') {
                localStorage.removeItem('ws_pwd');
            }
        } catch (e) { }
    }

    function authHeaders(extra) {
        const h = Object.assign({}, extra || {});
        if (csrfToken) h['X-LiteMonitor-CSRF'] = csrfToken;
        return h;
    }

    function showAuth(msg) {
        if (authErr) authErr.textContent = msg ? String(msg) : '';
        if (authModal) authModal.style.display = 'flex';
        if (pwdInput && typeof pwdInput.focus === 'function') pwdInput.focus();
    }

    function hideAuth() {
        if (authModal) authModal.style.display = 'none';
        if (authErr) authErr.textContent = '';
    }

    function updateLogoutVisibility() {
        if (!btnLogout) return;
        btnLogout.style.display = AUTH_REQUIRED && csrfToken ? 'inline-flex' : 'none';
    }

    function onSessionLost() {
        csrfToken = null;
        remoteLoaded = false;
        purgeLegacyPassword();
        updateLogoutVisibility();
        if (ws) {
            try { ws.close(); } catch (e) { }
            ws = null;
        }
        if (stDot) stDot.className = 'dot';
        if (stTxt) stTxt.textContent = 'Auth Required';
        showAuth();
    }

    function resolveHashView() {
        try {
            const loc = typeof location !== 'undefined' ? location : null;
            const hash = (loc && loc.hash) ? String(loc.hash) : '';
            if (hash.indexOf('view=deck') >= 0) return 'deck';
            if (hash.indexOf('view=compact') >= 0) return 'compact';
        } catch (e) { }
        return 'grid';
    }

    function applyViewMode(mode) {
        const m = mode === 'deck' || mode === 'compact' ? mode : 'grid';
        if (document.body) {
            document.body.setAttribute('data-view', m);
        }
        if (viewBtnGrid) viewBtnGrid.className = m === 'grid' ? 'view-btn active' : 'view-btn';
        if (viewBtnDeck) viewBtnDeck.className = m === 'deck' ? 'view-btn active' : 'view-btn';
        if (viewBtnCompact) viewBtnCompact.className = m === 'compact' ? 'view-btn active' : 'view-btn';
        try {
            const loc = typeof location !== 'undefined' ? location : null;
            if (loc && typeof loc.hash === 'string') {
                const target = '#view=' + m;
                if (loc.hash !== target) loc.hash = target;
            }
        } catch (e) { }
    }

    async function doLogin(password) {
        const res = await fetch('/api/auth/login', {
            method: 'POST',
            credentials: 'same-origin',
            headers: { 'Content-Type': 'application/json; charset=utf-8' },
            body: JSON.stringify({ password: password })
        });
        if (!res.ok) {
            return { ok: false, status: res.status };
        }
        const data = await res.json();
        csrfToken = data.csrf || null;
        updateLogoutVisibility();
        return { ok: true, status: 200 };
    }

    async function fetchTicket() {
        const res = await fetch('/api/auth/ticket', {
            method: 'POST',
            credentials: 'same-origin',
            headers: authHeaders()
        });
        if (res.status === 401 || res.status === 403) { onSessionLost(); return null; }
        if (!res.ok) return null;
        const data = await res.json();
        return data.ticket || null;
    }

    async function fetchSnapshot() {
        const res = await fetch('/api/snapshot', { credentials: 'same-origin' });
        if (res.status === 401) { onSessionLost(); return null; }
        if (!res.ok) return null;
        const data = await res.json();
        if (data) applySnapshot(data);
        return data;
    }

    async function submitAuth() {
        const pwd = pwdInput ? pwdInput.value : '';
        if (authErr) authErr.textContent = '';
        try {
            const r = await doLogin(pwd);
            if (!r.ok) {
                showAuth('口令错误或登录被拒绝 (' + r.status + ')');
                return;
            }
            if (pwdInput) pwdInput.value = '';
            hideAuth();
            await startConnectedSession();
        } catch (e) {
            showAuth('连接失败，请稍后重试');
        }
    }

    async function doLogout() {
        purgeLegacyPassword();
        try {
            await fetch('/api/auth/logout', {
                method: 'POST',
                credentials: 'same-origin',
                headers: authHeaders()
            });
        } catch (e) { }
        onSessionLost();
    }

    async function loadRemoteCapabilities() {
        if (!REMOTE_CONTROL_HINT || !remoteBar || remoteLoaded) return;
        try {
            const res = await fetch('/api/control/capabilities', { credentials: 'same-origin' });
            if (!res.ok) return;
            const caps = await res.json();
            if (!caps || !caps.enabled) {
                remoteBar.className = 'remote-bar hidden';
                return;
            }
            remoteLoaded = true;
            remoteBar.className = 'remote-bar';

            if (remoteThemeSelect && Array.isArray(caps.themes)) {
                while (remoteThemeSelect.firstChild) remoteThemeSelect.removeChild(remoteThemeSelect.firstChild);
                for (let i = 0; i < caps.themes.length; i++) {
                    const name = text(caps.themes[i]);
                    const opt = el('option');
                    opt.value = name;
                    opt.textContent = 'Theme: ' + name;
                    if (caps.currentTheme && name === text(caps.currentTheme)) opt.selected = true;
                    remoteThemeSelect.appendChild(opt);
                }
            }

            if (remoteScenarioSelect && Array.isArray(caps.scenarios)) {
                while (remoteScenarioSelect.firstChild) remoteScenarioSelect.removeChild(remoteScenarioSelect.firstChild);
                const placeholder = el('option');
                placeholder.value = '';
                placeholder.textContent = 'Scenario...';
                remoteScenarioSelect.appendChild(placeholder);
                for (let i = 0; i < caps.scenarios.length; i++) {
                    const sc = caps.scenarios[i];
                    if (!sc) continue;
                    const opt = el('option');
                    opt.value = text(sc.id);
                    opt.textContent = text(sc.name || sc.id);
                    remoteScenarioSelect.appendChild(opt);
                }
            }
        } catch (e) { }
    }

    async function sendRemoteSwitch(endpoint, bodyObj) {
        try {
            const res = await fetch(endpoint, {
                method: 'POST',
                credentials: 'same-origin',
                headers: authHeaders({ 'Content-Type': 'application/json; charset=utf-8' }),
                body: JSON.stringify(bodyObj)
            });
            if (res.status === 401 || res.status === 403) {
                onSessionLost();
                return;
            }
            if (res.ok) {
                const snap = await fetchSnapshot();
                if (snap) applySnapshot(snap);
            }
        } catch (e) { }
    }

    function recordTelemetryHistory(items) {
        if (!Array.isArray(items)) return;
        for (let i = 0; i < items.length; i++) {
            const it = items[i];
            if (!it || !it.k) continue;
            const k = String(it.k);
            let targetKey = null;
            if (k === 'CPU.Load') targetKey = 'CPU.Load';
            else if (k === 'MEM.Load') targetKey = 'MEM.Load';
            else if (k === 'GPU.Core.Load' || k === 'GPU.Load' || k === 'GPU.0.Load') targetKey = 'GPU.Load';
            if (!targetKey) continue;

            const pct = Number(it.pct);
            if (!Number.isFinite(pct)) continue;
            if (!historySeries[targetKey]) historySeries[targetKey] = [];
            const arr = historySeries[targetKey];
            arr.push(Math.max(0, Math.min(100, pct)));
            if (arr.length > MAX_HISTORY) arr.shift();
        }
        drawTelemetryCanvas();
    }

    function drawTelemetryCanvas() {
        if (!telemetryCanvas || typeof telemetryCanvas.getContext !== 'function') return;
        const ctx = telemetryCanvas.getContext('2d');
        if (!ctx) return;

        const w = telemetryCanvas.width;
        const h = telemetryCanvas.height;
        ctx.clearRect(0, 0, w, h);

        ctx.strokeStyle = 'rgba(255,255,255,0.07)';
        ctx.lineWidth = 1;
        for (let g = 1; g <= 3; g++) {
            const gy = Math.round((h * g) / 4) + 0.5;
            ctx.beginPath();
            ctx.moveTo(0, gy);
            ctx.lineTo(w, gy);
            ctx.stroke();
        }

        if (stripLegend) {
            while (stripLegend.firstChild) stripLegend.removeChild(stripLegend.firstChild);
        }

        for (let s = 0; s < historyOrder.length; s++) {
            const key = historyOrder[s];
            const pts = historySeries[key];
            if (!pts || pts.length < 2) continue;
            const color = historyColors[key] || '#10b981';

            ctx.beginPath();
            const stepX = w / (MAX_HISTORY - 1);
            const startOffset = MAX_HISTORY - pts.length;
            for (let i = 0; i < pts.length; i++) {
                const px = (startOffset + i) * stepX;
                const py = h - 6 - (pts[i] / 100) * (h - 14);
                if (i === 0) ctx.moveTo(px, py);
                else ctx.lineTo(px, py);
            }
            ctx.strokeStyle = color;
            ctx.lineWidth = 2;
            ctx.stroke();

            if (stripLegend) {
                const badge = el('span', 'legend-item');
                const swatch = el('span', 'legend-swatch');
                swatch.style.background = color;
                const lbl = el('span');
                const latest = pts[pts.length - 1];
                lbl.textContent = key.split('.')[0] + ' ' + Math.round(latest) + '%';
                badge.appendChild(swatch);
                badge.appendChild(lbl);
                stripLegend.appendChild(badge);
            }
        }
    }

    function applySnapshot(payload) {
        if (!payload || typeof payload !== 'object') return;
        if (payload.sys) {
            if (sysIp) sysIp.textContent = text(payload.sys.ip) + ':' + text(payload.sys.port);
            if (sysUp) sysUp.textContent = text(payload.sys.uptime);
        }
        if (payload.items) render(payload.items);
        if (payload.items) recordTelemetryHistory(payload.items);
    }

    function createRing(key, grp) {
        const container = el('div', 'ring-container');
        const wrap = el('div', 'ring-wrap is-0');
        wrap.id = 'rw-' + key;

        const svg = document.createElementNS(SVG_NS, 'svg');
        svg.setAttribute('class', 'ring-svg');
        svg.setAttribute('viewBox', '0 0 120 120');

        const d = 'M 60,12 A 48,48 0 1 1 12,60';
        const bg = document.createElementNS(SVG_NS, 'path');
        bg.setAttribute('class', 'ring-bg');
        bg.setAttribute('d', d);
        bg.setAttribute('stroke-dasharray', String(ARC_LEN));

        const fg = document.createElementNS(SVG_NS, 'path');
        fg.setAttribute('class', 'ring-val');
        fg.id = 'rp-' + key;
        fg.setAttribute('d', d);
        fg.setAttribute('stroke-dasharray', String(ARC_LEN));
        fg.setAttribute('stroke-dashoffset', String(ARC_LEN));

        svg.appendChild(bg);
        svg.appendChild(fg);

        const rData = el('div', 'ring-data');
        const rVal = el('div', 'rd-val');
        rVal.id = 'rv-' + key;
        rVal.textContent = '--';
        const rUnit = el('div', 'rd-unit');
        rUnit.id = 'ru-' + key;
        rUnit.textContent = '';
        rData.appendChild(rVal);
        rData.appendChild(rUnit);

        wrap.appendChild(svg);
        wrap.appendChild(rData);

        const rName = el('div', 'rd-name');
        rName.id = 'rn-' + key;
        rName.textContent = text(grp.core.n);

        container.appendChild(wrap);
        container.appendChild(rName);

        return { el: container, wrap: wrap, path: fg, v: rVal, u: rUnit, n: rName };
    }

    function render(items) {
        if (!board || !Array.isArray(items)) return;

        const groups = Object.create(null);
        const order = [];
        for (let i = 0; i < items.length; i++) {
            const it = items[i];
            if (!it) continue;
            const gid = String(it.gid || 'OTHER');
            if (!groups[gid]) {
                groups[gid] = {
                    gid: gid,
                    name: it.gn,
                    gidx: typeof it.gidx === 'number' ? it.gidx : 999,
                    items: [],
                    core: null,
                    maxSts: 0
                };
                order.push(gid);
            }
            const g = groups[gid];
            g.items.push(it);
            if (it.primary && !g.core) g.core = it;
            if (typeof it.sts === 'number' && it.sts > g.maxSts) g.maxSts = it.sts;
        }

        const activeGids = Object.create(null);
        for (let i = 0; i < order.length; i++) {
            const gid = order[i];
            activeGids[gid] = true;
            const grp = groups[gid];
            const key = keyForGroup(gid);
            const isDash = gid === 'DASH';
            const isBig = !isDash && !grp.core && (gid === 'NET' || gid === 'DISK' || gid === 'DATA');

            let cObj = cards[gid];
            if (!cObj) {
                const card = el('div', isDash ? 'card full-width' : 'card cs-0');
                const head = el('div', 'card-head');
                head.textContent = text(grp.name);
                card.appendChild(head);

                let body;
                let coreRef = null;
                let listRef = null;
                if (isDash) {
                    body = el('div', 'layout-dash');
                    body.id = 'dash-' + key;
                    listRef = body;
                } else if (isBig) {
                    body = el('div', 'layout-big');
                    body.id = 'big-' + key;
                    listRef = body;
                } else {
                    body = el('div', 'layout-std');
                    if (grp.core) {
                        coreRef = createRing(key, grp);
                        body.appendChild(coreRef.el);
                    }
                    listRef = el('div', 'detail-list');
                    listRef.id = 'list-' + key;
                    body.appendChild(listRef);
                }

                card.appendChild(body);
                board.appendChild(card);

                cObj = {
                    el: card,
                    head: head,
                    body: body,
                    list: listRef,
                    core: coreRef,
                    rows: Object.create(null),
                    mode: isDash ? 'dash' : (isBig ? 'big' : 'std')
                };
                cards[gid] = cObj;
            }

            cObj.head.textContent = text(grp.name);
            cObj.el.style.order = isDash ? '-999' : String(grp.gidx);
            if (!isDash) {
                cObj.el.className = 'card cs-' + safeToken(grp.maxSts);
            }

            if (cObj.mode === 'std' && grp.core && cObj.core) {
                const coreStatusText = text(grp.core.readingStatus);
                cObj.core.wrap.className = 'ring-wrap is-' + safeToken(grp.core.sts);
                cObj.core.v.textContent = readingText(grp.core);
                if (grp.core.readingMissing && coreStatusText) cObj.core.v.textContent = coreStatusText;
                cObj.core.u.textContent = readingUnit(grp.core);
                cObj.core.n.textContent = text(grp.core.n);
                const pct = Math.max(0, Math.min(100, Number(grp.core.pct) || 0));
                cObj.core.path.setAttribute('stroke-dashoffset', String(ARC_LEN * (1 - pct / 100)));
            }

            const seenRows = Object.create(null);
            for (let j = 0; j < grp.items.length; j++) {
                const item = grp.items[j];
                if (cObj.mode === 'std' && grp.core === item) continue;
                const rk = String(item.k || ('r' + j));
                seenRows[rk] = true;

                let row = cObj.rows[rk];
                if (cObj.mode === 'dash') {
                    const vizKind = item['viz'];
                    const hasMeter = vizKind === 'bar' || vizKind === 'ring' || (Number(item.pct) > 0);
                    if (!row) {
                        const box = el('div', 'dash-item');
                        const lbl = el('div', 'dash-lbl');
                        const val = el('div', 'dash-val is-0');
                        box.appendChild(lbl);
                        box.appendChild(val);
                        let barBg = null;
                        let barFill = null;
                        if (hasMeter) {
                            barBg = el('div', 'dash-bar-bg');
                            barFill = el('div', 'dash-bar-fill');
                            barBg.appendChild(barFill);
                            box.appendChild(barBg);
                        }
                        cObj.list.appendChild(box);
                        row = { el: box, lbl: lbl, val: val, barBg: barBg, barFill: barFill };
                        cObj.rows[rk] = row;
                    }
                    row.lbl.textContent = text(item.n);
                    const suffix = readingUnit(item);
                    row.val.textContent = suffix ? (readingText(item) + ' ' + suffix) : readingText(item);
                    row.val.className = 'dash-val is-' + safeToken(item.sts);
                    if (hasMeter && !row.barFill) {
                        row.barBg = el('div', 'dash-bar-bg');
                        row.barFill = el('div', 'dash-bar-fill');
                        row.barBg.appendChild(row.barFill);
                        row.el.appendChild(row.barBg);
                    }
                    if (row.barFill) {
                        const pct = Math.max(0, Math.min(100, Number(item.pct) || 0));
                        row.barFill.style.width = pct + '%';
                    }
                } else if (cObj.mode === 'big') {
                    if (!row) {
                        const box = el('div', 'big-item is-0');
                        const lbl = el('div', 'big-lbl');
                        const val = el('div', 'big-val');
                        const unit = el('div', 'big-unit');
                        box.appendChild(lbl);
                        box.appendChild(val);
                        box.appendChild(unit);
                        cObj.list.appendChild(box);
                        row = { el: box, lbl: lbl, val: val, unit: unit };
                        cObj.rows[rk] = row;
                    }
                    row.el.className = 'big-item is-' + safeToken(item.sts);
                    row.lbl.textContent = text(item.n);
                    row.val.textContent = readingText(item);
                    row.unit.textContent = readingUnit(item);
                } else {
                    if (!row) {
                        const box = el('div', 'd-row is-0');
                        const info = el('div', 'd-info');
                        const lbl = el('span', 'd-lbl');
                        const valWrap = el('div');
                        const val = el('span', 'd-val-box');
                        const unit = el('span', 'd-unit');
                        valWrap.appendChild(val);
                        valWrap.appendChild(unit);
                        info.appendChild(lbl);
                        info.appendChild(valWrap);
                        const barBg = el('div', 'd-bar-bg');
                        const barFill = el('div', 'd-bar-fill');
                        barBg.appendChild(barFill);
                        box.appendChild(info);
                        box.appendChild(barBg);
                        cObj.list.appendChild(box);
                        row = { el: box, lbl: lbl, val: val, unit: unit, fill: barFill };
                        cObj.rows[rk] = row;
                    }
                    row.el.className = 'd-row is-' + safeToken(item.sts);
                    row.lbl.textContent = text(item.n);
                    row.val.textContent = readingText(item);
                    row.unit.textContent = readingUnit(item);
                    const pct = Math.max(0, Math.min(100, Number(item.pct) || 0));
                    row.fill.style.width = pct + '%';
                }
            }

            const existingRowKeys = Object.keys(cObj.rows);
            for (let k = 0; k < existingRowKeys.length; k++) {
                const rk = existingRowKeys[k];
                if (!seenRows[rk]) {
                    const gone = cObj.rows[rk];
                    if (gone && gone.el && gone.el.parentNode) gone.el.parentNode.removeChild(gone.el);
                    delete cObj.rows[rk];
                }
            }
        }

        const existingCardGids = Object.keys(cards);
        for (let i = 0; i < existingCardGids.length; i++) {
            const gid = existingCardGids[i];
            if (!activeGids[gid]) {
                const gone = cards[gid];
                if (gone && gone.el && gone.el.parentNode) gone.el.parentNode.removeChild(gone.el);
                delete cards[gid];
            }
        }
    }

    async function connectWebSocket() {
        const ticket = await fetchTicket();
        if (!ticket) return;

        const loc = typeof location !== 'undefined' ? location : null;
        const proto = (loc && loc.protocol === 'https:') ? 'wss://' : 'ws://';
        const host = (loc && loc.host) ? loc.host : '127.0.0.1';
        const wsUrl = proto + host + '/ws?ticket=' + encodeURIComponent(ticket);

        ws = new WebSocket(wsUrl);
        ws.onopen = function () {
            if (stDot) stDot.className = 'dot ok';
            if (stTxt) stTxt.textContent = 'LIVE';
        };
        ws.onmessage = function (event) {
            try {
                applySnapshot(JSON.parse(event.data));
            } catch (e) { }
        };
        ws.onclose = function () {
            if (stDot) stDot.className = 'dot';
            if (stTxt) stTxt.textContent = 'Reconnecting';
            if (csrfToken && !reconnectTimer) {
                reconnectTimer = setTimeout(function () {
                    reconnectTimer = null;
                    connectWebSocket();
                }, 2500);
            }
        };
        ws.onerror = function () {
            try { if (ws) ws.close(); } catch (e) { }
        };
    }

    async function startConnectedSession() {
        const data = await fetchSnapshot();
        if (data) applySnapshot(data);
        await loadRemoteCapabilities();
        await connectWebSocket();
    }

    async function boot() {
        purgeLegacyPassword();
        applyViewMode(resolveHashView());
        updateLogoutVisibility();

        if (!AUTH_REQUIRED) {
            const r = await doLogin('');
            if (r.ok) {
                await startConnectedSession();
                return;
            }
        }

        showAuth();
    }

    if (typeof globalThis !== 'undefined') {
        globalThis.render = render;
        globalThis.fetchSnapshot = fetchSnapshot;
        globalThis.savePwd = submitAuth;
    }

    if (authSubmitBtn) authSubmitBtn.addEventListener('click', submitAuth);
    if (pwdInput) {
        pwdInput.addEventListener('keydown', function (e) {
            if (e && e.key === 'Enter') submitAuth();
        });
    }
    if (btnLogout) btnLogout.addEventListener('click', doLogout);
    if (viewBtnGrid) viewBtnGrid.addEventListener('click', function () { applyViewMode('grid'); });
    if (viewBtnDeck) viewBtnDeck.addEventListener('click', function () { applyViewMode('deck'); });
    if (viewBtnCompact) viewBtnCompact.addEventListener('click', function () { applyViewMode('compact'); });
    if (remoteThemeSelect) {
        remoteThemeSelect.addEventListener('change', function () {
            if (remoteThemeSelect.value) sendRemoteSwitch('/api/control/theme', { theme: remoteThemeSelect.value });
        });
    }
    if (remoteScenarioSelect) {
        remoteScenarioSelect.addEventListener('change', function () {
            if (remoteScenarioSelect.value) sendRemoteSwitch('/api/control/scenario', { scenarioId: remoteScenarioSelect.value });
        });
    }

    if (typeof window !== 'undefined' && typeof window.addEventListener === 'function') {
        window.addEventListener('hashchange', function () {
            applyViewMode(resolveHashView());
        });
    }

    boot();
})();
