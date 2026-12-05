// The module a plugin gets for `codealta`: what the application wrote for itself and lends beside its libraries. CodeAlta owns it and keeps it
// stable while React, Blueprint and FlexLayout follow the application's versions. The charts load ECharts when the first one is drawn.
export { altaInterfaceVersion as interfaceVersion } from "../pluginScript/versions";
export { useAlta } from "../pluginScript/PluginScript";
export { Code, Diagram, Equation, FileLink, Markdown, SessionLink, VegaLite, html, useArtifactAction, useRpc, useStream, useTheme, useVisible,
  type RpcResult, type StreamResult } from "../pluginScript/codealta";
export { Icon } from "../pluginScript/icons";
export { BrandIcon, brandIconNames, isBrandIcon } from "../BrandIcon";
export type { Alta, AltaContext, AltaHost, AltaRpc, AltaSignal, AltaTheme } from "../pluginScript/alta";
export { AltaError } from "../pluginScript/alta";
export { CalendarHeatmap, Chart, Sparkline, StatTile, WeekdayHourHeatmap, boxPlotOption, boxStats, histogram, histogramOption, quantile,
  type CalendarHeatmapProps, type ChartDatum, type ChartOption, type ChartProps, type SparklineProps, type StatTileProps, type WeekdayHourHeatmapProps } from "../charts";
export {
  FontPicker, InspectorHeader, OutlineTree, PropertyList, PropertyPanel, PropertyRow, PropertySection, SchemaPropertyPanel,
  ScrubNumericInput, SegmentedProperty, SizeAxisInput, SliderProperty, SpacingBoxInput, TextStylePicker, TokenColorPicker,
  TokenMatrixTable, computeApcaLc, computeWcagRatio, evaluateNumericExpression, usePropertyGesture,
  type AuthoredValue, type FontCatalogItem, type FontCatalogPage, type FontCategoryFilter, type FontInstallInfo,
  type FontPickerHost, type GestureConflictState, type InspectDescriptor, type InspectField, type InspectSection,
  type InspectorTokenOption, type OutlineItem, type TokenMatrixRow,
} from "../inspector";
export {
  ArtboardCanvas, StageNavigatorRail, boundsOfArtboards, clampCameraZoom, fitCameraToBounds, isArtboardVisible,
  panCameraBy, parseBoardManifest, screenToWorld, useCanvasCamera, worldToScreen, zoomCameraAt,
  type BoardArtboard, type BoardManifest, type BoardPage, type BoardSection, type CameraState, type StageTool, type StageViewMode, type WorldBounds,
} from "../stage";
