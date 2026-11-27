// English source keys; translations in es, fr, de, ja, zh-CN order.
export const artifactMessages = {
  // The tab of an artifact: a page, slides or a design shown in a frame of its own.
  "Artifact": ["Artefacto", "Artefact", "Artefakt", "アーティファクト", "工件"],
  "Opening the artifact…": ["Abriendo el artefacto…", "Ouverture de l’artefact…", "Artefakt wird geöffnet…", "アーティファクトを開いています…", "正在打开工件…"],
  "Reload the artifact": ["Recargar el artefacto", "Recharger l’artefact", "Artefakt neu laden", "アーティファクトを再読み込み", "重新加载工件"],
  "There is no artifact in this folder.": ["No hay ningún artefacto en esta carpeta.", "Il n’y a pas d’artefact dans ce dossier.", "In diesem Ordner befindet sich kein Artefakt.", "このフォルダーにアーティファクトはありません。", "此文件夹中没有工件。"],
  "The manifest of this artifact cannot be read. Run `alta artifact check` on it.": [
    "No se puede leer el manifiesto de este artefacto. Ejecute `alta artifact check` sobre él.",
    "Le manifeste de cet artefact ne peut pas être lu. Exécutez `alta artifact check` dessus.",
    "Das Manifest dieses Artefakts kann nicht gelesen werden. Führen Sie `alta artifact check` dafür aus.",
    "このアーティファクトのマニフェストを読み取れません。`alta artifact check` を実行してください。",
    "无法读取此工件的清单。请对其运行 `alta artifact check`。"],
  "The artifact could not be opened.": ["No se pudo abrir el artefacto.", "L’artefact n’a pas pu être ouvert.", "Das Artefakt konnte nicht geöffnet werden.", "アーティファクトを開けませんでした。", "无法打开工件。"],
  "Artifacts are shown once CodeAlta has started.": ["Los artefactos se muestran cuando CodeAlta ha iniciado.", "Les artefacts sont affichés une fois CodeAlta démarré.", "Artefakte werden angezeigt, sobald CodeAlta gestartet ist.", "アーティファクトは CodeAlta の起動後に表示されます。", "CodeAlta 启动后会显示工件。"],
  "Page of the artifact {title}": ["Página del artefacto {title}", "Page de l’artefact {title}", "Seite des Artefakts {title}", "アーティファクト {title} のページ", "工件 {title} 的页面"],
  "{count} problem in the page": ["{count} problema en la página", "{count} problème dans la page", "{count} Problem auf der Seite", "ページに {count} 件の問題", "页面中有 {count} 个问题"],
  "{count} problems in the page": ["{count} problemas en la página", "{count} problèmes dans la page", "{count} Probleme auf der Seite", "ページに {count} 件の問題", "页面中有 {count} 个问题"],
  // How far the code of an artifact, and what it asks for, is trusted.
  "Of the project": ["Del proyecto", "Du projet", "Des Projekts", "プロジェクトのもの", "属于项目"],
  "Trusted": ["De confianza", "De confiance", "Vertrauenswürdig", "信頼済み", "受信任"],
  "Not trusted": ["Sin confianza", "Non approuvé", "Nicht vertrauenswürdig", "未信頼", "不受信任"],
  "Its code cannot run": ["Su código no puede ejecutarse", "Son code ne peut pas s’exécuter", "Sein Code kann nicht ausgeführt werden", "コードを実行できません", "其代码无法运行"],
  "This artifact is a folder of the project: its code runs as the project’s does.": [
    "Este artefacto es una carpeta del proyecto: su código se ejecuta como el del proyecto.",
    "Cet artefact est un dossier du projet : son code s’exécute comme celui du projet.",
    "Dieses Artefakt ist ein Ordner des Projekts: Sein Code wird wie der des Projekts ausgeführt.",
    "このアーティファクトはプロジェクトのフォルダーです。コードはプロジェクトのコードと同様に実行されます。",
    "此工件是项目的一个文件夹：其代码与项目的代码一样运行。"],
  "You trusted the code of this artifact and what it asks for.": [
    "Usted confió en el código de este artefacto y en lo que solicita.",
    "Vous avez approuvé le code de cet artefact et ce qu’il demande.",
    "Sie haben dem Code dieses Artefakts und seinen Anforderungen vertraut.",
    "このアーティファクトのコードと要求を信頼済みです。",
    "您已信任此工件的代码及其请求的内容。"],
  "This artifact came from outside: its page is shown, without its code and without the network.": [
    "Este artefacto vino de fuera: se muestra su página, sin su código y sin la red.",
    "Cet artefact vient de l’extérieur : sa page est affichée, sans son code et sans le réseau.",
    "Dieses Artefakt kam von außen: Seine Seite wird ohne seinen Code und ohne Netzwerk angezeigt.",
    "このアーティファクトは外部から来ました。ページはコードとネットワークなしで表示されます。",
    "此工件来自外部：显示其页面，但不运行其代码，也不访问网络。"],
  "The code of this artifact would build more than its own folder: it does not run.": [
    "El código de este artefacto compilaría más que su propia carpeta: no se ejecuta.",
    "Le code de cet artefact compilerait plus que son propre dossier : il ne s’exécute pas.",
    "Der Code dieses Artefakts würde mehr als seinen eigenen Ordner erstellen: Er wird nicht ausgeführt.",
    "このアーティファクトのコードは自身のフォルダー以外もビルドしようとするため、実行されません。",
    "此工件的代码会构建其自身文件夹之外的内容：它不会运行。"],
} as const;
