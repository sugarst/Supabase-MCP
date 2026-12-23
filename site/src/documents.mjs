export const repository = 'https://github.com/sugarst/Supabase-MCP';
export const base = process.env.MCP_DOCS === '1' ? '/docs' : '';
export const output = base ? 'dist-example' : 'dist';

export const readmes = {
  'README.md': 'index',
  'deploy/k3s/README.md': 'deployment',
  'src/GenericMcp.Core/README.md': 'core',
  'src/GenericMcp.Tools/Generated/README.md': 'generated',
};

// Share route generation between the Astro loader and Markdown links.
export function slug(file) {
  const path = base ? file.replace(/^docs\//, 'guides/') : file;
  return readmes[file] ?? path.replace(/\.md$/, '').replace(/\s+/g, '-').toLowerCase();
}

export function route(file) {
  const id = slug(file).replace(/(^|\/)index$/, '');
  return base + (id ? '/' + id + '/' : '/');
}
