// The words of selection quoting and Copy Markdown in chat messages,
// in the five languages after English (es, fr, de, ja, zh-CN), merged into `localization.ts`. English is the key.
type Row = readonly [string, string, string, string, string];

export const selectionCommentMessages = {
  "Quote": ["Citar", "Citer", "Zitieren", "引用", "引用"],
  "Quote selection": ["Citar la selección", "Citer la sélection", "Auswahl zitieren", "選択範囲を引用", "引用所选内容"],
  "Copy Markdown": ["Copiar Markdown", "Copier en Markdown", "Markdown kopieren", "Markdown をコピー", "复制 Markdown"],
  "Selection actions": ["Acciones de selección", "Actions sur la sélection", "Auswahlaktionen", "選択操作", "选择操作"],
} as const satisfies Record<string, Row>;
