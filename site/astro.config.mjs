import { defineConfig } from 'astro/config';
import { satteri } from '@astrojs/markdown-satteri';
import starlight from '@astrojs/starlight';
import { base, output, repository } from './src/documents.mjs';
import { projectMarkdown } from './src/markdown.mjs';

export default defineConfig({
  site: base ? 'https://mcp.example.invalid:30443' : undefined,
  base: base || '/',
  outDir: './' + output,
  cacheDir: base ? './node_modules/.astro-example' : './node_modules/.astro',
  markdown: { processor: satteri({ mdastPlugins: [projectMarkdown] }) },
  integrations: [
    starlight({
      title: 'GenericMcp 文档',
      locales: { root: { label: '简体中文', lang: 'zh-CN' } },
      social: [{ icon: 'github', label: 'GitHub', href: repository }],
      markdown: { processedDirs: ['../'] },
      sidebar: [
        { label: '项目概览', slug: 'index' },
        { label: '设计与实践', items: [{ autogenerate: { directory: '../docs' } }] },
        { label: '部署与组件', items: ['deployment', 'core', 'generated'] },
      ],
      customCss: ['./src/docs.css'],
    }),
  ],
});
