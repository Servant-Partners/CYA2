(() => {
    const channelKey = 'cya2.session.event';
    let stopMonitor = () => {};

    function clearResumeState() {
        try {
            sessionStorage.removeItem('cya2.auth.resume');
            sessionStorage.removeItem('cya2.auth.resume.pending');
        } catch {
            console.warn('Session resume state could not be cleared.');
        }
    }

    function broadcast(type, reason) {
        try {
            localStorage.setItem(channelKey, JSON.stringify({ type, reason, nonce: crypto.randomUUID() }));
        } catch {
            console.warn('Session tab notification unavailable; server validation remains active.');
        }
    }

    window.authHelpers = {
        notifySignedOut(reason) {
            stopMonitor();
            clearResumeState();
            broadcast('logout', reason);
        },
        stopSessionMonitor() { stopMonitor(); },
        async startSessionMonitor(dialog) {
            stopMonitor();
            clearResumeState();
            const listeners = new AbortController();
            const options = { signal: listeners.signal, passive: true };
            const stay = dialog.querySelector('[data-session-stay]');
            const countdown = dialog.querySelector('[data-session-countdown]');
            const absoluteNotice = dialog.querySelector('[data-session-absolute]');
            let idleDeadline = 0;
            let absoluteDeadline = 0;
            let warningMilliseconds = 60000;
            let requestToken;
            let ended = false;
            let inFlight = false;
            let pendingActivity = false;
            let lastActivitySent = -Infinity;
            let lastStatusCheck = -Infinity;
            let timer;

            function end(reason, notify = true) {
                if (ended) return;
                stopMonitor();
                clearResumeState();
                if (notify) broadcast('logout', reason);
                // Remove already-rendered protected content even while offline or navigation is delayed.
                document.body.replaceChildren();
                const safeReason = ['idle', 'expired', 'revoked'].includes(reason) ? reason : 'revoked';
                window.location.replace('/logout?reason=' + safeReason);
            }

            function render() {
                if (!idleDeadline || ended) return;
                const remaining = Math.min(idleDeadline, absoluteDeadline) - Date.now();
                if (remaining <= 0) {
                    // A suspended tab may have missed activity in another tab. Hide data while checking.
                    document.body.style.visibility = 'hidden';
                    void refresh();
                    return;
                }
                if (remaining <= warningMilliseconds) {
                    countdown.textContent = Math.ceil(remaining / 1000).toString();
                    absoluteNotice.hidden = absoluteDeadline > idleDeadline;
                    stay.disabled = absoluteDeadline <= idleDeadline;
                    if (!dialog.open) dialog.showModal();
                } else if (dialog.open) {
                    dialog.close();
                }
            }

            async function refresh(activity = false) {
                if (ended) return;
                if (inFlight) {
                    pendingActivity ||= activity;
                    return;
                }
                inFlight = true;
                const started = Date.now();
                lastStatusCheck = started;
                if (activity) lastActivitySent = started;
                try {
                    const response = await fetch(activity ? '/api/session/activity' : '/api/session', {
                        method: activity ? 'POST' : 'GET',
                        credentials: 'same-origin', cache: 'no-store', redirect: 'error',
                        headers: activity ? { RequestVerificationToken: requestToken } : {},
                        signal: AbortSignal.any([listeners.signal, AbortSignal.timeout(10000)])
                    });
                    if (response.status === 401) {
                        end(response.headers.get('X-Cya2-Session-End') || 'revoked');
                        return;
                    }
                    if (!response.ok) throw new Error('Session status request failed.');
                    const state = await response.json();
                    if (![state.idleRemainingMilliseconds, state.absoluteRemainingMilliseconds, state.warningMilliseconds]
                        .every(value => Number.isFinite(value) && value >= 0) || typeof state.requestToken !== 'string') {
                        throw new Error('Invalid session status response.');
                    }
                    if (ended) return;
                    // Subtract transport time rather than granting extra time for slow responses.
                    idleDeadline = started + state.idleRemainingMilliseconds;
                    absoluteDeadline = started + state.absoluteRemainingMilliseconds;
                    warningMilliseconds = state.warningMilliseconds;
                    requestToken = state.requestToken;
                    document.body.style.removeProperty('visibility');
                    if (activity) broadcast('activity');
                    render();
                } catch (error) {
                    if (error.name !== 'AbortError') {
                        console.warn('Session status unavailable; activity has not extended the session.');
                        if (!idleDeadline) end('revoked');
                        else if (Date.now() >= Math.min(idleDeadline, absoluteDeadline)) {
                            end(absoluteDeadline <= idleDeadline ? 'expired' : 'idle');
                        }
                    }
                } finally {
                    inFlight = false;
                }
            }

            function activity(event) {
                if (!event.isTrusted || ended) return;
                render();
                if (ended) return;
                pendingActivity = true;
                if (requestToken && Date.now() - lastActivitySent >= 10000) {
                    pendingActivity = false;
                    void refresh(true);
                }
            }

            function tick() {
                render();
                if (ended) return;
                if (pendingActivity && requestToken && Date.now() - lastActivitySent >= 10000) {
                    pendingActivity = false;
                    void refresh(true);
                } else if (Date.now() - lastStatusCheck >= 30000) {
                    void refresh();
                }
            }

            for (const name of ['pointerdown', 'click', 'keydown', 'wheel', 'touchstart', 'touchmove']) {
                document.addEventListener(name, activity, { ...options, capture: true });
            }
            stay.addEventListener('click', event => {
                if (!event.isTrusted) return;
                pendingActivity = false;
                void refresh(true);
            }, options);
            dialog.addEventListener('cancel', event => event.preventDefault(), { signal: listeners.signal });
            window.addEventListener('storage', event => {
                if (event.key !== channelKey || !event.newValue) return;
                try {
                    const message = JSON.parse(event.newValue);
                    if (message.type === 'logout') end(message.reason, false);
                    else if (message.type === 'activity') void refresh();
                } catch {
                    console.warn('Invalid session tab notification.');
                }
            }, options);
            document.addEventListener('visibilitychange', () => {
                // Check elapsed wall time before accepting input after sleep; visibility is not activity.
                render();
                if (!ended && document.visibilityState === 'visible') void refresh();
            }, options);
            window.addEventListener('pageshow', event => {
                if (event.persisted) document.body.style.visibility = 'hidden';
                void refresh();
            }, options);
            stopMonitor = () => {
                ended = true;
                listeners.abort();
                clearInterval(timer);
                if (dialog.open) dialog.close();
            };
            timer = setInterval(tick, 1000);
            await refresh();
        }
    };
})();