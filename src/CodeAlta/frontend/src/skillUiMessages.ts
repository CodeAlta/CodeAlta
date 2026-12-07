// English source keys; translations in es, fr, de, ja, zh-CN order.
// The Skills page of Settings: where a skill comes from, the overview and its filters, the groups of the list, and the
// fields of a SKILL.md that the details show.
export const skillUiMessages = {
  // The overview: where the skills come from, and their states.
  "Where skills come from": ["De dónde vienen las habilidades", "D’où viennent les compétences", "Woher die Skills kommen", "スキルの提供元", "技能的来源"],
  "State of the skills": ["Estado de las habilidades", "État des compétences", "Zustand der Skills", "スキルの状態", "技能的状态"],
  "Manual only": ["Solo manual", "Manuelle uniquement", "Nur manuell", "手動のみ", "仅手动"],
  "Needs attention": ["Requiere atención", "À vérifier", "Zu prüfen", "要確認", "需要注意"],
  "Used recently": ["Usadas recientemente", "Utilisées récemment", "Kürzlich verwendet", "最近使用", "最近使用"],
  "Skills the model does not load by itself: they are called with /name.": [
    "Habilidades que el modelo no carga por sí mismo: se llaman con /nombre.",
    "Compétences que le modèle ne charge pas de lui-même : elles s’appellent avec /nom.",
    "Skills, die das Modell nicht von sich aus lädt: Sie werden mit /name aufgerufen.",
    "モデルが自分では読み込まないスキルです。/名前 で呼び出します。",
    "模型不会自行加载的技能：需用 /名称 调用。"],
  "Skills that are overridden or invalid.": [
    "Habilidades reemplazadas o no válidas.",
    "Compétences remplacées ou non valides.",
    "Überschriebene oder ungültige Skills.",
    "上書きされた、または無効なスキルです。",
    "已被覆盖或无效的技能。"],
  "Skills loaded in the last 28 days in this space. Lists the most used first.": [
    "Habilidades cargadas en los últimos 28 días en este espacio. Lista primero las más usadas.",
    "Compétences chargées au cours des 28 derniers jours dans cet espace. Liste d’abord les plus utilisées.",
    "In den letzten 28 Tagen in diesem Bereich geladene Skills. Listet die meistverwendeten zuerst auf.",
    "このスペースで過去 28 日間に読み込まれたスキルです。よく使うものから順に並べます。",
    "过去 28 天内在此空间加载过的技能。按使用次数从多到少排列。"],
  "Arrange the list": ["Ordenar la lista", "Organiser la liste", "Liste anordnen", "一覧の並べ方", "列表排列方式"],
  "Grouped by origin": ["Agrupadas por origen", "Groupées par origine", "Nach Herkunft gruppiert", "提供元ごとにグループ化", "按来源分组"],
  "Most used first": ["Las más usadas primero", "Les plus utilisées d’abord", "Meistverwendete zuerst", "よく使う順", "最常用的在前"],
  "Enable all and Disable all switch local skills: a skill of an MCP server is switched in its row.": [
    "Habilitar todo y Deshabilitar todo cambian las habilidades locales: una habilidad de un servidor MCP se cambia en su fila.",
    "Tout activer et Tout désactiver s’appliquent aux compétences locales : une compétence d’un serveur MCP se règle dans sa ligne.",
    "Alle aktivieren und Alle deaktivieren schalten lokale Skills: Ein Skill eines MCP-Servers wird in seiner Zeile geschaltet.",
    "「すべて有効化」と「すべて無効化」はローカルのスキルを切り替えます。MCP サーバーのスキルはその行で切り替えます。",
    "“全部启用”和“全部停用”只切换本地技能：MCP 服务器的技能需在其所在行中切换。"],
  "Collapse {name}": ["Contraer {name}", "Replier {name}", "{name} einklappen", "{name} を折りたたむ", "折叠 {name}"],
  "Expand {name}": ["Expandir {name}", "Déplier {name}", "{name} ausklappen", "{name} を展開", "展开 {name}"],

  // Where a skill comes from, as the tooltip of its icon says it.
  "Skill of the project, read from {path}": [
    "Habilidad del proyecto, leída de {path}",
    "Compétence du projet, lue dans {path}",
    "Skill des Projekts, gelesen aus {path}",
    "プロジェクトのスキル（{path} から読み込み）",
    "项目的技能，读取自 {path}"],
  "Skill of the user, read from {path}": [
    "Habilidad del usuario, leída de {path}",
    "Compétence de l’utilisateur, lue dans {path}",
    "Skill des Benutzers, gelesen aus {path}",
    "ユーザーのスキル（{path} から読み込み）",
    "用户的技能，读取自 {path}"],
  "Added folder": ["Carpeta añadida", "Dossier ajouté", "Hinzugefügter Ordner", "追加したフォルダー", "添加的文件夹"],
  "Skill of an added folder": ["Habilidad de una carpeta añadida", "Compétence d’un dossier ajouté", "Skill eines hinzugefügten Ordners", "追加したフォルダーのスキル", "添加的文件夹中的技能"],
  "Skill of an added folder: {path}": [
    "Habilidad de una carpeta añadida: {path}",
    "Compétence d’un dossier ajouté : {path}",
    "Skill eines hinzugefügten Ordners: {path}",
    "追加したフォルダーのスキル: {path}",
    "添加的文件夹中的技能：{path}"],
  "Skill of a plugin": ["Habilidad de un plugin", "Compétence d’un plugin", "Skill eines Plugins", "プラグインのスキル", "插件的技能"],
  "Skill of the plugin {name}": ["Habilidad del plugin {name}", "Compétence du plugin {name}", "Skill des Plugins {name}", "プラグイン {name} のスキル", "插件 {name} 的技能"],
  "Skill that ships with CodeAlta": ["Habilidad incluida en CodeAlta", "Compétence fournie avec CodeAlta", "Mit CodeAlta ausgelieferter Skill", "CodeAlta に付属するスキル", "CodeAlta 自带的技能"],
  "Skill published by the MCP server {server}": [
    "Habilidad publicada por el servidor MCP {server}",
    "Compétence publiée par le serveur MCP {server}",
    "Vom MCP-Server {server} veröffentlichter Skill",
    "MCP サーバー {server} が公開するスキル",
    "由 MCP 服务器 {server} 发布的技能"],

  // How a skill is called, and how much.
  "Model only": ["Solo el modelo", "Modèle uniquement", "Nur Modell", "モデルのみ", "仅模型"],
  "The model does not load this skill by itself: call it with /{name}.": [
    "El modelo no carga esta habilidad por sí mismo: llámela con /{name}.",
    "Le modèle ne charge pas cette compétence de lui-même : appelez-la avec /{name}.",
    "Das Modell lädt diesen Skill nicht von sich aus: Rufen Sie ihn mit /{name} auf.",
    "モデルはこのスキルを自分では読み込みません。/{name} で呼び出してください。",
    "模型不会自行加载此技能：请用 /{name} 调用。"],
  "Not offered in the / picker: the model loads it when a task matches.": [
    "No se ofrece en el selector /: el modelo la carga cuando una tarea coincide.",
    "Non proposée dans le sélecteur / : le modèle la charge quand une tâche correspond.",
    "Wird in der /-Auswahl nicht angeboten: Das Modell lädt ihn, wenn eine Aufgabe passt.",
    "/ ピッカーには表示されません。タスクが一致するとモデルが読み込みます。",
    "不会出现在 / 选择器中：任务匹配时由模型加载。"],
  "Used {count}×": ["Usada {count}×", "Utilisée {count}×", "{count}× verwendet", "{count} 回使用", "已使用 {count} 次"],
  "Times loaded in the last 28 days in this space: {count}": [
    "Veces cargada en los últimos 28 días en este espacio: {count}",
    "Chargements au cours des 28 derniers jours dans cet espace : {count}",
    "Ladevorgänge in den letzten 28 Tagen in diesem Bereich: {count}",
    "このスペースで過去 28 日間に読み込まれた回数: {count}",
    "过去 28 天内在此空间加载的次数：{count}"],

  // The fields of a SKILL.md.
  "Argument hint": ["Sugerencia de argumentos", "Indication d’arguments", "Argumenthinweis", "引数のヒント", "参数提示"],
  "When to use": ["Cuándo usarla", "Quand l’utiliser", "Wann verwenden", "使用する場面", "何时使用"],
  "Applies to": ["Se aplica a", "S’applique à", "Gilt für", "適用対象", "适用于"],
  "Execution": ["Ejecución", "Exécution", "Ausführung", "実行", "执行"],

  // The folders skills are read from.
  "Read by CodeAlta: {count}": ["Leídas por CodeAlta: {count}", "Lus par CodeAlta : {count}", "Von CodeAlta gelesen: {count}", "CodeAlta が読み込む数: {count}", "CodeAlta 读取：{count}"],
  "Added: {count}": ["Añadidas: {count}", "Ajoutés : {count}", "Hinzugefügt: {count}", "追加: {count}", "已添加：{count}"],
  "Show the skill folders": ["Mostrar las carpetas de habilidades", "Afficher les dossiers de compétences", "Skill-Ordner anzeigen", "スキルフォルダーを表示", "显示技能文件夹"],
  "Hide the skill folders": ["Ocultar las carpetas de habilidades", "Masquer les dossiers de compétences", "Skill-Ordner ausblenden", "スキルフォルダーを隠す", "隐藏技能文件夹"],
  "For a project, a path relative to its folder works too, such as {example}.": [
    "Para un proyecto, también sirve una ruta relativa a su carpeta, como {example}.",
    "Pour un projet, un chemin relatif à son dossier convient aussi, par exemple {example}.",
    "Für ein Projekt funktioniert auch ein Pfad relativ zu seinem Ordner, etwa {example}.",
    "プロジェクトの場合は、{example} のようなプロジェクトフォルダーからの相対パスも使えます。",
    "对于项目，也可以使用相对于其文件夹的路径，例如 {example}。"],
} as const;
