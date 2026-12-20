// Translations for customizable session scenes, in the five languages after English (es, fr, de, ja, zh-CN),
// merged into `localization.ts`. English is the key.
type Row = readonly [string, string, string, string, string];

export const sceneMessages = {
  "Scene": ["Escena", "Scène", "Szene", "シーン", "场景"],
  "Session scene": ["Escena de sesión", "Scène de session", "Sitzungsszene", "セッションシーン", "会话场景"],
  "A backdrop behind session tabs, with optional animation. Choose none to disable scenes completely.": [
    "Un fondo detrás de las pestañas de sesión, con animación opcional. Elige ninguno para desactivar las escenas por completo.",
    "Un arrière-plan derrière les onglets de session, avec animation facultative. Choisissez aucun pour désactiver complètement les scènes.",
    "Ein Hintergrund hinter Sitzungs-Tabs mit optionaler Animation. Wählen Sie „Keine“, um Szenen vollständig zu deaktivieren.",
    "セッションタブの背後に表示する背景（オプションでアニメーション付き）。「なし」を選ぶとシーンを完全に無効にします。",
    "会话标签页后的背景，支持可选动画。选择“无”可完全禁用场景。"],
  "Match scene theme": ["Adaptar al tema de la escena", "Adapter le thème à la scène", "Szenenthema übernehmen", "シーンのテーマに合わせる", "匹配场景主题"],
  "Adopt the scene's recommended theme and color scheme while it is active. Turning this off restores your own palette.": [
    "Adopta el tema y la combinación de colores recomendados por la escena mientras está activa. Al desactivarlo se restaura tu propia paleta.",
    "Adopte le thème et le jeu de couleurs recommandés par la scène lorsqu’elle est active. La désactivation rétablit votre propre palette.",
    "Übernimmt das empfohlene Thema und Farbschema der aktiven Szene. Beim Ausschalten wird Ihre eigene Palette wiederhergestellt.",
    "シーンが有効な間、推奨されるテーマと配色を適用します。オフにすると自分のパレットに戻ります。",
    "场景启用时采用其推荐的主题与配色方案。关闭后恢复你自己的配色。"],
  "Scene animations": ["Animaciones de escena", "Animations de scène", "Szenenanimationen", "シーンアニメーション", "场景动画"],
  "Follow the system reduced-motion preference, always play, or pause scene shaders.": [
    "Sigue la preferencia de movimiento reducido del sistema, reproduce siempre o pausa los shaders de escena.",
    "Suit la préférence système de mouvement réduit, lit toujours ou met en pause les shaders de scène.",
    "Folgt der Systemeinstellung für reduzierte Bewegung, spielt immer ab oder pausiert Szenen-Shader.",
    "システムの視差効果を減らす設定に従うか、常に再生するか、シーンシェーダーを一時停止します。",
    "遵循系统的减少动态效果设置、始终播放，或暂停场景着色器。"],
  "Play": ["Reproducir", "Lire", "Abspielen", "再生", "播放"],
  "Custom surface opacity": ["Opacidad de superficie personalizada", "Opacité des surfaces personnalisée", "Benutzerdefinierte Oberflächendeckkraft", "サーフェス不透明度のカスタム設定", "自定义表面不透明度"],
  "Override the active scene's default timeline and prompt surface opacity.": [
    "Anula la opacidad predeterminada de la línea de tiempo y del cuadro de entrada de la escena activa.",
    "Remplace l’opacité par défaut de la chronologie et de la zone de saisie de la scène active.",
    "Überschreibt die Standarddeckkraft von Verlauf und Eingabefeld der aktiven Szene.",
    "アクティブなシーンのタイムラインとプロンプトの既定の不透明度を上書きします。",
    "覆盖当前场景默认的对话流与输入框表面不透明度。"],
  "Timeline surface opacity": ["Opacidad de la conversación", "Opacité de la conversation", "Deckkraft der Konversation", "タイムラインの不透明度", "对话流表面不透明度"],
  "Opacity of conversation surfaces over an active scene, in percent (30–100).": [
    "Opacidad de las superficies de conversación sobre una escena activa, en porcentaje (30–100).",
    "Opacité des surfaces de conversation sur une scène active, en pourcentage (30–100).",
    "Deckkraft der Konversationsflächen über einer aktiven Szene in Prozent (30–100).",
    "アクティブなシーン上の会話サーフェスの不透明度（%、30〜100）。",
    "活动场景上对话表面的不透明度，百分比（30–100）。"],
  "Prompt surface opacity": ["Opacidad del cuadro de entrada", "Opacité de la zone de saisie", "Deckkraft des Eingabefelds", "プロンプトの不透明度", "输入框表面不透明度"],
  "Opacity of the prompt composer over an active scene, in percent (45–100).": [
    "Opacidad del compositor de entrada sobre una escena activa, en porcentaje (45–100).",
    "Opacité du compositeur de saisie sur une scène active, en pourcentage (45–100).",
    "Deckkraft des Eingabefelds über einer aktiven Szene in Prozent (45–100).",
    "アクティブなシーン上のプロンプト入力欄の不透明度（%、45〜100）。",
    "活动场景上提示词输入框的不透明度，百分比（45–100）。"],
} satisfies Record<string, Row>;
