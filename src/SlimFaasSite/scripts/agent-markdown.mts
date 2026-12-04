import { remark } from 'remark';
import gfm from 'remark-gfm';
import {
    DOCUMENTATION_CATALOG, DOCUMENTATION_GROUPS, SITE_ORIGIN, markdownRoute,
} from '../src/lib/documentation-catalog.ts';
import { rewriteRelativeUrl } from '../src/lib/markdown.ts';

const pages = Object.values(DOCUMENTATION_CATALOG);
const processor = remark().use(gfm, { tablePipeAlign: false }).data('settings', { fences: true, bullet: '-' });
type MarkdownNode = ReturnType<typeof processor.parse>['children'][number];

export function documentationIndex(): string {
    const lines = [
        '# SlimFaas',
        '',
        '> SlimFaas runs HTTP functions, jobs and event-driven workloads on Kubernetes, Docker Compose or local processes.',
        '',
        '## Overview',
        '',
    ];
    function addPage(page: typeof pages[number]) {
        lines.push(`- [${page.title}](${SITE_ORIGIN}${markdownRoute(page.route)}): ${page.description}`);
    }
    addPage(DOCUMENTATION_CATALOG.home);
    for (const group of DOCUMENTATION_GROUPS) {
        lines.push('', `## ${group.label}`, '');
        for (const id of group.ids) addPage(DOCUMENTATION_CATALOG[id]);
    }
    return lines.join('\n') + '\n';
}

export function renderAgentMarkdown(content: string, sourcePath: string): string {
    const tree = processor.parse(content);
    function rewrite(node: MarkdownNode) {
        if ('url' in node) {
            const resolved = rewriteRelativeUrl(node.url, sourcePath, node.type === 'image' ? 'asset' : 'link');
            if (resolved.startsWith('/') && !resolved.startsWith('//')) {
                const url = new URL(resolved, SITE_ORIGIN);
                const page = pages.find(entry => entry.route === url.pathname);
                if (page) url.pathname = markdownRoute(page.route);
                node.url = url.href;
            } else {
                node.url = resolved;
            }
        }
        if ('children' in node) node.children.forEach(rewrite);
    }
    tree.children.forEach(rewrite);
    const index = `> [Complete SlimFaas documentation index](${SITE_ORIGIN}/llms.txt)`;
    return `${index}\n\n${processor.stringify(tree)}`;
}
