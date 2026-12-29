import { defineConfig } from 'astro/config';
import { rehypeHeadingIds } from '@astrojs/markdown-remark';
import sitemap from '@astrojs/sitemap';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import shikiPhosphor from './src/lib/shiki-phosphor.mjs';
import {
  rehypeCodeChrome,
  rehypeGithubAlerts,
  rehypeHeadingAnchors,
  rehypeTableWrap,
} from './src/lib/rehype-docs.mjs';
import { isLegacyRedirectUrl } from './src/lib/redirects.mjs';

const isProd = process.env.NODE_ENV === 'production';
const base = isProd ? '/csharpc' : '';
const docsDir = path.dirname(fileURLToPath(import.meta.url));
const repoDir = path.dirname(docsDir);
const repoBlob = 'https://github.com/jonathanperis/csharpc/blob/main/';
const repoTree = 'https://github.com/jonathanperis/csharpc/tree/main/';

/** The site route of a markdown file under docs/ ("testing.md" → /docs/testing/, "README.md" → /docs/). */
export function routeOf(relative) {
  const slug = relative.replace(/\.md$/, '').replace(/(^|\/)README$/, '');
  return `${base}/docs/${slug ? slug.toLowerCase() + '/' : ''}`;
}

/**
 * The docs are written to be read on GitHub, with relative links between them (`testing.md#ci`) and into the
 * repository (`../src/runtime/eh.c`). On the site a link to another document goes to its page, and a link to
 * anything else in the repository goes to GitHub, so both readings keep working from the same files.
 */
function rehypeRepoLinks() {
  return (tree, file) => {
    const from = file.path ? path.dirname(file.path) : docsDir;
    const visit = (node) => {
      if (node.type === 'element' && node.tagName === 'a' && typeof node.properties?.href === 'string') {
        const href = node.properties.href;
        if (!/^(?:[a-z]+:|#|\/)/i.test(href)) {
          const [target, hash = ''] = href.split('#');
          const absolute = path.resolve(from, decodeURIComponent(target));
          const anchor = hash ? '#' + hash : '';
          if (absolute.startsWith(docsDir + path.sep) && absolute.endsWith('.md')) {
            node.properties.href = routeOf(path.relative(docsDir, absolute).split(path.sep).join('/')) + anchor;
          } else if (absolute.startsWith(repoDir)) {
            const relative = path.relative(repoDir, absolute).split(path.sep).join('/');
            node.properties.href = (/\.[a-z0-9]+$/i.test(relative) ? repoBlob : repoTree) + relative + anchor;
          }
        }
      }
      node.children?.forEach(visit);
    };
    visit(tree);
  };
}

export default defineConfig({
  integrations: [
    sitemap({
      filter: (page) => !page.endsWith('/404/') && !isLegacyRedirectUrl(page),
      serialize(item) {
        const url = item.url;
        let priority = 0.7;
        if (url === 'https://jonathanperis.dev/csharpc/' || url === 'https://jonathanperis.dev/') {
          priority = 1.0;
        } else if (
          url.endsWith('/docs/') ||
          url.endsWith('/reference/') ||
          url.includes('/reference/') ||
          url.endsWith('/docs/getting-started/') ||
          url.endsWith('/docs/cli-reference/') ||
          url.endsWith('/docs/drop-in/') ||
          url.endsWith('/docs/webassembly/') ||
          url.endsWith('/docs/capabilities/') ||
          url.endsWith('/docs/benchmarks/') ||
          url.endsWith('/codebase/')
        ) {
          priority = 0.9;
        } else if (url.includes('/docs/adr/')) {
          priority = 0.7;
        } else if (url.includes('/docs/')) {
          priority = 0.8;
        }
        return { ...item, lastmod: new Date().toISOString(), priority };
      },
    }),
  ],
  output: 'static',
  outDir: 'out',
  site: 'https://jonathanperis.dev',
  base: isProd ? '/csharpc' : '/',
  trailingSlash: 'always',
  // One small stylesheet: inline it so each page is a single request.
  build: { inlineStylesheets: 'always' },
  markdown: {
    rehypePlugins: [
      rehypeHeadingIds,
      rehypeRepoLinks,
      rehypeHeadingAnchors,
      rehypeCodeChrome,
      rehypeTableWrap,
      rehypeGithubAlerts,
    ],
    shikiConfig: { theme: shikiPhosphor, wrap: false },
  },
});
