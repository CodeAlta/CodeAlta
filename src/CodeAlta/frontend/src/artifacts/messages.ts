// English source keys; translations in es, fr, de, ja, zh-CN order.
export const artifactMessages = {
  // The tab of an artifact: a page, slides or a design shown in a frame of its own.
  "Artifact": ["Artefacto", "Artefact", "Artefakt", "アーティファクト", "工件"],
  "Opening the artifact…": ["Abriendo el artefacto…", "Ouverture de l’artefact…", "Artefakt wird geöffnet…", "アーティファクトを開いています…", "正在打开工件…"],
  "Open in the browser": ["Abrir en el navegador", "Ouvrir dans le navigateur", "Im Browser öffnen", "ブラウザーで開く", "在浏览器中打开"],
  // The size the page is shown at, and its zoom.
  "Size of the page": ["Tamaño de la página", "Taille de la page", "Größe der Seite", "ページのサイズ", "页面大小"],
  "Width of the tab": ["Ancho de la pestaña", "Largeur de l’onglet", "Breite des Tabs", "タブの幅", "标签页宽度"],
  "Desktop (1280)": ["Escritorio (1280)", "Ordinateur (1280)", "Desktop (1280)", "デスクトップ (1280)", "桌面 (1280)"],
  "Tablet (768)": ["Tableta (768)", "Tablette (768)", "Tablet (768)", "タブレット (768)", "平板 (768)"],
  "Phone (390)": ["Teléfono (390)", "Téléphone (390)", "Smartphone (390)", "スマートフォン (390)", "手机 (390)"],
  "Zoom of the page: {percent}%. Click for 100%.": ["Zoom de la página: {percent}%. Haga clic para 100%.", "Zoom de la page : {percent} %. Cliquez pour 100 %.", "Zoom der Seite: {percent} %. Klicken für 100 %.", "ページのズーム: {percent}%。クリックで 100% に戻します。", "页面缩放：{percent}%。单击恢复为 100%。"],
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
  // The banner of a copy that came from outside: what a trust of it would cover, and the decision of the person.
  "This artifact came from outside your projects. Its page is shown; what follows waits for your decision:": [
    "Este artefacto vino de fuera de sus proyectos. Se muestra su página; lo siguiente espera su decisión:",
    "Cet artefact vient de l’extérieur de vos projets. Sa page est affichée ; ce qui suit attend votre décision :",
    "Dieses Artefakt kam von außerhalb Ihrer Projekte. Seine Seite wird angezeigt; Folgendes wartet auf Ihre Entscheidung:",
    "このアーティファクトはあなたのプロジェクトの外から来ました。ページは表示されています。次の項目はあなたの判断を待っています:",
    "此工件来自您的项目之外。其页面已显示；以下内容等待您的决定："],
  "code that runs on this computer with your rights ({count} files): {list}": [
    "código que se ejecuta en este equipo con sus derechos ({count} archivos): {list}", "du code qui s’exécute sur cet ordinateur avec vos droits ({count} fichiers) : {list}",
    "Code, der auf diesem Computer mit Ihren Rechten läuft ({count} Dateien): {list}", "このコンピューターであなたの権限で実行されるコード ({count} ファイル): {list}",
    "以您的权限在此计算机上运行的代码（{count} 个文件）：{list}"],
  // A link the page proposes: the window says where it goes, and the user opens it.
  "This page asks to open {url}": ["Esta página pide abrir {url}", "Cette page demande à ouvrir {url}", "Diese Seite möchte {url} öffnen", "このページは {url} を開こうとしています", "此页面请求打开 {url}"],
  "Open the link": ["Abrir el enlace", "Ouvrir le lien", "Link öffnen", "リンクを開く", "打开链接"],
  "Not now": ["Ahora no", "Pas maintenant", "Nicht jetzt", "今はしない", "暂不"],
  "packages its code brings in: {list}": ["paquetes que incorpora su código: {list}", "des paquets que son code apporte : {list}", "Pakete, die sein Code einbindet: {list}", "コードが取り込むパッケージ: {list}", "其代码引入的包：{list}"],
  "the network: {list}": ["la red: {list}", "le réseau : {list}", "das Netzwerk: {list}", "ネットワーク: {list}", "网络：{list}"],
  "saving files on this computer": ["guardar archivos en este equipo", "l’enregistrement de fichiers sur cet ordinateur", "das Speichern von Dateien auf diesem Computer", "このコンピューターへのファイルの保存", "在此计算机上保存文件"],
  "starting sessions of an agent": ["iniciar sesiones de un agente", "le démarrage de sessions d’un agent", "das Starten von Sitzungen eines Agenten", "エージェントのセッションの開始", "启动代理会话"],
  "Trust this artifact…": ["Confiar en este artefacto…", "Approuver cet artefact…", "Diesem Artefakt vertrauen…", "このアーティファクトを信頼…", "信任此工件…"],
  "Stop trusting": ["Dejar de confiar", "Ne plus approuver", "Nicht mehr vertrauen", "信頼を解除", "停止信任"],
  "Your computer asks you to confirm: nothing is trusted until you do.": [
    "Su equipo le pide que confirme: no se confía en nada hasta que lo haga.", "Votre ordinateur vous demande de confirmer : rien n’est approuvé avant.",
    "Ihr Computer bittet Sie um Bestätigung: Bis dahin wird nichts als vertrauenswürdig eingestuft.", "コンピューターが確認を求めています。確認するまで何も信頼されません。", "您的计算机要求您确认：在您确认之前不会信任任何内容。"],
  "This computer has no way to check that you are the one who decides: the artifact stays as it is.": [
    "Este equipo no tiene forma de comprobar que es usted quien decide: el artefacto queda como está.",
    "Cet ordinateur n’a aucun moyen de vérifier que c’est vous qui décidez : l’artefact reste tel quel.",
    "Dieser Computer kann nicht prüfen, dass Sie es sind, der entscheidet: Das Artefakt bleibt, wie es ist.",
    "このコンピューターには、判断しているのがあなたであることを確認する手段がありません。アーティファクトはそのままです。",
    "此计算机无法确认做决定的是您本人：工件保持原样。"],
  "The artifact changed since it was shown: look at it again before you decide.": [
    "El artefacto cambió desde que se mostró: revíselo de nuevo antes de decidir.", "L’artefact a changé depuis son affichage : regardez-le à nouveau avant de décider.",
    "Das Artefakt hat sich seit der Anzeige geändert: Sehen Sie es sich erneut an, bevor Sie entscheiden.", "アーティファクトは表示後に変更されました。判断する前にもう一度確認してください。", "工件在显示后已更改：请在决定前再查看一次。"],
  "The trust could not be taken back.": ["No se pudo retirar la confianza.", "L’approbation n’a pas pu être retirée.", "Das Vertrauen konnte nicht entzogen werden.", "信頼を解除できませんでした。", "无法撤销信任。"],
  "The trust could not be recorded.": ["No se pudo registrar la confianza.", "L’approbation n’a pas pu être enregistrée.", "Das Vertrauen konnte nicht gespeichert werden.", "信頼を記録できませんでした。", "无法记录信任。"],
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
