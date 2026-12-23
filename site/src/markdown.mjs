import { statSync } from 'node:fs';
import { relative, sep } from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderMermaidSVG } from 'beautiful-mermaid';
import { repository, route } from './documents.mjs';

const root = fileURLToPath(new URL('../../', import.meta.url));

function rewriteLink(node, { fileURL }) {
  if (/^(?:[a-z]+:|[\/#?])/i.test(node.url)) return;
  const target = new URL(node.url, fileURL);
  const file = relative(root, fileURLToPath(target)).split(sep).join('/');
  const suffix = target.search + target.hash;
  if (file.endsWith('.md')) {
    return { ...node, url: route(file) + suffix };
  }
  const kind = statSync(target).isDirectory() ? 'tree' : 'blob';
  return { ...node, url: repository + '/' + kind + '/main/' + encodeURI(file) + suffix };
}

export const projectMarkdown = {
  name: 'generic-mcp-docs',
  before(node, context) {
    const first = node.children[0];
    if (first?.type === 'heading' && first.depth === 1) context.removeNode(first);
  },
  link: rewriteLink,
  definition: rewriteLink,
  code(node) {
    if (node.lang !== 'mermaid') return;
    // Isolate SVG styles and IDs between diagrams, with no external font requests.
    const svg = renderMermaidSVG(node.value, { font: 'system-ui', accent: '#047857' })
      .replace(/@import url\([^\n]+\);/g, '');
    const image = Buffer.from(svg).toString('base64');
    return {
      type: 'html',
      value: '<div class="diagram" tabindex="0"><img alt="流程图" src="data:image/svg+xml;base64,' + image + '"></div>',
    };
  },
};
