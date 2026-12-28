export const repository = 'https://github.com/sugarst/Supabase-MCP';
export const base = process.env.MCP_DOCS_GATEWAY === '1' ? '/docs' : '';
export const output = base ? 'dist-gateway' : 'dist';

export const readmes = {
  'README.md': 'index',
  'README.en.md': 'english',
  'CONTRIBUTING.md': 'contributing',
  'SECURITY.md': 'security',
  'THIRD_PARTY_NOTICES.md': 'licenses',
  'deploy/k3s/README.md': 'deployment',
  'deploy/k3s/overlays/README.md': 'deployment/isolated',
  'src/GenericMcp.Core/README.md': 'core',
  'templates/README.md': 'business-templates',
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
