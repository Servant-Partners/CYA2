const { test } = require('node:test');
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { resolve } = require('node:path');
const { runInNewContext } = require('node:vm');
const { randomUUID } = require('node:crypto');
const source = readFileSync(resolve(__dirname, '..', '..', '..', 'src', 'Cya2.Web', 'wwwroot', 'js', 'auth-redirect.js'), 'utf8');
const minute = 60000;

test('session helpers are available before Blazor can initialize interactive components', () => {
    const layout = readFileSync(resolve(__dirname, '..', '..', '..', 'src', 'Cya2.Web', 'Components', 'Layout', 'MainLayout.razor'), 'utf8');
    const scripts = [...layout.matchAll(/<script\b([^>]*)\bsrc="([^"]+)"[^>]*><\/script>/g)];
    const bootstrap = scripts.findIndex(script => script[2] === '/_framework/blazor.server.js');
    const auth = scripts.findIndex(script => script[2] === '/js/auth-redirect.js');
    assert.ok(auth >= 0 && bootstrap > auth, 'Session helpers must load before Blazor starts.');
    assert.doesNotMatch(scripts[auth][0], /\s(?:async|defer|type)\b/, 'Session helpers must execute synchronously.');

    const window = {};
    runInNewContext(source, { window });
    for (const method of ['startSessionMonitor', 'stopSessionMonitor', 'notifySignedOut']) {
        assert.equal(typeof window.authHelpers[method], 'function');
    }
});

class Target {
    handlers = new Map();
    addEventListener(name, callback, options = {}) {
        const handlers = this.handlers.get(name) || [];
        handlers.push({ callback, signal: options.signal });
        this.handlers.set(name, handlers);
    }
    dispatch(name, event = {}) {
        for (const handler of this.handlers.get(name) || []) {
            if (!handler.signal?.aborted) handler.callback(event);
        }
    }
}

function server() {
    return { now: 0, lastActivity: 0, absolute: 240 * minute, online: true };
}

async function browser(state = server()) {
    const window = new Target();
    const document = new Target();
    const stay = new Target();
    const countdown = {};
    const notice = {};
    const dialog = new Target();
    const sent = [];
    const broadcasts = [];
    const resume = new Map([['cya2.auth.resume', 'old-selection']]);
    const warnings = [];
    let tick;
    dialog.querySelector = selector => ({
        '[data-session-stay]': stay, '[data-session-countdown]': countdown, '[data-session-absolute]': notice
    })[selector];
    dialog.showModal = () => { dialog.open = true; };
    dialog.close = () => { dialog.open = false; };
    document.visibilityState = 'visible';
    document.body = {
        style: { removeProperty(name) { delete this[name]; } },
        replaceChildren() { this.cleared = true; }
    };
    window.location = { replace(url) { this.destination = url; } };
    runInNewContext(source, {
        window, document, AbortController, AbortSignal, crypto: { randomUUID },
        Date: class extends Date { static now() { return state.now; } },
        sessionStorage: { removeItem: key => resume.delete(key) },
        localStorage: { setItem: (key, value) => broadcasts.push({ key, newValue: value }) },
        console: { warn: message => warnings.push(message) },
        setInterval: callback => { tick = callback; return 1; },
        clearInterval: () => { tick = null; },
        fetch: async (url, options) => {
            sent.push({ url, options });
            if (!state.online) throw new Error('Offline');
            const reason = state.now >= state.absolute ? 'expired' : state.now - state.lastActivity >= 15 * minute ? 'idle' : null;
            if (reason) return { status: 401, headers: { get: () => reason } };
            if (options.method === 'POST') {
                assert.equal(options.headers.RequestVerificationToken, 'antiforgery');
                state.lastActivity = state.now;
            }
            return {
                ok: true, status: 200,
                json: async () => ({
                    idleRemainingMilliseconds: state.lastActivity + 15 * minute - state.now,
                    absoluteRemainingMilliseconds: state.absolute - state.now,
                    warningMilliseconds: minute, requestToken: 'antiforgery'
                })
            };
        }
    });
    await window.authHelpers.startSessionMonitor(dialog);
    return {
        state, window, document, dialog, countdown, stay, broadcasts, resume, sent, warnings,
        async advanceTo(time) { state.now = time; tick?.(); await this.flush(); },
        async flush() { await new Promise(setImmediate); },
        async input(name = 'pointerdown', isTrusted = true) {
            document.dispatch(name, { isTrusted });
            await this.flush();
        }
    };
}

test('warning begins at minute 14; minute 15 removes content and signs out without Google login', async () => {
    const tab = await browser();
    await tab.advanceTo(14 * minute - 1);
    assert.ok(!tab.dialog.open);
    await tab.advanceTo(14 * minute);
    assert.equal(tab.dialog.open, true);
    assert.equal(tab.countdown.textContent, '60');
    await tab.advanceTo(15 * minute);
    assert.equal(tab.document.body.cleared, true);
    assert.equal(tab.window.location.destination, '/logout?reason=idle');
    assert.equal(tab.resume.size, 0);
    assert.equal(tab.sent.filter(request => request.options.method === 'POST').length, 0);
});

test('trusted interaction and Stay signed in extend idle time, but synthetic input and polling do not', async () => {
    const tab = await browser();
    await tab.advanceTo(10 * minute);
    await tab.input('wheel', false);
    assert.equal(tab.state.lastActivity, 0);
    await tab.input('scroll');
    assert.equal(tab.state.lastActivity, 0);
    await tab.input('wheel');
    assert.equal(tab.state.lastActivity, 10 * minute);
    await tab.advanceTo(24 * minute);
    assert.equal(tab.dialog.open, true);
    tab.stay.dispatch('click', { isTrusted: true });
    await tab.flush();
    assert.equal(tab.state.lastActivity, 24 * minute);
    assert.equal(tab.dialog.open, false);
    await tab.advanceTo(25 * minute);
    assert.equal(tab.state.lastActivity, 24 * minute);
});

test('a suspended tab checks server activity from another tab before signing out', async () => {
    const state = server();
    const active = await browser(state);
    const suspended = await browser(state);
    await active.advanceTo(14 * minute);
    await active.input();
    await suspended.advanceTo(16 * minute);
    assert.equal(suspended.window.location.destination, undefined);
    assert.equal(suspended.document.body.style.visibility, undefined);
    assert.equal(suspended.document.body.cleared, undefined);
    assert.equal(state.lastActivity, 14 * minute);
});

test('activity and logout notifications synchronize tabs without storing identity or tokens', async () => {
    const state = server();
    const first = await browser(state);
    const second = await browser(state);
    await first.advanceTo(14 * minute);
    await first.input();
    const notification = first.broadcasts.at(-1);
    second.window.dispatch('storage', notification);
    await second.flush();
    assert.equal(second.dialog.open, undefined);
    assert.deepEqual(Object.keys(JSON.parse(notification.newValue)).sort(), ['nonce', 'type']);
    first.window.authHelpers.notifySignedOut();
    second.window.dispatch('storage', first.broadcasts.at(-1));
    assert.equal(second.document.body.cleared, true);
    assert.equal(second.window.location.destination, '/logout?reason=revoked');
    assert.equal(second.broadcasts.length, 0);
});

test('sleep and an offline deadline cannot be turned into renewed activity on wake', async () => {
    const tab = await browser();
    tab.state.now = 16 * minute;
    tab.state.online = false;
    tab.document.dispatch('visibilitychange');
    await tab.flush();
    assert.equal(tab.state.lastActivity, 0);
    assert.equal(tab.document.body.cleared, true);
    assert.equal(tab.window.location.destination, '/logout?reason=idle');
    assert.ok(tab.warnings.length > 0);
});

test('continuous activity cannot bypass the four-hour maximum', async () => {
    const tab = await browser();
    for (let time = 14 * minute; time < 240 * minute; time += 14 * minute) {
        await tab.advanceTo(time);
        await tab.input('keydown');
    }
    await tab.advanceTo(239 * minute);
    assert.equal(tab.dialog.open, true);
    assert.equal(tab.stay.disabled, true);
    await tab.advanceTo(240 * minute);
    assert.equal(tab.window.location.destination, '/logout?reason=expired');
});

test('accessible trusted clicks count, and showing the logout page stops its own monitor', async () => {
    const tab = await browser();
    await tab.advanceTo(14 * minute);
    await tab.input('click');
    assert.equal(tab.state.lastActivity, 14 * minute);
    tab.window.authHelpers.notifySignedOut();
    const requests = tab.sent.length;
    await tab.advanceTo(30 * minute);
    assert.equal(tab.sent.length, requests);
    assert.equal(tab.window.location.destination, undefined);
});
