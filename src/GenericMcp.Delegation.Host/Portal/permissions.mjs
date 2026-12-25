// The gateway can return HTTP 200 for a partial aggregate. Only report a complete
// connection after comparing the actual names with this PAT's explicit grants.
export function matchesCatalog(grants, page) {
  if (!Array.isArray(grants) || grants.length === 0 || !Array.isArray(page?.tools) ||
      page.nextCursor || page.tools.length !== grants.length) return false;
  const names = new Set(grants.map(g => g.name));
  return names.size === grants.length && page.tools.every(t =>
    typeof t?.name === 'string' && names.delete(t.name));
}
