// The words of the attachments window of a session, in the five languages after English (es, fr, de, ja, zh-CN), merged into
// the dictionary of `localization.ts`. English is the key.
type Row = readonly [string, string, string, string, string];

export const sessionAttachmentMessages = {
  "Attachments": ["Adjuntos", "Pièces jointes", "Anhänge", "添付ファイル", "附件"],
  "Session Attachments": ["Adjuntos de la sesión", "Pièces jointes de la session", "Anhänge der Sitzung", "セッションの添付ファイル", "会话附件"],
  "Show every attachment of this session: the images and files of its prompts and the images tools showed the model.": [
    "Muestra todos los adjuntos de esta sesión: las imágenes y archivos de sus prompts y las imágenes que las herramientas mostraron al modelo.",
    "Affiche toutes les pièces jointes de cette session : les images et fichiers de ses prompts et les images que les outils ont montrées au modèle.",
    "Zeigt alle Anhänge dieser Sitzung: die Bilder und Dateien ihrer Prompts und die Bilder, die Tools dem Modell gezeigt haben.",
    "このセッションのすべての添付ファイルを表示します。プロンプトの画像とファイル、ツールがモデルに見せた画像です。",
    "显示此会话的所有附件：提示中的图片和文件，以及工具展示给模型的图片。"],
  "Attachments of {title}": ["Adjuntos de {title}", "Pièces jointes de {title}", "Anhänge von {title}", "{title} の添付ファイル", "{title} 的附件"],
  "Search attachments": ["Buscar adjuntos", "Rechercher des pièces jointes", "Anhänge durchsuchen", "添付ファイルを検索", "搜索附件"],
  "Kind of attachment": ["Tipo de adjunto", "Type de pièce jointe", "Art des Anhangs", "添付ファイルの種類", "附件类型"],
  "Pasted": ["Pegadas", "Collées", "Eingefügt", "貼り付け", "已粘贴"],
  "From tools": ["De herramientas", "Des outils", "Von Tools", "ツールから", "来自工具"],
  "Only the newest 2,000 attachments are shown.": ["Solo se muestran los 2000 adjuntos más recientes.", "Seules les 2 000 pièces jointes les plus récentes sont affichées.",
    "Nur die neuesten 2.000 Anhänge werden gezeigt.", "最新の 2,000 件の添付ファイルだけが表示されます。", "仅显示最新的 2,000 个附件。"],
  "The attachments of this session could not be read.": ["No se pudieron leer los adjuntos de esta sesión.", "Les pièces jointes de cette session n’ont pas pu être lues.",
    "Die Anhänge dieser Sitzung konnten nicht gelesen werden.", "このセッションの添付ファイルを読み込めませんでした。", "无法读取此会话的附件。"],
  "This session has no attachments.": ["Esta sesión no tiene adjuntos.", "Cette session n’a pas de pièces jointes.", "Diese Sitzung hat keine Anhänge.", "このセッションには添付ファイルがありません。", "此会话没有附件。"],
  "Images and files you attach to a prompt, and images tools show the model, appear here.": [
    "Aquí aparecen las imágenes y archivos que adjuntas a un prompt y las imágenes que las herramientas muestran al modelo.",
    "Les images et fichiers que vous joignez à un prompt, et les images que les outils montrent au modèle, apparaissent ici.",
    "Hier erscheinen Bilder und Dateien, die Sie an einen Prompt anhängen, und Bilder, die Tools dem Modell zeigen.",
    "プロンプトに添付した画像とファイル、ツールがモデルに見せた画像がここに表示されます。",
    "你附加到提示中的图片和文件以及工具展示给模型的图片会显示在这里。"],
  "No attachment matches.": ["Ningún adjunto coincide.", "Aucune pièce jointe ne correspond.", "Kein Anhang passt.", "一致する添付ファイルはありません。", "没有匹配的附件。"],
  "The file could not be shown.": ["No se pudo mostrar el archivo.", "Le fichier n’a pas pu être affiché.", "Die Datei konnte nicht gezeigt werden.", "ファイルを表示できませんでした。", "无法显示该文件。"],
  "Go to message": ["Ir al mensaje", "Aller au message", "Zur Nachricht", "メッセージに移動", "转到消息"],
  "Size of the tiles": ["Tamaño de las miniaturas", "Taille des vignettes", "Größe der Kacheln", "タイルのサイズ", "图块大小"],
  "Size of the tiles (Ctrl or Cmd with + and −, or the wheel)": ["Tamaño de las miniaturas (Ctrl o Cmd con + y −, o la rueda)", "Taille des vignettes (Ctrl ou Cmd avec + et −, ou la molette)",
    "Größe der Kacheln (Ctrl oder Cmd mit + und −, oder das Mausrad)", "タイルのサイズ（Ctrl または Cmd と + / −、またはホイール）", "图块大小（Ctrl 或 Cmd 加 + 和 −，或滚轮）"],
} satisfies Record<string, Row>;
