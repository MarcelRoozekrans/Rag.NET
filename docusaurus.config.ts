import { themes as prismThemes } from 'prism-react-renderer';
import type { Config } from '@docusaurus/types';
import type * as Preset from '@docusaurus/preset-classic';

const config: Config = {
  title: 'Rag.NET',
  tagline: 'A modular RAG pipeline library for .NET built on Microsoft.Extensions.AI',
  favicon: 'img/favicon.ico',

  // Points at the account that actually owns the repository. It read `rag-net` until the site was
  // deployed: the RAG-Net organisation exists but owns no repositories, so nothing could publish
  // from it, and the 2026-08-08 design left the value alone rather than half-correct it —
  // "changing it without knowing the answer would replace an obviously wrong value with a plausibly
  // wrong one". The answer is now chosen, so these match where the code is.
  //
  // organizationName and projectName decide the deployment target; url and baseUrl decide the
  // absolute links the built site emits. All four have to agree or the site builds clean and links
  // off-site.
  url: 'https://marcelroozekrans.github.io',
  baseUrl: '/Rag.NET/',

  organizationName: 'MarcelRoozekrans',
  projectName: 'Rag.NET',

  onBrokenLinks: 'throw',
  onBrokenMarkdownLinks: 'warn',

  markdown: {
    mermaid: true,
  },

  themes: ['@docusaurus/theme-mermaid'],

  presets: [
    [
      'classic',
      {
        docs: {
          routeBasePath: '/',
          sidebarPath: './sidebars.ts',
          // Was github.com/rag-net/... — the same stale organisation the url and organizationName
          // carried. It is worth calling out separately because it fails differently: those two
          // break the site's own absolute links, which is loud, while this one renders an "Edit
          // this page" control on EVERY page that 404s, which nobody notices until a contributor
          // clicks it.
          editUrl: 'https://github.com/MarcelRoozekrans/Rag.NET/edit/main/docs/',

          // `plans/**` was already excluded; `planning/**` was not, and the two are the same kind
          // of thing. Without it the site publishes ROADMAP, STATE, CONVENTIONS, MILESTONE and the
          // five milestone backlogs as pages beside the guide — internal working state presented as
          // product documentation. They stay readable in the repository, where they belong.
          //
          // The pre-push-review pattern is belt and braces: those artefacts are removed and
          // git-ignored, but a local build still sees any that are sitting untracked in the working
          // tree, and `npm run build` should agree with what CI publishes.
          //
          // `reference/features.md` joins them for the same reason, and it is the one entry that
          // is a single file rather than a tree. It is titled "Feature Backlog" and reads like
          // one: rows carry phase numbers, issue ids and verification status, and its preamble
          // states what a `✅ Done` row must carry "since Milestone 6.0". That is a working
          // ledger the project keeps against itself, not an answer to a reader asking what the
          // library does — and it was published beside the guide, where the only page a newcomer
          // could mistake for a feature list was the one written for maintainers.
          //
          // It stays exactly where it is on disk. Moving it would invalidate the path named in
          // three test files, the ROADMAP's historical entries and STATE — and those entries are
          // a log of what happened, not text to be rewritten when a file moves. The README still
          // links it as a repository document, which is what it now is.
          //
          // `design/**` holds the brand mark's working record — LOGO.md and its contact sheet, the
          // measurements and critique the mark was signed off against. Same kind of thing as
          // `plans/`: a record the project keeps against itself, not an answer to a reader.
          //
          // `adr/**` holds the product's architecture decisions: records for maintainers, like
          // `plans/`, kept in the repository and in the product line's decision log.
          exclude: [
            'adr/**',
            'plans/**',
            'planning/**',
            'design/**',
            'pre-push-review-*.md',
            'reference/features.md',
          ],
        },
        blog: false,
        theme: {
          customCss: './src/css/custom.css',
        },
      } satisfies Preset.Options,
    ],
  ],

  themeConfig: {
    navbar: {
      title: 'Rag.NET',
      // A verdigris-resolved copy of assets/brand/logo-mark.svg: the navbar shows it through an
      // <img>, where currentColor has no inherited colour and would render black. See
      // docs/design/LOGO.md § Misuse.
      logo: {
        alt: 'Rag.NET',
        src: 'img/logo.svg',
      },
      items: [
        {
          type: 'docSidebar',
          sidebarId: 'guideSidebar',
          position: 'left',
          label: 'Docs',
        },
        {
          href: 'https://github.com/MarcelRoozekrans/Rag.NET',
          label: 'GitHub',
          position: 'right',
        },
      ],
    },
    footer: {
      style: 'dark',
      links: [
        {
          title: 'Docs',
          items: [
            { label: 'Getting Started', to: '/getting-started' },
            { label: 'Architecture', to: '/guide/architecture' },
          ],
        },
        {
          title: 'More',
          items: [
            {
              label: 'GitHub',
              href: 'https://github.com/MarcelRoozekrans/Rag.NET',
            },
          ],
        },
      ],
      copyright: `Copyright © ${new Date().getFullYear()} Rag.NET. Built with Docusaurus.`,
    },
    prism: {
      theme: prismThemes.github,
      darkTheme: prismThemes.dracula,
      additionalLanguages: ['csharp', 'bash', 'json', 'yaml'],
    },
    mermaid: {
      theme: { light: 'neutral', dark: 'dark' },
      // Mermaid 12 made ELK and the `neo` look the defaults and cut flowchart label wrapping from
      // 200px to 120px, which re-lays out, restyles and re-wraps every diagram on this site. These
      // keep the layout, style and label width the diagrams were written for.
      options: { layout: 'dagre', look: 'classic', flowchart: { wrappingWidth: 200 } },
    },
  } satisfies Preset.ThemeConfig,
};

export default config;
