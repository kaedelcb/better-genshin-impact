/* Non-blocking links only: no interaction with room or admin sessions. */
'use strict';
(async () => {
    try {
        const response = await fetch('/api/team/available', { cache: 'no-store', credentials: 'omit' });
        if (!response.ok || (await response.json()).enabled !== true) return;
        for (const link of document.querySelectorAll('[data-team-entry]')) link.hidden = false;
    } catch { /* Modules on older or unreachable hosts stay hidden. */ }
})();
