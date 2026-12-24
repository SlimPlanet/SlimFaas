import hljs from 'highlight.js';
import { load, type CheerioAPI } from 'cheerio';
import path from 'path';
import { getPublicRouteForSource, legacyDeadLetterTarget } from './documentation-catalog.ts';

export interface DocumentationHeading { id: string; text: string; level: number }

const REPOSITORY_BLOB_URL = 'https://github.com/SlimPlanet/SlimFaas/blob/main';

function formatFreeSlots(free: number): string {
    if (free === 0) return 'Full';
    return free === 1 ? '1 slot free' : `${free} slots free`;
}

function renderPodComparison($: CheerioAPI) {
    // Keep the example readable as plain Markdown on GitHub and in /index.md.
    $('body > blockquote').each((_, element) => {
        const quote = $(element);
        const rows = quote.children('p');
        if (rows.length !== 2 || quote.children().length !== 2 || rows.find(':not(strong)').length) return;
        const readings = rows.toArray().map(row =>
            $(row).text().match(/^(Pod [AB]) · (\d{1,2})\/([1-9]\d?) slots used · (Checked every \d+ (?:ms|s))$/));
        if (readings[0]?.[1] !== 'Pod A' || readings[1]?.[1] !== 'Pod B') return;

        const figure = $('<figure class="pod-routing" aria-label="HTTP request slots and scrape intervals"></figure>');
        for (const [, pod, used, limit, interval] of [readings[0], readings[1]]) {
            const free = Number(limit) - Number(used);
            if (free < 0) return;
            const panel = $('<div class="pod-routing__pod"></div>').appendTo(figure);
            if (!free) panel.addClass('pod-routing__pod--full');
            $('<div class="pod-routing__header"></div>').append(
                $('<strong></strong>').text(pod),
                $('<span class="pod-routing__status"></span>').text(formatFreeSlots(free)),
            ).appendTo(panel);
            panel.append(
                $('<b class="pod-routing__value"></b>').text(`${used}/${limit}`), ' slots used',
                $('<span class="pod-routing__gauge" aria-hidden="true"></span>').attr('style', `--used: ${used}; --slots: ${limit}`),
                $('<span class="pod-routing__interval"></span>').text(interval),
            );
        }
        quote.replaceWith(figure);
    });
}

function isRelativeUrl(value: string): boolean {
    return !/^(?:[a-z][a-z\d+.-]*:|\/\/|#|\/)/i.test(value);
}

export function rewriteRelativeUrl(
    value: string,
    sourcePath: string,
    target: 'link' | 'asset',
): string {
    if (target === 'link' && value.startsWith('https://slimfaas.dev/')) {
        return value.slice('https://slimfaas.dev'.length);
    }
    if (!isRelativeUrl(value)) {
        return value;
    }

    const match = value.match(/^([^?#]*)([?#].*)?$/);
    if (!match || !match[1]) {
        return value;
    }

    const resolvedPath = path.posix.normalize(
        path.posix.join(path.posix.dirname(sourcePath), match[1]),
    );
    const suffix = match[2] ?? '';
    if (target === 'link' && resolvedPath === 'docs/dead-letter-queues.md') {
        return legacyDeadLetterTarget(suffix);
    }
    if (resolvedPath === 'demo/bruno-slimfaas-demo.zip') {
        return `/downloads/slimfaas-demo.zip${suffix}`;
    }
    const publicRoute = getPublicRouteForSource(resolvedPath);

    if (publicRoute !== undefined) {
        return `${publicRoute}${suffix}`;
    }

    if (target === 'asset' || resolvedPath.startsWith('docs/images/') || resolvedPath.startsWith('docs/media/live-stream/')) {
        return `/documentation-assets/${resolvedPath}${suffix}`;
    }
    return `${REPOSITORY_BLOB_URL}/${resolvedPath}${suffix}`;
}

export async function renderMarkdownWithHighlight(
    rawHtml: string,
    sourcePath: string,
): Promise<{ contentHtml: string; headings: DocumentationHeading[] }> {
    const $ = load(rawHtml);
    const headings: DocumentationHeading[] = [];
    const usedIds = new Set<string>();
    $('h1, h2, h3, h4, h5, h6').each((_, element) => {
        const text = $(element).text();
        const base = text.toLowerCase().replace(/[^\p{L}\p{N}\p{M}_\-\s]/gu, '').replace(/\s/g, '-') || 'section';
        let id = base;
        for (let suffix = 1; usedIds.has(id); suffix++) id = `${base}-${suffix}`;
        usedIds.add(id);
        $(element).attr('id', id);
        const level = Number(element.tagName.slice(1));
        if (level === 2 || level === 3) headings.push({ id, text, level });
    });

    $('pre code.language-mermaid').each((_, el) => {
        const code = $(el).text();
        const $pre = $(el).parent('pre');

        const $div = $('<div></div>').addClass('doc-diagram').attr('data-source', code).text(code);
        $pre.replaceWith($div);
    });

    $('pre code').each((_, element) => {
        $(element).parent('pre').addClass('code-block');
        const code = $(element).text();
        const language = $(element).attr('class')?.match(/language-([\w-]+)/)?.[1];
        const result = language && hljs.getLanguage(language)
            ? hljs.highlight(code, { language }) : hljs.highlightAuto(code);
        $(element).html(result.value);
        $(element).addClass('hljs');
    });

    $('table').each((_, el) => {
        const $table = $(el);
        if (!$table.parent().hasClass('doc-table')) {
            $table.wrap(
                '<div class="doc-table" role="region" aria-label="Scrollable table" tabindex="0"></div>'
            );
        }
    });

    $('a[href]').each((_, element) => {
        const href = $(element).attr('href');
        if (href) {
            $(element).attr('href', rewriteRelativeUrl(href, sourcePath, 'link'));
        }
    });

    $('img[src]').each((_, element) => {
        const src = $(element).attr('src');
        if (src) {
            $(element).attr('src', rewriteRelativeUrl(src, sourcePath, 'asset'));
        }
    });

    $('ul').each((_, element) => {
        const links = $(element).children('li').find('a');
        if (links.length === 3 && links.toArray().every(link =>
            /^\/get-started\/(kubernetes|local|docker-compose)$/.test($(link).attr('href') ?? ''))) {
            $(element).addClass('start-cards');
            $(element).children('li').addClass('start-cards__item');
            links.addClass('start-cards__link');
        }
    });

    if (sourcePath === 'docs/home.md') {
        renderPodComparison($);
        const media = '/documentation-assets/docs/media/live-stream';
        const preview = $(`a[href="${media}/dashboard.mp4"]`).has('img');
        if (preview.length) {
            preview.addClass('dashboard-film__preview').attr('aria-label', 'Play the narrated Live Stream dashboard demo');
            const image = preview.find('img').attr({ width: '800', height: '450', alt: '' });
            image.wrap('<picture></picture>').before($('<source>').attr({
                media: '(prefers-reduced-motion: reduce)', srcset: `${media}/poster.webp`,
            }));
            preview.append('<span class="dashboard-film__play">▶ Play narrated demo</span>');
            preview.parent().addClass('dashboard-film').append(
                $('<video controls playsinline preload="none" hidden class="dashboard-film__player"></video>')
                    .attr({ src: `${media}/dashboard.mp4`, poster: `${media}/poster.webp`, 'aria-label': 'Live Stream dashboard demo' })
                    .append($('<track>').attr({ kind: 'captions', srclang: 'en', label: 'English', src: `${media}/captions.vtt` })),
            );
        }
        const heading = $('h2').filter((_, element) => $(element).text() === 'CNCF & Community');
        if (heading.length) {
            heading.nextUntil('h2').addBack().wrapAll($('<section></section>').addClass('community').attr('aria-labelledby', heading.attr('id')!));
            heading.addClass('community__title');
            const section = heading.parent();
            section.find('img').addClass('community__logo');
            section.find('ul').addClass('community__links');
            section.find('a').addClass('community__link');
        }
    }

    return { contentHtml: $('body').html() ?? '', headings };
}
