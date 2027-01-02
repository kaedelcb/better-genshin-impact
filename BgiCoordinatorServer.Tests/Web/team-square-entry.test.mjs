import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const page = name => readFileSync(new URL(`../../BgiCoordinatorServer/wwwroot/${name}`, import.meta.url), 'utf8');
const index = page('index.html');
const source = page('team-entry.js');

async function entries(url, enabled) {
    const links = [index, page('admin-monitor.html')].flatMap(html =>
        Array.from(html.matchAll(/<a data-team-entry [^>]*href="([^"]+)"[^>]*>/g), match => ({ href: match[1], hidden: true })));
    assert.deepEqual(links.map(link => link.href), ['/team', '/team', '/admin/team']);
    await vm.runInNewContext(source, {
        location: new URL(url),
        document: { querySelectorAll(selector) {
            if (selector === '[data-team-entry]') return links;
            assert.equal(selector, '[data-team-entry][href="/team"]');
            return links.filter(link => link.href === '/team');
        } },
        fetch: async () => ({ ok: true, json: async () => ({ enabled }) })
    });
    return links;
}

test('legacy console links before and after login use the official HTTPS square only', async () => {
    assert.match(index, /<\/form>\s*<a data-team-entry class="[^"]*team-entry-login"/);
    assert.match(index, /<nav class="product-nav"[^>]*>.*<a data-team-entry class="team-entry-nav" href="\/team" target="_blank" rel="noopener noreferrer"/);
    for (const url of ['http://121.4.78.52:8080/', 'http://www.autobgi.cn:8080/', 'https://121.4.78.52:8443/']) {
        const links = await entries(url, false);
        assert.deepEqual(links.slice(0, 2), Array(2).fill({ href: 'https://www.autobgi.cn/team', hidden: false }));
        assert.deepEqual(links[2], { href: '/admin/team', hidden: true });
    }
});

test('legacy console uses its own HTTP square when the temporary switch enables it', async () => {
    const links = await entries('http://121.4.78.52:8080/', true);
    assert.ok(links.every(link => !link.hidden));
    assert.deepEqual(links.map(link => link.href), ['/team', '/team', '/admin/team']);
});

test('other hosts and ordinary HTTPS retain same-origin availability checks', async () => {
    for (const url of ['https://www.autobgi.cn/', 'http://127.0.0.1:8080/', 'http://example.invalid:8080/']) {
        assert.ok((await entries(url, false)).every(link => link.hidden));
        const links = await entries(url, true);
        assert.ok(links.every(link => !link.hidden));
        assert.deepEqual(links.map(link => link.href), ['/team', '/team', '/admin/team']);
    }
});
