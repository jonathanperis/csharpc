/**
 * Custom Shiki dark theme aligned with csharpc's forest-obsidian phosphor palette.
 * Background matches --surface-0 (#06110a); every token color clears WCAG AA/AAA on #06110a.
 */
const shikiPhosphor = {
  name: 'csharpc-phosphor',
  type: 'dark',
  colors: {
    'editor.background': '#06110a',
    'editor.foreground': '#dcedde',
    'editor.selectionBackground': '#17860044',
    'editorLineNumber.foreground': '#78967c',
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
        foreground: '#78967c',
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
        foreground: '#74d56a',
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
        foreground: '#56d3da',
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
        foreground: '#9fe69b',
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
        foreground: '#fdc44f',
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
        foreground: '#9e9ffd',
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
        foreground: '#dcedde',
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
        foreground: '#aac2ac',
      },
    },
    {
      name: 'Markdown headings and shell prompts',
      scope: [
        'markup.heading',
        'entity.name.section',
        'markup.bold',
      ],
      settings: {
        foreground: '#74d56a',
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
        foreground: '#9fe69b',
      },
    },
    {
      name: 'Diff inserted',
      scope: [
        'markup.inserted',
        'meta.diff.header.to-file',
      ],
      settings: {
        foreground: '#74d56a',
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
        foreground: '#fc7182',
      },
    },
  ],
};

export default shikiPhosphor;
