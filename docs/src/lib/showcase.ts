// Build-time loader and zero-dependency syntax highlighter for real compiler showcase artifacts.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

export type ShowcaseTabId = 'ir' | 'asm' | 'elf' | 'checksec' | 'csproj';
export type ShowcaseLang = 'llvm' | 'asm' | 'text' | 'xml';

export type ElfSection = {
  name: string;
  bytes: number;
  pct: number;
  role: string;
};

export type ShowcaseCallout = {
  id: string;
  label: string;
  detail: string;
  csLines: number[];
  irLines: number[];
  asmLines: number[];
};

export type ShowcaseTab = {
  id: ShowcaseTabId;
  label: string;
  lang: ShowcaseLang;
  code: string;
  html: string;
  caption: string;
};

export type ShowcaseExample = {
  id: string;
  label: string;
  category: string;
  featured: boolean;
  title: string;
  summary: string;
  fileName: string;
  command: string;
  csharpCode: string;
  csharpHtml: string;
  stdout: string;
  binaryBytes: number;
  binaryKiB: number;
  aotCompareLabel: string;
  highlightMetric: string;
  elfSections: ElfSection[];
  callouts: ShowcaseCallout[];
  views: ShowcaseTab[];
};

export type ShowcaseData = {
  compilerCommit: string;
  generatedAt: string;
  examples: ShowcaseExample[];
};

type RawShowcaseTab = Omit<ShowcaseTab, 'html'>;
type RawShowcaseExample = Omit<ShowcaseExample, 'csharpHtml' | 'views'> & {
  views: RawShowcaseTab[];
};
type RawShowcaseData = {
  compilerCommit: string;
  generatedAt: string;
  examples: RawShowcaseExample[];
};

function resolveDataPath(): string {
  const candidates = [
    path.resolve(process.cwd(), 'src/data/showcase.json'),
    path.resolve(process.cwd(), 'docs/src/data/showcase.json'),
    fileURLToPath(new URL('../data/showcase.json', import.meta.url)),
  ];
  for (const candidate of candidates) {
    if (fs.existsSync(candidate)) return candidate;
  }
  throw new Error(`showcase.ts: missing generated artifact file (checked ${candidates.join(', ')})`);
}

function escapeHtml(text: string): string {
  return text
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;');
}

function tok(cls: string, text: string): string {
  return `<span class="${cls}">${escapeHtml(text)}</span>`;
}

const CS_KEYWORDS = new Set([
  'abstract',
  'and',
  'as',
  'async',
  'await',
  'break',
  'case',
  'checked',
  'class',
  'closed',
  'const',
  'continue',
  'default',
  'else',
  'enum',
  'extension',
  'false',
  'file',
  'for',
  'foreach',
  'get',
  'if',
  'in',
  'init',
  'interface',
  'internal',
  'is',
  'nameof',
  'namespace',
  'new',
  'not',
  'null',
  'or',
  'out',
  'params',
  'private',
  'protected',
  'public',
  'readonly',
  'record',
  'ref',
  'return',
  'scoped',
  'sealed',
  'set',
  'sizeof',
  'stackalloc',
  'static',
  'struct',
  'switch',
  'throw',
  'true',
  'typeof',
  'unchecked',
  'using',
  'var',
  'void',
  'when',
  'while',
]);

const CS_TYPES = new Set([
  'bool',
  'byte',
  'char',
  'decimal',
  'double',
  'float',
  'int',
  'long',
  'nint',
  'nuint',
  'object',
  'sbyte',
  'short',
  'string',
  'uint',
  'ulong',
  'ushort',
]);

function highlightCSharp(code: string): string {
  let out = '';
  let i = 0;
  let prevWord = '';
  let prevNonSpace = '';
  const n = code.length;

  while (i < n) {
    const ch = code[i];

    // Leading line-start attribute like [MethodImpl(...)]
    if ((i === 0 || code[i - 1] === '\n')) {
      const rest = code.slice(i);
      const attrMatch = rest.match(/^([ \t]*)(\[[A-Za-z_][^\n\]]*\])/);
      if (attrMatch) {
        out += escapeHtml(attrMatch[1]) + tok('tok-dir', attrMatch[2]);
        i += attrMatch[0].length;
        prevWord = '';
        prevNonSpace = ']';
        continue;
      }
      const ppMatch = rest.match(/^([ \t]*)(#[^\n]*)/);
      if (ppMatch) {
        out += escapeHtml(ppMatch[1]) + tok('tok-dir', ppMatch[2]);
        i += ppMatch[0].length;
        prevWord = '';
        prevNonSpace = '#';
        continue;
      }
    }

    if (ch === '/' && code[i + 1] === '/') {
      const end = code.indexOf('\n', i);
      const slice = end === -1 ? code.slice(i) : code.slice(i, end);
      out += tok('tok-cmt', slice);
      i += slice.length;
      continue;
    }

    if (ch === '/' && code[i + 1] === '*') {
      const end = code.indexOf('*/', i + 2);
      const slice = end === -1 ? code.slice(i) : code.slice(i, end + 2);
      out += tok('tok-cmt', slice);
      i += slice.length;
      continue;
    }

    // String literals: $"...", @"...", "...", "..."u8
    if (
      ch === '"' ||
      ((ch === '$' || ch === '@') && code[i + 1] === '"') ||
      (ch === '$' && code[i + 1] === '@' && code[i + 2] === '"')
    ) {
      const m = code.slice(i).match(/^(?:\$@?|@)?("(?:\\.|[^"\\])*"(?:u8)?)/);
      if (m) {
        out += tok('tok-str', m[0]);
        i += m[0].length;
        prevWord = '';
        prevNonSpace = '"';
        continue;
      }
    }

    // Char literals
    if (ch === "'") {
      const m = code.slice(i).match(/^'(?:\\.|[^'\\])'/);
      if (m) {
        out += tok('tok-str', m[0]);
        i += m[0].length;
        prevWord = '';
        prevNonSpace = "'";
        continue;
      }
    }

    // Numbers
    if (ch >= '0' && ch <= '9') {
      const m = code.slice(i).match(/^(?:0x[0-9a-fA-F_]+|\d[\d_]*(?:\.\d[\d_]*)?(?:[eE][+-]?\d+)?[mMfFdDlLuU]*)/);
      if (m) {
        out += tok('tok-num', m[0]);
        i += m[0].length;
        prevWord = '';
        prevNonSpace = '0';
        continue;
      }
    }

    // Identifiers & keywords
    if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || ch === '_') {
      const m = code.slice(i).match(/^[A-Za-z_][A-Za-z0-9_]*/)!;
      const word = m[0];
      const afterIdx = i + word.length;
      let j = afterIdx;
      while (j < n && (code[j] === ' ' || code[j] === '\t')) j++;
      const nextChar = code[j] ?? '';

      if (prevWord === 'new') {
        out += tok('tok-type', word);
      } else if (CS_KEYWORDS.has(word)) {
        out += tok('tok-kw', word);
      } else if (CS_TYPES.has(word)) {
        out += tok('tok-type', word);
      } else if (nextChar === '(') {
        out += tok('tok-fn', word);
      } else if (prevNonSpace !== '.' && /^[A-Z]/.test(word)) {
        out += tok('tok-type', word);
      } else {
        out += escapeHtml(word);
      }

      i += word.length;
      prevWord = word;
      prevNonSpace = word[word.length - 1];
      continue;
    }

    // Multi-char & single-char operators
    const opMatch = code.slice(i).match(/^(?:=>|==|!=|<=|>=|&&|\|\||\?\?|\.\.|[+\-*/%=<>!&|^?:])/);
    if (opMatch) {
      out += tok('tok-op', opMatch[0]);
      i += opMatch[0].length;
      prevWord = '';
      prevNonSpace = opMatch[0][opMatch[0].length - 1];
      continue;
    }

    out += escapeHtml(ch);
    if (ch !== ' ' && ch !== '\t' && ch !== '\n' && ch !== '\r') {
      prevWord = '';
      prevNonSpace = ch;
    }
    i++;
  }

  return out;
}

const LLVM_DIRS = new Set([
  'attributes',
  'datalayout',
  'define',
  'declare',
  'source_filename',
  'target',
  'triple',
]);

const LLVM_TYPES = /^(?:i\d+|void|ptr|label|metadata|float|double|half|bfloat|x86_fp80)$/;

const LLVM_KEYWORDS = new Set([
  'add',
  'align',
  'alloca',
  'and',
  'ashr',
  'bitcast',
  'br',
  'call',
  'catch',
  'ccc',
  'cleanup',
  'constant',
  'eq',
  'exact',
  'external',
  'fastcc',
  'fcmp',
  'getelementptr',
  'global',
  'icmp',
  'inbounds',
  'internal',
  'inttoptr',
  'invoke',
  'landingpad',
  'load',
  'local_unnamed_addr',
  'lshr',
  'mul',
  'musttail',
  'ne',
  'nocapture',
  'nonnull',
  'noundef',
  'nsw',
  'nuw',
  'oeq',
  'one',
  'or',
  'personality',
  'phi',
  'private',
  'ptrtoint',
  'readnone',
  'readonly',
  'resume',
  'ret',
  'sdiv',
  'select',
  'sext',
  'sge',
  'sgt',
  'shl',
  'sle',
  'slt',
  'store',
  'sub',
  'switch',
  'tail',
  'to',
  'trunc',
  'udiv',
  'uge',
  'ugt',
  'ule',
  'ult',
  'unnamed_addr',
  'unreachable',
  'unwind',
  'writeonly',
  'x',
  'xor',
  'zext',
]);

const LLVM_CONSTS = new Set(['false', 'null', 'poison', 'true', 'undef', 'zeroinitializer']);

function highlightLlvm(code: string): string {
  let out = '';
  let i = 0;
  const n = code.length;

  while (i < n) {
    const ch = code[i];

    // Comments
    if (ch === ';') {
      const end = code.indexOf('\n', i);
      const slice = end === -1 ? code.slice(i) : code.slice(i, end);
      out += tok('tok-cmt', slice);
      i += slice.length;
      continue;
    }

    // Label at start of line (e.g. "entry:", "isinst.check:")
    if (i === 0 || code[i - 1] === '\n') {
      const lbl = code.slice(i).match(/^[A-Za-z0-9_.$]+:/);
      if (lbl) {
        out += tok('tok-dir', lbl[0]);
        i += lbl[0].length;
        continue;
      }
    }

    // Globals (@name or @"quoted")
    if (ch === '@') {
      const m = code.slice(i).match(/^@(?:[A-Za-z0-9_.$\\-]+|"(?:\\.|[^"])*")/);
      if (m) {
        out += tok('tok-fn', m[0]);
        i += m[0].length;
        continue;
      }
    }

    // SSA values (%name or %"quoted")
    if (ch === '%') {
      const m = code.slice(i).match(/^%(?:[A-Za-z0-9_.$\\-]+|"(?:\\.|[^"])*")/);
      if (m) {
        out += tok('tok-reg', m[0]);
        i += m[0].length;
        continue;
      }
    }

    // Metadata / attribute group refs (!30, !tbaa, #3)
    if (ch === '!' || ch === '#') {
      const m = code.slice(i).match(/^(?:!\d+|![A-Za-z_][A-Za-z0-9_.]*|#\d+)/);
      if (m) {
        out += tok('tok-dir', m[0]);
        i += m[0].length;
        continue;
      }
    }

    // Strings
    if (ch === '"' || (ch === 'c' && code[i + 1] === '"')) {
      const m = code.slice(i).match(/^c?"(?:\\.|[^"\\])*"/);
      if (m) {
        out += tok('tok-str', m[0]);
        i += m[0].length;
        continue;
      }
    }

    // Signed/unsigned integer or hex constants
    if ((ch >= '0' && ch <= '9') || (ch === '-' && code[i + 1] >= '0' && code[i + 1] <= '9')) {
      const m = code.slice(i).match(/^-?(?:0x[0-9a-fA-F]+|\d+(?:\.\d+)?)/);
      if (m) {
        out += tok('tok-num', m[0]);
        i += m[0].length;
        continue;
      }
    }

    // Words
    if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || ch === '_') {
      const m = code.slice(i).match(/^[A-Za-z_][A-Za-z0-9_.]*/)!;
      const word = m[0];
      if (LLVM_DIRS.has(word)) {
        out += tok('tok-dir', word);
      } else if (LLVM_TYPES.test(word)) {
        out += tok('tok-type', word);
      } else if (LLVM_KEYWORDS.has(word)) {
        out += tok('tok-kw', word);
      } else if (LLVM_CONSTS.has(word)) {
        out += tok('tok-num', word);
      } else {
        out += escapeHtml(word);
      }
      i += word.length;
      continue;
    }

    if (ch === '=' || ch === '<' || ch === '>') {
      out += tok('tok-op', ch);
      i++;
      continue;
    }

    out += escapeHtml(ch);
    i++;
  }

  return out;
}

function highlightAsmLine(line: string): string {
  // Symbol header line: 0000000000017020 <__csp__CN7Program4EvalEN4ExprE>:
  const hdr = line.match(/^([0-9a-fA-F]+)(\s+)(<[^>]+>)(:.*)$/);
  if (hdr) {
    return (
      tok('tok-num', hdr[1]) +
      escapeHtml(hdr[2]) +
      tok('tok-fn', hdr[3]) +
      tok('tok-op', hdr[4])
    );
  }

  let out = '';
  let i = 0;
  let seenMnemonic = false;
  const n = line.length;

  // Leading instruction address: "   17020:"
  const addrMatch = line.match(/^(\s*)([0-9a-fA-F]+:)/);
  if (addrMatch) {
    out += escapeHtml(addrMatch[1]) + tok('tok-cmt', addrMatch[2]);
    i = addrMatch[0].length;
  }

  while (i < n) {
    const ch = line[i];

    // Trailing objdump annotation comment (# 0x38960 <...>)
    if (ch === '#') {
      out += tok('tok-cmt', line.slice(i));
      break;
    }

    // Registers (%rax, %xmm0, %r15)
    if (ch === '%') {
      const m = line.slice(i).match(/^%[a-z0-9]+/);
      if (m) {
        out += tok('tok-reg', m[0]);
        i += m[0].length;
        continue;
      }
    }

    // Branch / call target annotations (<...>)
    if (ch === '<') {
      const m = line.slice(i).match(/^<[^>]+>/);
      if (m) {
        out += tok('tok-fn', m[0]);
        i += m[0].length;
        continue;
      }
    }

    // Immediates and hex displacements ($0x68, 0x10, -0x1475f)
    if (
      ch === '$' ||
      (ch >= '0' && ch <= '9') ||
      (ch === '-' && line[i + 1] >= '0' && line[i + 1] <= '9')
    ) {
      const m = line.slice(i).match(/^\$?-?(?:0x[0-9a-fA-F]+|\d+)/);
      if (m) {
        out += tok('tok-num', m[0]);
        i += m[0].length;
        continue;
      }
    }

    // First identifier after address is the opcode mnemonic
    if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || ch === '_') {
      const m = line.slice(i).match(/^[A-Za-z_][A-Za-z0-9_]*/)!;
      if (!seenMnemonic) {
        seenMnemonic = true;
        out += tok('tok-kw', m[0]);
      } else {
        out += escapeHtml(m[0]);
      }
      i += m[0].length;
      continue;
    }

    if (ch === '(' || ch === ')' || ch === ',' || ch === '*' || ch === '+') {
      out += tok('tok-op', ch);
      i++;
      continue;
    }

    out += escapeHtml(ch);
    i++;
  }

  return out;
}

function highlightAsm(code: string): string {
  return code.split('\n').map(highlightAsmLine).join('\n');
}

function highlightXml(code: string): string {
  let out = '';
  let i = 0;
  let inTag = false;
  const n = code.length;

  while (i < n) {
    const ch = code[i];

    if (code.startsWith('<!--', i)) {
      const end = code.indexOf('-->', i + 4);
      const slice = end === -1 ? code.slice(i) : code.slice(i, end + 3);
      out += tok('tok-cmt', slice);
      i += slice.length;
      continue;
    }

    if (ch === '<') {
      const m = code.slice(i).match(/^<\/?[A-Za-z0-9_.:-]+/);
      if (m) {
        out += tok('tok-dir', m[0]);
        i += m[0].length;
        inTag = true;
        continue;
      }
    }

    if (inTag) {
      if (ch === '>' || (ch === '/' && code[i + 1] === '>')) {
        const end = ch === '/' ? '/>' : '>';
        out += tok('tok-dir', end);
        i += end.length;
        inTag = false;
        continue;
      }
      if (ch === '"') {
        const m = code.slice(i).match(/^"[^"]*"/);
        if (m) {
          out += tok('tok-str', m[0]);
          i += m[0].length;
          continue;
        }
      }
      if (ch === '=') {
        out += tok('tok-op', '=');
        i++;
        continue;
      }
      if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || ch === '_') {
        const m = code.slice(i).match(/^[A-Za-z_:][A-Za-z0-9_.:-]*/)!;
        out += tok('tok-type', m[0]);
        i += m[0].length;
        continue;
      }
      out += escapeHtml(ch);
      i++;
      continue;
    }

    // Outside tags: highlight booleans and commands/numbers gently
    if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || ch === '_') {
      const m = code.slice(i).match(/^[A-Za-z_][A-Za-z0-9_.-]*/)!;
      const word = m[0];
      if (word === 'true' || word === 'false') {
        out += tok('tok-kw', word);
      } else {
        out += escapeHtml(word);
      }
      i += word.length;
      continue;
    }

    out += escapeHtml(ch);
    i++;
  }

  return out;
}

const CHECKSEC_PASS = new Set(['yes', 'full', 'PASS', 'IBT', 'SHSTK', 'BTI', 'PAC']);
const CHECKSEC_MUTED = new Set(['no', 'partial']);
const CHECKSEC_LABELS = new Set([
  'binary',
  'PIE',
  'RELRO',
  'NX',
  'canary',
  'FORTIFY',
  'CET',
  'RPATH',
  'separate',
  'code',
  'pages',
  'ELF',
  'bytes',
  'KiB',
]);

function highlightText(code: string): string {
  return code
    .split('\n')
    .map((line) => {
      const trimmed = line.trim();
      if (trimmed.startsWith('#')) return tok('tok-cmt', line);
      if (/^\|[-|:]+\|$/.test(trimmed)) return tok('tok-cmt', line);

      let out = '';
      let i = 0;
      const n = line.length;
      while (i < n) {
        const ch = line[i];
        if (ch === '#') {
          out += tok('tok-cmt', line.slice(i));
          break;
        }
        if (ch === '|') {
          out += tok('tok-op', '|');
          i++;
          continue;
        }
        if (ch >= '0' && ch <= '9') {
          const m = line.slice(i).match(/^\d+(?:[.,]\d+)?[KM]?/);
          if (m) {
            out += tok('tok-num', m[0]);
            i += m[0].length;
            continue;
          }
        }
        if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || ch === '_') {
          const m = line.slice(i).match(/^[A-Za-z_][A-Za-z0-9_-]*/)!;
          const word = m[0];
          if (CHECKSEC_PASS.has(word)) out += tok('tok-kw', word);
          else if (CHECKSEC_MUTED.has(word)) out += tok('tok-cmt', word);
          else if (CHECKSEC_LABELS.has(word)) out += tok('tok-dir', word);
          else out += escapeHtml(word);
          i += word.length;
          continue;
        }
        out += escapeHtml(ch);
        i++;
      }
      return out;
    })
    .join('\n');
}

function wrapNumberedLines(html: string): string {
  const rawLines = html.split('\n');
  const openTags: string[] = [];
  const wrapped = rawLines.map((line, idx) => {
    const prefix = openTags.join('');
    // Track open/close <span> tags across multiline tokens so every line stays valid HTML.
    const tagRe = /<\/?span(?:\s+class="[^"]*")?>/g;
    for (const m of line.matchAll(tagRe)) {
      if (m[0] === '</span>') openTags.pop();
      else openTags.push(m[0]);
    }
    const suffix = '</span>'.repeat(openTags.length);
    const ln = idx + 1;
    return `<span class="sc-line" data-line="${ln}"><span class="sc-ln" aria-hidden="true">${ln}</span><span class="sc-src">${prefix}${line || ' '}${suffix}</span></span>`;
  });
  return wrapped.join('');
}

export function highlightCode(code: string, lang: 'cs' | ShowcaseLang): string {
  let body: string;
  switch (lang) {
    case 'cs':
      body = highlightCSharp(code);
      break;
    case 'llvm':
      body = highlightLlvm(code);
      break;
    case 'asm':
      body = highlightAsm(code);
      break;
    case 'xml':
      body = highlightXml(code);
      break;
    case 'text':
      body = highlightText(code);
      break;
  }
  return `<pre class="sc-pre"><code class="sc-code">${wrapNumberedLines(body)}</code></pre>`;
}

function assertString(val: unknown, label: string): string {
  if (typeof val !== 'string' || val.length === 0) {
    throw new Error(`showcase.ts: expected non-empty string for ${label}`);
  }
  return val;
}

function assertNumber(val: unknown, label: string): number {
  if (typeof val !== 'number' || !Number.isFinite(val)) {
    throw new Error(`showcase.ts: expected finite number for ${label}`);
  }
  return val;
}

let cachedShowcase: ShowcaseData | undefined;

export async function loadShowcase(): Promise<ShowcaseData> {
  if (cachedShowcase) return cachedShowcase;
  const dataPath = resolveDataPath();
  const raw = JSON.parse(fs.readFileSync(dataPath, 'utf8')) as RawShowcaseData;
  const compilerCommit = assertString(raw.compilerCommit, 'compilerCommit');
  const generatedAt = assertString(raw.generatedAt, 'generatedAt');
  if (!Array.isArray(raw.examples) || raw.examples.length < 4) {
    throw new Error('showcase.ts: expected >= 4 generated showcase examples');
  }

  const examples: ShowcaseExample[] = raw.examples.map((ex, idx) => {
    const id = assertString(ex.id, `examples[${idx}].id`);
    const csharpCode = assertString(ex.csharpCode, `${id}.csharpCode`);
    if (!Array.isArray(ex.views) || ex.views.length === 0) {
      throw new Error(`showcase.ts: ${id} has no output views`);
    }
    const views: ShowcaseTab[] = ex.views.map((v, vIdx) => {
      const code = assertString(v.code, `${id}.views[${vIdx}].code`);
      return {
        id: v.id,
        label: assertString(v.label, `${id}.views[${vIdx}].label`),
        lang: v.lang,
        code,
        html: highlightCode(code, v.lang),
        caption: assertString(v.caption, `${id}.views[${vIdx}].caption`),
      };
    });

    return {
      id,
      label: assertString(ex.label, `${id}.label`),
      category: assertString(ex.category, `${id}.category`),
      featured: Boolean(ex.featured),
      title: assertString(ex.title, `${id}.title`),
      summary: assertString(ex.summary, `${id}.summary`),
      fileName: assertString(ex.fileName, `${id}.fileName`),
      command: assertString(ex.command, `${id}.command`),
      csharpCode,
      csharpHtml: highlightCode(csharpCode, 'cs'),
      stdout: assertString(ex.stdout, `${id}.stdout`),
      binaryBytes: assertNumber(ex.binaryBytes, `${id}.binaryBytes`),
      binaryKiB: assertNumber(ex.binaryKiB, `${id}.binaryKiB`),
      aotCompareLabel: assertString(ex.aotCompareLabel, `${id}.aotCompareLabel`),
      highlightMetric: assertString(ex.highlightMetric, `${id}.highlightMetric`),
      elfSections: Array.isArray(ex.elfSections) ? ex.elfSections : [],
      callouts: Array.isArray(ex.callouts) ? ex.callouts : [],
      views,
    };
  });

  cachedShowcase = { compilerCommit, generatedAt, examples };
  return cachedShowcase;
}
