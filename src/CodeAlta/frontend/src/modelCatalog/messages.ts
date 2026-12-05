// The words of Settings > Models that its tabs and the list of the models add, in the five languages after English
// (es, fr, de, ja, zh-CN), merged into the dictionary of `localization.ts`. English is the key.
type Row = readonly [string, string, string, string, string];

export const modelCatalogMessages = {
  // The tabs.
  "1 model": ["1 modelo", "1 modèle", "1 Modell", "1 個のモデル", "1 个模型"],
  "fallback on": ["respaldo activado", "repli activé", "Ausweichen ein", "フォールバック有効", "回退已开启"],
  // The filters of the list.
  "Capabilities": ["Capacidades", "Capacités", "Fähigkeiten", "機能", "能力"],
  "Properties": ["Propiedades", "Propriétés", "Eigenschaften", "プロパティ", "属性"],
  "Current": ["Vigente", "Actuel", "Aktuell", "現行", "现行"],
  "Known price": ["Precio conocido", "Prix connu", "Preis bekannt", "価格あり", "价格已知"],
  // Its toolbar.
  "Group by provider": ["Agrupar por proveedor", "Grouper par fournisseur", "Nach Anbieter gruppieren", "プロバイダーごとにグループ化", "按提供商分组"],
  "Columns": ["Columnas", "Colonnes", "Spalten", "列", "列"],
  "All providers": ["Todos los proveedores", "Tous les fournisseurs", "Alle Anbieter", "すべてのプロバイダー", "所有提供商"],
  "Refresh the models of {name}": ["Actualizar los modelos de {name}", "Actualiser les modèles de {name}", "Modelle von {name} aktualisieren", "{name} のモデルを更新", "刷新 {name} 的模型"],
  // The details of a model.
  "Close details": ["Cerrar los detalles", "Fermer les détails", "Details schließen", "詳細を閉じる", "关闭详情"],
  "Adaptive {level}": ["Adaptive {level}", "Adaptive {level}", "Adaptive {level}", "Adaptive {level}", "Adaptive {level}"],
  "Critic of Adaptive {level}": ["Crítico de Adaptive {level}", "Critique d’Adaptive {level}", "Kritiker von Adaptive {level}", "Adaptive {level} の批評者", "Adaptive {level} 的评审者"],
} as const satisfies Record<string, Row>;
