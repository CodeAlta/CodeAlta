// The words of selection comments (commenting on selected text in chat messages),
// in the five languages after English (es, fr, de, ja, zh-CN), merged into `localization.ts`. English is the key.
type Row = readonly [string, string, string, string, string];

export const selectionCommentMessages = {
  "Copy Markdown": ["Copiar Markdown", "Copier en Markdown", "Markdown kopieren", "Markdown をコピー", "复制 Markdown"],
  "Comment on selection": ["Comentar la selección", "Commenter la sélection", "Auswahl kommentieren", "選択範囲にコメント", "评论所选内容"],
  "Comment on selected text": ["Comentar el texto seleccionado", "Commenter le texte sélectionné", "Ausgewählten Text kommentieren", "選択したテキストにコメント", "评论所选文本"],
  "1 comment": ["1 comentario", "1 commentaire", "1 Kommentar", "1 件のコメント", "1 条评论"],
  "Pending comments": ["Comentarios pendientes", "Commentaires en attente", "Ausstehende Kommentare", "保留中のコメント", "待发送的评论"],
  "Clear all": ["Borrar todo", "Tout effacer", "Alle löschen", "すべて削除", "全部清除"],
  "Remove all pending comments": ["Eliminar todos los comentarios pendientes", "Supprimer tous les commentaires en attente", "Alle ausstehenden Kommentare entfernen", "保留中のコメントをすべて削除", "移除所有待发送的评论"],
  "Jump to the text": ["Ir al texto", "Aller au texte", "Zum Text springen", "テキストへ移動", "跳转到文本"],
  "Write a comment… Enter saves · Esc cancels": ["Escribe un comentario… Enter guarda · Esc cancela", "Écrivez un commentaire… Entrée enregistre · Échap annule", "Kommentar schreiben … Eingabe speichert · Esc bricht ab", "コメントを入力… Enter で保存 · Esc で取り消し", "输入评论… Enter 保存 · Esc 取消"],
  "Comments and message are {length} characters; the limit is {limit}.": ["Los comentarios y el mensaje tienen {length} caracteres; el límite es {limit}.", "Les commentaires et le message font {length} caractères ; la limite est de {limit}.", "Kommentare und Nachricht haben {length} Zeichen; das Limit liegt bei {limit}.", "コメントとメッセージは {length} 文字です（上限は {limit} 文字）。", "评论和消息共 {length} 个字符；上限为 {limit} 个字符。"],
  "Maximum {count} comments per message reached.": ["Se alcanzó el máximo de {count} comentarios por mensaje.", "Limite maximale de {count} commentaires atteinte.", "Das Maximum von {count} Kommentaren wurde erreicht.", "コメントの上限（{count} 件）に達しました。", "已达到 {count} 条评论上限。"],
  "Selection actions": ["Acciones de selección", "Actions sur la sélection", "Auswahlaktionen", "選択操作", "选择操作"],
} as const satisfies Record<string, Row>;
