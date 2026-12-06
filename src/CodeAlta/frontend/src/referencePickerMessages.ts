// English source keys; translations in es, fr, de, ja, zh-CN order.
export const referencePickerMessages = {
  // The `#` picker of a prompt: issues, tasks, plans and sessions in one list.
  "Insert a reference": ["Insertar una referencia", "Insérer une référence", "Verweis einfügen", "参照を挿入", "插入引用"],
  "Session scope": ["Ámbito de las sesiones", "Périmètre des sessions", "Sitzungsbereich", "セッションの範囲", "会话范围"],
  "This Space": ["Este espacio", "Cet espace", "Dieser Space", "このスペース", "此空间"],
  "Repository scope excludes other folder-isolated projects.": ["El ámbito del repositorio excluye los demás proyectos aislados en su carpeta.",
    "Le périmètre du dépôt exclut les autres projets isolés dans leur dossier.", "Der Repository-Bereich schließt andere auf ihren Ordner beschränkte Projekte aus.",
    "リポジトリの範囲には、フォルダーが分離された他のプロジェクトは含まれません。", "仓库范围不包括其他仅可写入自身文件夹的项目。"],
  "1 reference": ["1 referencia", "1 référence", "1 Verweis", "1 件の参照", "1 个引用"],
  "{count} references": ["{count} referencias", "{count} références", "{count} Verweise", "{count} 件の参照", "{count} 个引用"],
  "Search issues, tasks, plans and sessions…": ["Buscar incidencias, tareas, planes y sesiones…", "Rechercher tickets, tâches, plans et sessions…",
    "Issues, Aufgaben, Pläne und Sitzungen suchen…", "Issue、タスク、プラン、セッションを検索…", "搜索议题、任务、计划和会话…"],
  "{kind}: {key} shows or hides them; with Shift, or Alt+click, them alone": [
    "{kind}: {key} los muestra u oculta; con Mayús, o Alt+clic, solo ellos", "{kind} : {key} les affiche ou les masque ; avec Maj, ou Alt+clic, eux seuls",
    "{kind}: {key} zeigt oder verbirgt sie; mit Umschalt oder Alt+Klick nur sie", "{kind}: {key} で表示/非表示、Shift または Alt+クリックでそれだけを表示",
    "{kind}：{key} 显示或隐藏；按住 Shift 或 Alt+单击则只显示它们"],
  "Loading issues from {service}…": ["Cargando incidencias de {service}…", "Chargement des tickets depuis {service}…", "Issues von {service} werden geladen…",
    "{service} から Issue を読み込み中…", "正在从 {service} 加载议题…"],
  "Loading more issues…": ["Cargando más incidencias…", "Chargement d’autres tickets…", "Weitere Issues werden geladen…", "Issue をさらに読み込み中…", "正在加载更多议题…"],
  "Reference": ["Referencia", "Référence", "Verweis", "参照", "引用"],
  "kinds": ["tipos", "types", "Arten", "種類", "类型"],
  "closed": ["cerrados", "fermés", "geschlossene", "クローズ済み", "已关闭"],
} as const;
