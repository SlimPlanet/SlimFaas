import test from 'node:test';
import assert from 'node:assert/strict';
import { access, readFile, readdir } from 'node:fs/promises';
import path from 'node:path';
import { remark } from 'remark';
import { load } from 'cheerio';
import html from 'remark-html';
import { renderMarkdownWithHighlight } from '../src/lib/markdown.ts';
import { searchDocumentation } from '../src/lib/search.ts';
import { DOCUMENTATION_CATALOG, DOCUMENTATION_ORDER, legacyDeadLetterTarget } from '../src/lib/documentation-catalog.ts';
import { createZip } from './zip.mts';
import { renderAgentMarkdown } from './agent-markdown.mts';

test('headings have unique stable anchors and links stay on the current site', async () => {
    const raw = await remark().use(html).process('# Guide\n## Hello, World!\n## Hello, World!\n## Hello World-1\n[Tour](guided-tour.md#1-read-the-cluster-state)\n[Source](../README.md)\n![Diagram](example.png)');
    const result = await renderMarkdownWithHighlight(String(raw), 'docs/get-started.md');
    assert.deepEqual(result.headings.map(h => h.id), ['hello-world', 'hello-world-1', 'hello-world-1-1']);
    assert.match(result.contentHtml, /href="\/guided-tour#1-read-the-cluster-state"/);
    assert.match(result.contentHtml, /href="https:\/\/github.com\/SlimPlanet\/SlimFaas\/blob\/main\/README.md"/);
    assert.match(result.contentHtml, /src="\/documentation-assets\/docs\/example.png"/);
});

test('Markdown preserves examples and resolves links from nested public routes', () => {
    const source = [
        '# Sample', '[Local](get-started-local.md#install)', '[Home](home.md)',
        '[DLQ](dead-letter-queues.md#management-api)', '[Policy](../SECURITY.md)',
        '![Preview](media/live-stream/preview.gif)', '[Same page](#sample)',
        '```sh', 'echo "[literal](functions.md)"', '```',
    ].join('\n\n');
    const markdown = renderAgentMarkdown(source, 'docs/get-started-kubernetes.md');
    for (const url of [
        'https://slimfaas.dev/llms.txt', 'https://slimfaas.dev/get-started/local.md#install',
        'https://slimfaas.dev/index.md', 'https://slimfaas.dev/async-functions.md#management-api',
        'https://github.com/SlimPlanet/SlimFaas/blob/main/SECURITY.md',
        'https://slimfaas.dev/documentation-assets/docs/media/live-stream/preview.gif', '#sample',
    ]) assert.ok(markdown.includes(`(${url})`), url);
    assert.ok(markdown.includes('echo "[literal](functions.md)"'));
});

test('Mermaid source remains readable and escaped before client rendering', async () => {
    const result = await renderMarkdownWithHighlight('<pre><code class="language-mermaid">flowchart LR\n A[&lt;img onerror=x&gt;] --&gt; B</code></pre>', 'docs/how-it-works.md');
    assert.match(result.contentHtml, /data-source=/);
    assert.equal(load(result.contentHtml)('img').length, 0);
    assert.equal((result.contentHtml.match(/class="doc-diagram"/g) ?? []).length, 1);
});

test('messaging sequence diagrams use valid Mermaid syntax', async () => {
    const mermaid = (await import('mermaid')).default;
    for (const name of ['async-functions', 'streams', 'how-it-works']) {
        const source = await readFile(path.resolve(`../../docs/${name}.md`), 'utf8');
        for (const match of source.matchAll(/```mermaid\r?\n(sequenceDiagram[\s\S]*?)```/g)) {
            assert.ok(await mermaid.parse(match[1]), `Invalid sequence diagram in ${name}`);
        }
    }
});

test('legacy DLQ links target the canonical async page and preserve known fragments', async () => {
    assert.equal(legacyDeadLetterTarget(''), '/async-functions#dead-letter-queues');
    assert.equal(legacyDeadLetterTarget('#unknown'), '/async-functions#dead-letter-queues');
    const source = await readFile(path.resolve('../../docs/async-functions.md'), 'utf8');
    const raw = await remark().use(html).process(source);
    const canonical = load((await renderMarkdownWithHighlight(String(raw), 'docs/async-functions.md')).contentHtml);
    for (const fragment of ['enable-capture', 'visibility-and-dashboard-defaults', 'illustrated-example',
        'management-api', 'replay-and-recovery-guarantees', 'websocket-clients',
        'observability-and-upgrades', 'native-local-exercise']) {
        assert.equal(legacyDeadLetterTarget('#' + fragment), '/async-functions#' + fragment);
        assert.equal(canonical('[id="' + fragment + '"]').length, 1);
    }
    const links = await remark().use(html).process('[DLQ](dead-letter-queues.md)\n[API](dead-letter-queues.md#management-api)');
    const rendered = await renderMarkdownWithHighlight(String(links), 'docs/clients.md');
    assert.match(rendered.contentHtml, /href="\/async-functions#dead-letter-queues"/);
    assert.match(rendered.contentHtml, /href="\/async-functions#management-api"/);
    assert.ok(DOCUMENTATION_ORDER.includes('async-functions'));
    assert.ok(!Object.values(DOCUMENTATION_CATALOG).some(page => page.route === '/dead-letter-queues'));
});

test('the Stream tour is independent of DLQ repair and publication does not poll consumers', async () => {
    const folder = path.resolve('../../demo/bruno-slimfaas-demo/Tour/09 Streams');
    const files = (await readdir(folder)).filter(file => file.endsWith('.bru'));
    const contents = await Promise.all(files.map(file => readFile(path.join(folder, file), 'utf8')));
    assert.ok(contents.every(content => !content.includes('/data/dead-letters') && !content.includes('{{durableId}}')));
    const publish = await readFile(path.join(folder, '02 Publish once.bru'), 'utf8');
    assert.match(publish, /to\.equal\(202\)/);
    assert.doesNotMatch(publish, /bru\.sendRequest|bru\.sleep/);
    assert.match(await readFile(path.join(folder, '03 Observe both ACKs.bru'), 'utf8'), /AcknowledgedThrough >= sequence/);
    const failure = await readFile(path.resolve('../../demo/bruno-slimfaas-demo/Tour/03 Async/03 Submit controlled failure.bru'), 'utf8');
    assert.match(failure, /bru\.setVar\("durableId"/);
    assert.doesNotMatch(failure, /\/data\/streams/);
});

test('the broadcast demo wakes fibonacci3 without invoking a replica directly', async () => {
    const request = await readFile(path.resolve('../../demo/bruno-slimfaas-demo/Tour/09 Streams/05 Broadcast to ready replicas.bru'), 'utf8');
    const http = await readFile(path.resolve('../../demo/streams/streams.http'), 'utf8');
    const guide = await readFile(path.resolve('../../docs/guided-tour.md'), 'utf8');
    const broadcast = guide.split('### Broadcast to two ready replicas')[1]?.split('\n## ')[0];
    assert.ok(broadcast);
    for (const example of [request, http, broadcast]) {
        assert.doesNotMatch(example, /\/function\/fibonacci3\//);
        assert.match(example, /POST[^\n]*\/wake-function\/fibonacci3/);
        assert.match(example, /\/status-function\/fibonacci3/);
    }
});

test('search matches all terms and prioritizes titles without interpreting regex syntax', () => {
    const entries = [{ title: 'Data', url: '/data', text: 'A queue callback finishes work.' }, { title: 'Queue callbacks', url: '/functions#callbacks', text: 'Complete deferred work.' }];
    assert.equal(searchDocumentation(entries, ' QUEUE callback ')[0].url, '/functions#callbacks');
    assert.equal(searchDocumentation(entries, 'missing').length, 0);
    assert.equal(searchDocumentation(entries, '[').length, 0);
    assert.equal(searchDocumentation(entries, ' ').length, 0);
});

test('navigation includes each public document once except the home page', () => {
    assert.equal(new Set(DOCUMENTATION_ORDER).size, DOCUMENTATION_ORDER.length);
    assert.deepEqual([...DOCUMENTATION_ORDER].sort(), Object.keys(DOCUMENTATION_CATALOG).filter(id => id !== 'home').sort());
    assert.ok(!Object.values(DOCUMENTATION_CATALOG).some(page => page.route === '/mcp'));
});

test('website footer includes the Linux Foundation trademark disclaimer', async () => {
    const footer = await readFile(path.resolve('src/components/Footer.tsx'), 'utf8');
    assert.match(footer, /Copyright .+ a Series of LF Projects, LLC/);
});

test('relative Markdown links resolve and every dashboard capture is in use', async () => {
    const captures = path.resolve('../../docs/images/dashboard');
    const unused = new Set(await filesUnder(captures));
    const sources = Object.values(DOCUMENTATION_CATALOG).map(entry => entry.sourcePath);
    for (const sourcePath of [...sources, 'docs/dashboard-validation.md']) {
        const source = path.resolve('../..', sourcePath);
        const parsed = await remark().use(html).process(await readFile(source, 'utf8'));
        const $ = load(String(parsed));
        for (const element of $('a[href], img[src]').toArray()) {
            const value = $(element).attr(element.tagName === 'img' ? 'src' : 'href')!;
            if (/^(?:[a-z][a-z\d+.-]*:|\/\/|#|\/)/i.test(value)) continue;
            const target = path.resolve(path.dirname(source), decodeURIComponent(value.split(/[?#]/)[0]));
            await access(target).catch(() => assert.fail(`${sourcePath}: missing ${value}`));
            unused.delete(target);
        }
    }
    assert.deepEqual([...unused].map(file => path.relative(captures, file)), [], 'Unreferenced dashboard captures');
});

test('linked screenshots and animations use the same local assets as inline images', async () => {
    const source = '<a href="images/dashboard/view.png">View</a><a href="images/dashboard/queue.gif">Play</a>';
    const { contentHtml } = await renderMarkdownWithHighlight(source, 'docs/user-interface.md');
    const $ = load(contentHtml);
    assert.deepEqual($('a').map((_, link) => $(link).attr('href')).get(), [
        '/documentation-assets/docs/images/dashboard/view.png', '/documentation-assets/docs/images/dashboard/queue.gif',
    ]);
});

test('ZIP entries have predictable contents and offsets', () => {
    const content = Buffer.from('hello');
    const zip = createZip([{ name: 'collection/hello.txt', content }]);
    const nameLength = zip.readUInt16LE(26);
    assert.equal(zip.readUInt32LE(0), 0x04034b50);
    assert.equal(zip.subarray(30 + nameLength, 30 + nameLength + 5).toString(), 'hello');
    assert.equal(zip.readUInt32LE(14), 0x3610a686); // Known CRC32 of hello.
    const end = zip.length - 22;
    assert.equal(zip.readUInt32LE(end), 0x06054b50);
    assert.equal(zip.readUInt32LE(zip.readUInt32LE(end + 16)), 0x02014b50);
    assert.deepEqual(zip, createZip([{ name: 'collection/hello.txt', content }]));
});

async function filesUnder(directory: string): Promise<string[]> {
    const result: string[] = [];
    for (const entry of await readdir(directory, { withFileTypes: true })) {
        const file = path.join(directory, entry.name);
        if (entry.isDirectory()) result.push(...await filesUnder(file));
        else result.push(file);
    }
    return result;
}

test('registered public route patterns have an API entry and a Bruno example', async () => {
    const repository = path.resolve('../..');
    const reference = await readFile(path.join(repository, 'docs/api-reference.md'), 'utf8');
    const requests = await Promise.all((await filesUnder(path.join(repository, 'demo/bruno-slimfaas-demo'))).filter(file => file.endsWith('.bru')).map(file => readFile(file, 'utf8')));
    const urls = requests.flatMap(request => [...request.matchAll(/url: \{\{baseUrl\}\}([^\s]*)/g)].map(match => match[1].split('?')[0]));
    const routes = new Set<string>();
    for (const folder of ['Endpoints', 'Data', 'PromQL', 'WebSocket']) {
        for (const file of (await filesUnder(path.join(repository, 'src/SlimFaas', folder))).filter(file => file.endsWith('.cs'))) {
            const source = await readFile(file, 'utf8');
            const prefix = source.match(/MapGroup\("([^"]*)"\)/)?.[1] ?? '';
            for (const match of source.matchAll(/\b(app|group)\.Map(?:Get|Post|Delete|Put|Patch|Methods)?\(\s*"([^"]*)"/g)) {
                if (match[2].startsWith('/internal/')) continue;
                routes.add((match[1] === 'group' ? prefix : '') + match[2]);
            }
        }
    }
    assert.ok(routes.size > 30);
    for (const route of routes) {
        assert.ok(reference.includes('`' + route + '`'), `Missing API reference for ${route}`);
        const expression = new RegExp('^' + route.replace(/[.*+?^$()|[\]\\]/g, '\\$&').replace(/\{\\\*\\\*\w+\}/g, '.+').replace(/\{\w+\}/g, '[^/]+') + '$');
        assert.ok(urls.some(url => expression.test(url)), `Missing Bruno request for ${route}`);
    }
});

test('the homepage shows two pod readings and keeps their routing decisions readable without color', async () => {
    const source = await readFile('../../docs/home.md', 'utf8');
    const raw = await remark().use(html).process(source);
    const $ = load((await renderMarkdownWithHighlight(String(raw), 'docs/home.md')).contentHtml);
    const pods = $('.pod-routing__pod');
    assert.equal(pods.length, 2);
    assert.match(pods.first().text(), /Pod A.*Full.*1\/1 slots used.*Checked every 250 ms/);
    assert.match(pods.last().text(), /Pod B.*1 slot free.*1\/2 slots used.*Checked every 1 s/);
    assert.deepEqual(pods.find('.pod-routing__gauge[aria-hidden=true]').map((_, bar) =>
        $(bar).attr('style')).get(), ['--used: 1; --slots: 1', '--used: 1; --slots: 2']);
});

test('pod gauges leave ordinary quotations, links and other pages intact', async () => {
    const example = '> **Pod A** · 1/1 slots used · Checked every 250 ms\n>\n> **Pod B** · 1/2 slots used · Checked every 1 s';
    const home = await remark().use(html).process([
        '> A note.', example.replace('1/2', '3/2'), example.replace('1/1', '1/0'),
        example.replace('1/2', '[1/2](guided-tour.md)'),
    ].join('\n\n'));
    const $ = load((await renderMarkdownWithHighlight(String(home), 'docs/home.md')).contentHtml);
    assert.equal($('blockquote').length, 4);
    assert.equal($('blockquote a').attr('href'), '/guided-tour');
    const raw = await remark().use(html).process(example);
    const other = await renderMarkdownWithHighlight(String(raw), 'docs/functions.md');
    assert.equal(load(other.contentHtml)('blockquote').length, 1);
});

test('home film has a static reduced-motion preview, a direct MP4 fallback and English captions', async () => {
    const source = await readFile('../../docs/home.md', 'utf8');
    const raw = await remark().use(html).process(source);
    const { contentHtml } = await renderMarkdownWithHighlight(String(raw), 'docs/home.md');
    const $ = load(contentHtml);
    const preview = $('.dashboard-film__preview');
    const video = $('.dashboard-film__player');
    assert.match(preview.attr('href')!, /dashboard\.mp4$/);
    assert.equal(preview.attr('href'), video.attr('src'));
    assert.equal(preview.find('source[media="(prefers-reduced-motion: reduce)"]').attr('srcset'), video.attr('poster'));
    assert.match(preview.find('img').attr('src')!, /preview\.gif$/);
    assert.equal(video.attr('preload'), 'none');
    assert.match(video.find('track[kind=captions][srclang=en]').attr('src')!, /captions\.vtt$/);
    assert.equal($('a[href$="/transcript.txt"]').length, 1);
    assert.deepEqual($('a[href*="/dashboard.mp4#t="]').map((_, a) =>
        $(a).attr('href')!.split('#')[1]).get(), ['t=21', 't=52.7', 't=88.6']);
    assert.equal($('a[href="/films/penguin.html"]').length, 1);
    for (const ext of ['html', 'mjs', 'mp3']) await access('public/films/penguin.' + ext);
    for (const film of ['house.mp4', 'house-fr.mp4']) {
        assert.match($(`a[href$="/${film}"]`).attr('href')!,
            /^https:\/\/raw\.githubusercontent\.com\/SlimPlanet\/SlimFaas\/[a-f0-9]{40}\/docs\/media\/live-stream\//);
    }
    assert.equal($('.start-cards__link').length, 3);
    assert.equal($('a[href="/autoscaling#http-demand"]').length, 1);
});
