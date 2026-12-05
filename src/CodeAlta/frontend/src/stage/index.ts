export {
  MAX_BOARD_PAGES,
  MAX_BOARD_SECTIONS,
  MAX_BOARD_ARTBOARDS,
  parseBoardManifest,
  boundsOfArtboards,
  isArtboardVisible,
  resolveFocusedArtboard,
  type BoardArtboard,
  type BoardKind,
  type BoardManifest,
  type BoardPage,
  type BoardRailMode,
  type BoardSection,
  type StageTool,
  type StageViewMode,
  type WorldBounds,
} from "./boardModel";
export {
  MIN_CAMERA_ZOOM,
  MAX_CAMERA_ZOOM,
  clampCameraZoom,
  screenToWorld,
  worldToScreen,
  zoomCameraAt,
  panCameraBy,
  fitCameraToBounds,
  useCanvasCamera,
  type CameraState,
} from "./useCanvasCamera";
export {
  alignArtboards,
  autoArrangeArtboards,
  computeSnapDrag,
  distributeArtboards,
  intersectingArtboards,
  type AlignKind,
  type ArtboardMove,
  type ArtboardRect,
  type DistributeAxis,
  type SnapGuide,
  type WorldBox,
} from "./boardLayout";
export {
  registerStageAdapter,
  resolveStageAdapter,
  type StageAdapterActions,
  type StageAdapterContext,
  type StageHostAdapter,
} from "./stageAdapter";
export { designSystemStageAdapter } from "./designSystemStageAdapter";
export { slidesStageAdapter } from "./slidesStageAdapter";
export { ArtboardCanvas, FloatingStageToolbar, type ArtboardCanvasProps } from "./ArtboardCanvas";
export { StageNavigatorRail, type StageNavigatorRailProps } from "./StageNavigatorRail";
export { SlideThumbnailCache, buildSlideThumbnailSvgDataUri, type SlideThumbnailRequest } from "./SlideThumbnailCache";
export { SlideThumb, acquireLiveSlideThumb, maximumLiveSlideThumbs, releaseLiveSlideThumb, type SlideThumbProps } from "./SlideThumb";
