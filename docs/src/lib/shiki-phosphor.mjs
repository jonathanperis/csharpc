/**
 * Studio dark Shiki theme aligned with csharpc's #0d1016 code pane surface.
 * Every token color clears WCAG AA/AAA contrast on #0d1016.
 */
const shikiPhosphor = {
  name: 'csharpc-studio-dark',
  type: 'dark',
  colors: {
    'editor.background': '#0d1016',
    'editor.foreground': '#e4e4e7',
    'editor.selectionBackground': '#22c55e33',
    'editorLineNumber.foreground': '#64748b',
  },
  tokenColors: [
    {
      name: 'Comments',
      scope: [
        'comment',
        'punctuation.definition.comment',
        'string.quoted.docstring',
      ],
      settings: {
        foreground: '#8b949e',
        fontStyle: 'italic',
      },
    },
    {
      name: 'Keywords, storage modifiers and LLVM opcodes',
      scope: [
        'keyword',
        'keyword.control',
        'keyword.operator.word',
        'keyword.operator.new',
        'keyword.operator.expression',
        'keyword.instruction.llvm',
        'storage.modifier',
        'storage.type.function',
        'storage.type.class',
        'storage.type.struct',
        'storage.type.interface',
        'storage.type.enum',
        'storage.type.namespace',
        'storage.type.var',
        'storage.type.async',
        'entity.name.tag.yaml',
      ],
      settings: {
        foreground: '#4ade80',
      },
    },
    {
      name: 'Types, classes, structs and LLVM primitives',
      scope: [
        'entity.name.type',
        'entity.name.class',
        'entity.name.struct',
        'entity.name.interface',
        'entity.name.enum',
        'entity.name.namespace',
        'entity.other.inherited-class',
        'support.type',
        'support.class',
        'storage.type',
        'storage.type.primitive',
        'storage.type.cs',
        'storage.type.c',
        'storage.type.built-in',
        'support.type.llvm',
      ],
      settings: {
        foreground: '#38bdf8',
      },
    },
    {
      name: 'Functions, methods, tags and LLVM globals',
      scope: [
        'entity.name.function',
        'support.function',
        'meta.function-call entity.name.function',
        'variable.function',
        'entity.name.tag',
        'variable.other.global.llvm',
        'meta.preprocessor',
        'keyword.control.directive',
      ],
      settings: {
        foreground: '#93c5fd',
      },
    },
    {
      name: 'Strings, characters and paths',
      scope: [
        'string',
        'string.quoted',
        'string.template',
        'punctuation.definition.string',
        'constant.character',
        'constant.character.escape',
        'meta.attribute-selector',
      ],
      settings: {
        foreground: '#fbbf24',
      },
    },
    {
      name: 'Numbers, constants, attributes and LLVM locals',
      scope: [
        'constant.numeric',
        'constant.language',
        'constant.other',
        'support.constant',
        'entity.other.attribute-name',
        'variable.other.local.llvm',
        'variable.other.enummember',
      ],
      settings: {
        foreground: '#c4b5fd',
      },
    },
    {
      name: 'Variables, parameters and properties',
      scope: [
        'variable',
        'variable.parameter',
        'variable.other',
        'variable.other.property',
        'variable.other.object.property',
        'meta.object-literal.key',
      ],
      settings: {
        foreground: '#e4e4e7',
      },
    },
    {
      name: 'Operators and punctuation',
      scope: [
        'punctuation',
        'keyword.operator',
        'meta.brace',
        'meta.delimiter',
      ],
      settings: {
        foreground: '#94a3b8',
      },
    },
    {
      name: 'Markdown headings and bold',
      scope: [
        'markup.heading',
        'entity.name.section',
        'markup.bold',
      ],
      settings: {
        foreground: '#4ade80',
        fontStyle: 'bold',
      },
    },
    {
      name: 'Markdown inline code and links',
      scope: [
        'markup.inline.raw',
        'markup.fenced_code',
        'markup.underline.link',
      ],
      settings: {
        foreground: '#93c5fd',
      },
    },
    {
      name: 'Diff inserted',
      scope: [
        'markup.inserted',
        'meta.diff.header.to-file',
      ],
      settings: {
        foreground: '#4ade80',
      },
    },
    {
      name: 'Diff deleted and invalid tokens',
      scope: [
        'markup.deleted',
        'meta.diff.header.from-file',
        'invalid',
        'invalid.illegal',
      ],
      settings: {
        foreground: '#f87171',
      },
    },
  ],
};

export default shikiPhosphor;
