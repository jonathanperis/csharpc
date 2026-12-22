/**
 * Build-time HAST (rehype) enhancements for documentation Markdown.
 * All docs/*.md files remain plain GitHub-readable Markdown; the site adds
 * heading permalinks, code block chrome, scrollable/sticky tables, and
 * GitHub-style alert callouts here at build time.
 */

const BOX_DRAWING_RE = /[┌┐└┘├┤┬┴┼─│▶▼◀▲═║╔╗╚╝]/;
const ALERT_RE = /^\s*\[!(NOTE|TIP|IMPORTANT|WARNING|CAUTION)\](?:\r?\n|$)/i;

const LANG_LABELS = {
  llvm: 'LLVM IR',
  csharp: 'C#',
  cs: 'C#',
  c: 'C',
  cpp: 'C++',
  sh: 'sh',
  bash: 'bash',
  shell: 'sh',
  zsh: 'sh',
  powershell: 'powershell',
  xml: 'xml',
  csproj: 'csproj',
  json: 'json',
  yaml: 'yaml',
  yml: 'yaml',
  toml: 'toml',
  md: 'markdown',
  markdown: 'markdown',
  diff: 'diff',
  il: 'IL',
  cil: 'IL',
  msil: 'IL',
  asm: 'asm',
  wat: 'wat',
};

function textOf(node) {
  if (!node) return '';
  if (node.type === 'text') return node.value || '';
  if (Array.isArray(node.children)) return node.children.map(textOf).join('');
  return '';
}

function hasClass(node, name) {
  const cls = node?.properties?.className;
  if (Array.isArray(cls)) return cls.includes(name);
  if (typeof cls === 'string') return cls.split(/\s+/).includes(name);
  return false;
}

function detectLanguage(preNode) {
  const fromPre = preNode.properties?.dataLanguage ?? preNode.properties?.['data-language'];
  if (typeof fromPre === 'string' && fromPre.trim()) {
    return fromPre.trim().toLowerCase();
  }
  const codeNode = preNode.children?.find((c) => c.type === 'element' && c.tagName === 'code');
  const cls = codeNode?.properties?.className;
  const list = Array.isArray(cls) ? cls : typeof cls === 'string' ? cls.split(/\s+/) : [];
  for (const item of list) {
    const m = /^language-(.+)$/i.exec(item);
    if (m) return m[1].toLowerCase();
  }
  return '';
}

/** Appends hover/focus `#` permalink anchors to h2, h3, and h4 headings with IDs. */
export function rehypeHeadingAnchors() {
  return (tree) => {
    const visit = (node) => {
      if (
        node.type === 'element' &&
        (node.tagName === 'h2' || node.tagName === 'h3' || node.tagName === 'h4') &&
        typeof node.properties?.id === 'string' &&
        node.properties.id.length > 0
      ) {
        const already = node.children?.some((c) => c.type === 'element' && hasClass(c, 'heading-anchor'));
        if (!already) {
          const label = textOf(node).trim();
          node.children = node.children || [];
          node.children.push({
            type: 'element',
            tagName: 'a',
            properties: {
              className: ['heading-anchor'],
              href: `#${node.properties.id}`,
              ariaLabel: label ? `Permalink to ${label}` : 'Permalink to section',
            },
            children: [{ type: 'text', value: '#' }],
          });
        }
        return;
      }
      node.children?.forEach(visit);
    };
    visit(tree);
  };
}

/** Wraps fenced code blocks in a terminal frame with language badge and copy button. */
export function rehypeCodeChrome() {
  return (tree) => {
    const walk = (parent) => {
      if (!Array.isArray(parent.children)) return;
      for (let i = 0; i < parent.children.length; i++) {
        const node = parent.children[i];
        if (node.type !== 'element') continue;
        if (hasClass(node, 'code-frame')) continue;

        if (node.tagName === 'pre') {
          const rawLang = detectLanguage(node);
          const isPlain = !rawLang || rawLang === 'plaintext' || rawLang === 'text';
          const content = textOf(node);
          const isDiagram = isPlain && BOX_DRAWING_RE.test(content);
          const label = isDiagram
            ? 'diagram'
            : LANG_LABELS[rawLang] || (isPlain ? 'text' : rawLang.toLowerCase());

          parent.children[i] = {
            type: 'element',
            tagName: 'div',
            properties: {
              className: ['code-frame'],
              dataLang: rawLang || 'text',
              ...(isDiagram ? { dataDiagram: 'true' } : {}),
            },
            children: [
              {
                type: 'element',
                tagName: 'div',
                properties: { className: ['code-frame-bar'] },
                children: [
                  {
                    type: 'element',
                    tagName: 'span',
                    properties: { className: ['code-lang'] },
                    children: [{ type: 'text', value: label }],
                  },
                  {
                    type: 'element',
                    tagName: 'button',
                    properties: {
                      type: 'button',
                      className: ['code-copy'],
                      dataCopyCode: '',
                      ariaLabel: `Copy ${label.toLowerCase()} block`,
                    },
                    children: [{ type: 'text', value: 'Copy' }],
                  },
                ],
              },
              node,
            ],
          };
          continue;
        }

        walk(node);
      }
    };
    walk(tree);
  };
}

/** Wraps tables in a keyboard-scrollable container; marks tall tables (>12 body rows) for sticky thead. */
export function rehypeTableWrap() {
  return (tree) => {
    const walk = (parent) => {
      if (!Array.isArray(parent.children)) return;
      for (let i = 0; i < parent.children.length; i++) {
        const node = parent.children[i];
        if (node.type !== 'element') continue;
        if (hasClass(node, 'table-scroll')) continue;

        if (node.tagName === 'table') {
          const tbody = node.children?.find((c) => c.type === 'element' && c.tagName === 'tbody');
          const rowSource = tbody?.children ?? node.children ?? [];
          const rowCount = rowSource.filter((c) => c.type === 'element' && c.tagName === 'tr').length;

          parent.children[i] = {
            type: 'element',
            tagName: 'div',
            properties: {
              className: ['table-scroll'],
              tabIndex: 0,
              role: 'region',
              ariaLabel: 'Scrollable table',
              ...(rowCount > 12 ? { dataTall: 'true' } : {}),
            },
            children: [node],
          };
          continue;
        }

        walk(node);
      }
    };
    walk(tree);
  };
}

/** Converts GitHub-style alert blockquotes (`> [!NOTE]`, etc.) into semantic callout panels. */
export function rehypeGithubAlerts() {
  return (tree) => {
    const visit = (node) => {
      if (node.type === 'element' && node.tagName === 'blockquote' && Array.isArray(node.children)) {
        const pIndex = node.children.findIndex((c) => c.type === 'element' && c.tagName === 'p');
        if (pIndex >= 0) {
          const firstP = node.children[pIndex];
          const firstChild = firstP.children?.[0];
          if (firstChild?.type === 'text') {
            const match = ALERT_RE.exec(firstChild.value);
            if (match) {
              const kind = match[1].toLowerCase();
              const label = match[1][0].toUpperCase() + match[1].slice(1).toLowerCase();
              const rest = firstChild.value.slice(match[0].length);
              if (rest.length > 0) {
                firstChild.value = rest;
              } else {
                firstP.children.shift();
                if (firstP.children[0]?.type === 'element' && firstP.children[0].tagName === 'br') {
                  firstP.children.shift();
                }
                if (firstP.children[0]?.type === 'text') {
                  firstP.children[0].value = firstP.children[0].value.replace(/^\r?\n/, '');
                }
              }
              if (!firstP.children.some((c) => c.type !== 'text' || c.value.trim().length > 0)) {
                node.children.splice(pIndex, 1);
              }
              node.tagName = 'aside';
              node.properties = {
                ...(node.properties || {}),
                className: ['callout', `callout--${kind}`],
                ariaLabel: label,
              };
              node.children.unshift({
                type: 'element',
                tagName: 'div',
                properties: { className: ['callout-title'] },
                children: [{ type: 'text', value: label }],
              });
            }
          }
        }
      }
      node.children?.forEach(visit);
    };
    visit(tree);
  };
}
