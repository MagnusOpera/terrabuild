import {existsSync, readdirSync} from 'node:fs';
import path from 'node:path';
import type {SidebarsConfig} from '@docusaurus/plugin-content-docs';

const extensionLabels: Record<string, string> = {
  fscript: 'FScript',
  openapi: 'OpenAPI',
};

const extensionLabel = (name: string) =>
  extensionLabels[name] ??
  name
    .split(/[-_]/)
    .map((part) => part.charAt(0).toUpperCase() + part.slice(1))
    .join(' ');

const extensionDocsDirectory = path.join(
  process.cwd(),
  'site-docs',
  'extensions',
);

const extensionSidebarItems = existsSync(extensionDocsDirectory)
  ? readdirSync(extensionDocsDirectory, {withFileTypes: true})
      .filter(
        (entry) =>
          entry.isDirectory() &&
          existsSync(path.join(extensionDocsDirectory, entry.name, 'index.md')),
      )
      .sort((left, right) => left.name.localeCompare(right.name))
      .map((entry) => ({
        type: 'category' as const,
        label: extensionLabel(entry.name),
        link: {
          type: 'doc' as const,
          id: `extensions/${entry.name}/index`,
        },
        items: readdirSync(path.join(extensionDocsDirectory, entry.name), {
          withFileTypes: true,
        })
          .filter(
            (file) =>
              file.isFile() &&
              file.name.endsWith('.md') &&
              file.name !== 'index.md',
          )
          .map((file) => file.name.slice(0, -'.md'.length))
          .sort((left, right) => left.localeCompare(right))
          .map((operation) => `extensions/${entry.name}/${operation}`),
      }))
  : [];

const sidebars: SidebarsConfig = {
  docs: [
    {
      type: 'doc',
      id: 'index',
      className: 'tb-sidebar-hidden-item',
    },
    {
      type: 'category',
      label: 'Start here',
      link: {type: 'doc', id: 'getting-started/index'},
      items: [
        'getting-started/how-it-works',
        'getting-started/why-terrabuild',
      ],
    },
    {
      type: 'category',
      label: 'Learn by doing',
      items: [
        'getting-started/install',
        'getting-started/quick-start',
        'getting-started/existing-repository',
        'getting-started/scaffolding',
        'getting-started/environments',
        'getting-started/customization',
      ],
    },
    {
      type: 'category',
      label: 'Coordinate delivery',
      items: [
        'getting-started/deployment',
        'getting-started/advanced-scenarios',
      ],
    },
    {
      type: 'category',
      label: 'Insights',
      link: {type: 'doc', id: 'insights/index'},
      items: [
        'insights/delivery-record',
        'insights/environments-and-releases',
        'insights/pulse',
        'getting-started/insights',
      ],
    },
    {
      type: 'category',
      label: 'Concepts and policies',
      collapsed: true,
      items: [
        'getting-started/key-concepts',
        'getting-started/graph',
        'getting-started/tasks',
        'getting-started/target-policies',
        'getting-started/caching',
        'getting-started/batch',
        'workspace/phase',
      ],
    },
    {
      type: 'html',
      value: '<div style="margin-top:1.75rem;font-weight:700;color:var(--ifm-heading-color);">Reference</div>',
      defaultStyle: true,
    },
    'getting-started/glossary',
    {
      type: 'category',
      label: 'Usage',
      link: {type: 'doc', id: 'usage/index'},
      items: [
        {
          type: 'category',
          label: 'Run targets',
          items: ['usage/run', 'usage/serve', 'usage/logs'],
        },
        {
          type: 'category',
          label: 'Understand changes',
          items: ['usage/explain', 'usage/discover', 'usage/impact', 'usage/compare'],
        },
        {
          type: 'category',
          label: 'Workspace and local tools',
          items: [
            'usage/scaffold',
            'usage/console',
            'usage/clear',
            'usage/prune',
            'usage/version',
          ],
        },
        {
          type: 'category',
          label: 'Connect to Insights',
          items: ['usage/login', 'usage/logout'],
        },
      ],
    },
    {
      type: 'category',
      label: 'Syntax',
      link: {type: 'doc', id: 'syntax/index'},
      items: [
        'syntax/vscode',
        'syntax/comments',
        'syntax/block',
        'syntax/attribute',
        'syntax/identifier',
      ],
    },
    {
      type: 'category',
      label: 'Expression',
      link: {type: 'doc', id: 'expression/index'},
      items: [
        'expression/types',
        'expression/variables',
        'expression/functions',
        'expression/predefined-variables',
      ],
    },
    {
      type: 'category',
      label: 'Workspace',
      link: {type: 'doc', id: 'workspace/index'},
      items: [
        'workspace/workspace',
        'workspace/locals',
        'workspace/variable',
        'workspace/extension',
        'workspace/target',
      ],
    },
    {
      type: 'category',
      label: 'Project',
      link: {type: 'doc', id: 'project/index'},
      items: [
        'project/project',
        'project/locals',
        'project/extension',
        'project/target',
      ],
    },
    {
      type: 'category',
      label: 'Console',
      link: {type: 'doc', id: 'console/index'},
      items: [
        'console/graph',
      ],
    },
    {
      type: 'category',
      label: 'Extensions',
      link: {type: 'doc', id: 'extensions/index'},
      items: extensionSidebarItems,
    },
    {
      type: 'category',
      label: 'Extensibility',
      link: {type: 'doc', id: 'extensibility/index'},
      items: [
        {
          type: 'link',
          label: 'FScript documentation ↗',
          href: 'https://fscript.magnusopera.io/',
        },
        'extensibility/script',
        'extensibility/types',
        'extensibility/functions',
        'extensibility/container',
      ],
    },
    'whats-new',
    'troubleshooting',
    {
      type: 'html',
      value: '<div style="margin-top:1.75rem;font-weight:700;color:var(--ifm-heading-color);">More</div>',
      defaultStyle: true,
    },
    {
      type: 'link',
      label: 'Insights',
      href: 'https://insights.magnusopera.io',
    },
    {
      type: 'link',
      label: 'Magnus Opera',
      href: 'https://magnusopera.io',
    },
  ],
};

export default sidebars;
