/* Non-blocking links only: no interaction with room or admin sessions. */
'use strict';
(async () => {
    // The legacy console can link to the public square, but cannot serve it over HTTP.
    // Never derive a login destination from an arbitrary host or a room configuration.
    const legacyConsole = (location.protocol === 'http:' && location.port === '8080' &&
        ['www.autobgi.cn', '121.4.78.52'].includes(location.hostname)) ||
        (location.protocol === 'https:' && location.hostname === '121.4.78.52' && location.port === '8443');
    if (legacyConsole) {
        for (const link of document.querySelectorAll('[data-team-entry][href="/team"]')) {
            link.href = 'https://www.autobgi.cn/team';
            link.hidden = false;
        }
        return;
    }
    try {
        const response = await fetch('/api/team/available', { cache: 'no-store', credentials: 'omit' });
        if (!response.ok || (await response.json()).enabled !== true) return;
        for (const link of document.querySelectorAll('[data-team-entry]')) link.hidden = false;
    } catch { /* Modules on older or unreachable hosts stay hidden. */ }
})();
