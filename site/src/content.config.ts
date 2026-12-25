import { readFileSync } from 'node:fs';
import { basename, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { defineCollection } from 'astro:content';
import { glob } from 'astro/loaders';
import { docsSchema } from '@astrojs/starlight/schema';
import { readmes, slug } from './documents.mjs';

// Keep the project overview and milestones in reading order.
const sections = [
  'access', '通用MCP', '第一阶段', 'SOP', 'MRTR', '外挂',
  '第二阶段-架构', '第二阶段-隔离', '第二阶段-P0', '第二阶段-P1', '发布检查',
];

export const collections = {
  docs: defineCollection({
    loader: glob({
      base: '../',
      pattern: [...Object.keys(readmes), 'docs/**/*.md'],
      generateId({ entry, base, data }) {
        // Existing repository documents use an H1 instead of YAML frontmatter.
        const source = readFileSync(join(fileURLToPath(base), entry), 'utf8');
        data.title ??= source.trimStart().match(/^#\s+(.+)/)?.[1] ?? basename(entry, '.md');
        const order = sections.findIndex(prefix => entry.startsWith('docs/' + prefix));
        if (order >= 0) data.sidebar ??= { order };
        return slug(entry);
      },
    }),
    schema: docsSchema(),
  }),
};
