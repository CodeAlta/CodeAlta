// The words of the images window of a session, in the five languages after English (es, fr, de, ja, zh-CN), merged into the
// dictionary of `localization.ts`. English is the key.
type Row = readonly [string, string, string, string, string];

export const sessionImageMessages = {
  "Session Images": ["Imágenes de la sesión", "Images de la session", "Bilder der Sitzung", "セッションの画像", "会话图片"],
  "Show every image of this session: those you pasted and those tools showed the model.": [
    "Muestra todas las imágenes de esta sesión: las que pegaste y las que las herramientas mostraron al modelo.",
    "Affiche toutes les images de cette session : celles que vous avez collées et celles que les outils ont montrées au modèle.",
    "Zeigt alle Bilder dieser Sitzung: die eingefügten und die, die Tools dem Modell gezeigt haben.",
    "このセッションのすべての画像を表示します。貼り付けた画像と、ツールがモデルに見せた画像です。",
    "显示此会话的所有图片：你粘贴的图片和工具展示给模型的图片。"],
  "Images of {title}": ["Imágenes de {title}", "Images de {title}", "Bilder von {title}", "{title} の画像", "{title} 的图片"],
  "Search images": ["Buscar imágenes", "Rechercher des images", "Bilder durchsuchen", "画像を検索", "搜索图片"],
  "Kind of image": ["Tipo de imagen", "Type d’image", "Art des Bildes", "画像の種類", "图片类型"],
  "Pasted": ["Pegadas", "Collées", "Eingefügt", "貼り付け", "已粘贴"],
  "From tools": ["De herramientas", "Des outils", "Von Tools", "ツールから", "来自工具"],
  "Only the newest 2,000 images are shown.": ["Solo se muestran las 2000 imágenes más recientes.", "Seules les 2 000 images les plus récentes sont affichées.",
    "Nur die neuesten 2.000 Bilder werden gezeigt.", "最新の 2,000 枚の画像だけが表示されます。", "仅显示最新的 2,000 张图片。"],
  "The images of this session could not be read.": ["No se pudieron leer las imágenes de esta sesión.", "Les images de cette session n’ont pas pu être lues.",
    "Die Bilder dieser Sitzung konnten nicht gelesen werden.", "このセッションの画像を読み込めませんでした。", "无法读取此会话的图片。"],
  "This session has no images.": ["Esta sesión no tiene imágenes.", "Cette session n’a pas d’images.", "Diese Sitzung hat keine Bilder.", "このセッションには画像がありません。", "此会话没有图片。"],
  "Images you paste into a prompt and images tools show the model appear here.": [
    "Aquí aparecen las imágenes que pegas en un prompt y las que las herramientas muestran al modelo.",
    "Les images que vous collez dans un prompt et celles que les outils montrent au modèle apparaissent ici.",
    "Hier erscheinen Bilder, die Sie in einen Prompt einfügen, und Bilder, die Tools dem Modell zeigen.",
    "プロンプトに貼り付けた画像と、ツールがモデルに見せた画像がここに表示されます。",
    "你粘贴到提示中的图片以及工具展示给模型的图片会显示在这里。"],
  "No image matches.": ["Ninguna imagen coincide.", "Aucune image ne correspond.", "Kein Bild passt.", "一致する画像はありません。", "没有匹配的图片。"],
  "Go to message": ["Ir al mensaje", "Aller au message", "Zur Nachricht", "メッセージに移動", "转到消息"],
} satisfies Record<string, Row>;
