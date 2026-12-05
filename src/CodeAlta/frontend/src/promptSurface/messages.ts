// English source keys; translations in es, fr, de, ja, zh-CN order.
export const promptSurfaceMessages = {
  // The run status and the background tasks, above the editor.
  "Thinking · {elapsed}": ["Pensando · {elapsed}", "Réflexion · {elapsed}", "Denkt · {elapsed}", "思考中 · {elapsed}", "思考中 · {elapsed}"],
  "in the background": ["en segundo plano", "en arrière-plan", "im Hintergrund", "バックグラウンド", "在后台"],
  "ended": ["terminadas", "terminées", "beendet", "終了", "已结束"],
  // The `⋯` menu.
  "Compact the conversation": ["Compactar la conversación", "Compacter la conversation", "Unterhaltung komprimieren", "会話を圧縮", "压缩对话"],
  // The prompt cache countdown.
  "Prompt cache": ["Caché del prompt", "Cache du prompt", "Prompt-Cache", "プロンプトキャッシュ", "提示缓存"],
  "expired": ["caducada", "expiré", "abgelaufen", "期限切れ", "已过期"],
  "The prompt cache has expired: the next message sends the whole conversation again, at the full input price.": [
    "La caché del prompt ha caducado: el próximo mensaje envía de nuevo toda la conversación, al precio completo de entrada.",
    "Le cache du prompt a expiré : le prochain message renvoie toute la conversation, au prix plein des entrées.",
    "Der Prompt-Cache ist abgelaufen: Die nächste Nachricht sendet die ganze Unterhaltung erneut, zum vollen Eingabepreis.",
    "プロンプトキャッシュの期限が切れました。次のメッセージは会話全体を通常の入力料金で再送信します。",
    "提示缓存已过期：下一条消息会以完整输入价格重新发送整个对话。"],
  "The prompt cache expires in {time} (at {clock}). A message sent before then reads the conversation from the cache, at a fraction of the input price, and keeps it for longer.": [
    "La caché del prompt caduca en {time} (a las {clock}). Un mensaje enviado antes lee la conversación de la caché, a una fracción del precio de entrada, y la conserva más tiempo.",
    "Le cache du prompt expire dans {time} (à {clock}). Un message envoyé avant lit la conversation depuis le cache, pour une fraction du prix des entrées, et le garde plus longtemps.",
    "Der Prompt-Cache läuft in {time} ab (um {clock}). Eine Nachricht davor liest die Unterhaltung aus dem Cache, zu einem Bruchteil des Eingabepreises, und hält ihn länger.",
    "プロンプトキャッシュは {time} 後（{clock}）に期限切れになります。それまでに送るメッセージは会話をキャッシュから読み込み、入力料金の一部で済み、キャッシュも延長されます。",
    "提示缓存将在 {time} 后（{clock}）过期。在此之前发送的消息会从缓存读取对话，只需一小部分输入价格，并延长缓存时间。"],
  // The end of the sign-in of the provider, after the prompt cache timer and in the usage window.
  "The sign-in of {provider} ends in {time}, on {date}. Sign in again before then: once it ends, its turns fail until it is signed in again.": [
    "El inicio de sesión de {provider} termina en {time}, el {date}. Vuelve a iniciar sesión antes: cuando termine, sus turnos fallarán hasta que se inicie sesión de nuevo.",
    "La connexion de {provider} prend fin dans {time}, le {date}. Reconnectez-vous avant : une fois terminée, ses tours échouent jusqu'à une nouvelle connexion.",
    "Die Anmeldung von {provider} endet in {time}, am {date}. Melde dich vorher erneut an: Danach schlagen seine Durchgänge fehl, bis wieder angemeldet ist.",
    "{provider} のサインインは {time} 後（{date}）に終了します。それまでにサインインし直してください。終了すると、再びサインインするまでターンは失敗します。",
    "{provider} 的登录将在 {time} 后（{date}）结束。请在此之前重新登录：结束后，其轮次会失败，直到重新登录。"],
  "The sign-in of {provider} ended on {date}: its turns fail until it is signed in again.": [
    "El inicio de sesión de {provider} terminó el {date}: sus turnos fallan hasta que se inicie sesión de nuevo.",
    "La connexion de {provider} a pris fin le {date} : ses tours échouent jusqu'à une nouvelle connexion.",
    "Die Anmeldung von {provider} endete am {date}: Seine Durchgänge schlagen fehl, bis wieder angemeldet ist.",
    "{provider} のサインインは {date} に終了しました。再びサインインするまでターンは失敗します。",
    "{provider} 的登录已于 {date} 结束：在重新登录之前，其轮次会失败。"],
  "Sign-in": ["Inicio de sesión", "Connexion", "Anmeldung", "サインイン", "登录"],
  "Ends on {date}. Sign in again before then: once it ends, the turns of this provider fail until it is signed in again.": [
    "Termina el {date}. Vuelve a iniciar sesión antes: cuando termine, los turnos de este proveedor fallarán hasta que se inicie sesión de nuevo.",
    "Prend fin le {date}. Reconnectez-vous avant : une fois terminée, les tours de ce fournisseur échouent jusqu'à une nouvelle connexion.",
    "Endet am {date}. Melde dich vorher erneut an: Danach schlagen die Durchgänge dieses Anbieters fehl, bis wieder angemeldet ist.",
    "{date} に終了します。それまでにサインインし直してください。終了すると、再びサインインするまでこのプロバイダーのターンは失敗します。",
    "将于 {date} 结束。请在此之前重新登录：结束后，此提供方的轮次会失败，直到重新登录。"],
  "Ended on {date}: the turns of this provider fail until it is signed in again.": [
    "Terminó el {date}: los turnos de este proveedor fallan hasta que se inicie sesión de nuevo.",
    "A pris fin le {date} : les tours de ce fournisseur échouent jusqu'à une nouvelle connexion.",
    "Endete am {date}: Die Durchgänge dieses Anbieters schlagen fehl, bis wieder angemeldet ist.",
    "{date} に終了しました。再びサインインするまでこのプロバイダーのターンは失敗します。",
    "已于 {date} 结束：在重新登录之前，此提供方的轮次会失败。"],
  // The reasoning of a model whose provider lists all its efforts.
  "{model} has no reasoning effort": ["{model} no tiene esfuerzo de razonamiento", "{model} n'a pas d'effort de raisonnement", "{model} hat keinen Denkaufwand",
    "{model} には推論の強さがありません", "{model} 没有推理强度"],
  "Not used": ["No se usa", "Non utilisé", "Nicht verwendet", "使用されません", "未使用"],
  // The other options of a model (its context, a fast mode).
  "{option} of this model, in every session of its provider": ["{option} de este modelo, en todas las sesiones de su proveedor",
    "{option} de ce modèle, dans toutes les sessions de son fournisseur", "{option} dieses Modells, in allen Sitzungen seines Anbieters",
    "このモデルの{option}（このプロバイダーのすべてのセッション）", "此模型的{option}，适用于其提供方的所有会话"],
  "The option was not changed ({status}).": ["La opción no se cambió ({status}).", "L'option n'a pas été changée ({status}).",
    "Die Option wurde nicht geändert ({status}).", "オプションは変更されませんでした（{status}）。", "选项未更改（{status}）。"],
  // The sub-agents at work.
  "Sub-agents at work": ["Subagentes en curso", "Sous-agents au travail", "Arbeitende Sub-Agenten", "作業中のサブエージェント", "工作中的子代理"],
  "{count} sub-agent(s) at work": ["{count} subagente(s) en curso", "{count} sous-agent(s) au travail", "{count} Sub-Agent(en) bei der Arbeit", "作業中のサブエージェント {count} 件", "{count} 个子代理工作中"],
  "{count} sub-agent(s) at work, {waiting} waiting for you": ["{count} subagente(s) en curso, {waiting} esperan tu respuesta", "{count} sous-agent(s) au travail, {waiting} vous attendent",
    "{count} Sub-Agent(en) bei der Arbeit, {waiting} warten auf dich", "作業中のサブエージェント {count} 件、{waiting} 件が応答待ち", "{count} 个子代理工作中，{waiting} 个在等你"],
  // The Workspace chip and its popover.
  "Workspace": ["Espacio de trabajo", "Espace de travail", "Arbeitsbereich", "ワークスペース", "工作区"],
  "Worktree": ["Worktree", "Worktree", "Worktree", "ワークツリー", "工作树"],
  "Works in the worktree {name} of {project}": ["Trabaja en el worktree {name} de {project}", "Travaille dans le worktree {name} de {project}",
    "Arbeitet im Worktree {name} von {project}", "{project} のワークツリー {name} で作業中", "在 {project} 的工作树 {name} 中工作"],
  "Branch": ["Rama", "Branche", "Branch", "ブランチ", "分支"],
  "Path": ["Ruta", "Chemin", "Pfad", "パス", "路径"],
  "Copy the path": ["Copiar la ruta", "Copier le chemin", "Pfad kopieren", "パスをコピー", "复制路径"],
  "Open editor": ["Abrir el editor", "Ouvrir l’éditeur", "Editor öffnen", "エディターを開く", "打开编辑器"],
  "View changes": ["Ver cambios", "Voir les modifications", "Änderungen ansehen", "変更を表示", "查看更改"],
  // The command that opens them, in the search window and in the help.
  "View Changes": ["Ver cambios", "Voir les modifications", "Änderungen ansehen", "変更を表示", "查看更改"],
  "Open the changes of the folder the session works in.": ["Abre los cambios de la carpeta en la que trabaja la sesión.", "Ouvre les modifications du dossier où travaille la session.",
    "Öffnet die Änderungen des Ordners, in dem die Sitzung arbeitet.", "セッションが作業するフォルダーの変更を開きます。", "打开会话工作文件夹的更改。"],
} as const;
