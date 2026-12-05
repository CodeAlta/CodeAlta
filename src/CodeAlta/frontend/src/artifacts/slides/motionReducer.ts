export type MotionPlaybackMode = "edit" | "preview" | "present" | "exportStill";

export type MotionState = Readonly<{
  deckRevision: string;
  visibleSlideIds: readonly string[];
  stepCountsBySlideId: Readonly<Record<string, number>>;
  slideId: string;
  step: number;
  maxStep: number;
  mode: MotionPlaybackMode;
  blackout: boolean;
  motionPaused: boolean;
  stillTimeMs: number | null;
}>;

export type MotionAction =
  | { type: "next" }
  | { type: "prev" }
  | { type: "jump"; slideId: string; step?: number }
  | { type: "toggleBlackout"; on?: boolean }
  | { type: "toggleMotionPaused"; paused?: boolean }
  | { type: "setMode"; mode: MotionPlaybackMode; stillTimeMs?: number | null };

/** Creates the initial deterministic motion state for a presentation or preview session. */
export function createMotionState(
  deckRevision: string,
  visibleSlideIds: readonly string[],
  stepCountsBySlideId: Readonly<Record<string, number>>,
  mode: MotionPlaybackMode = "present",
  initialSlideId?: string,
): MotionState {
  const slideId = initialSlideId && visibleSlideIds.includes(initialSlideId)
    ? initialSlideId
    : (visibleSlideIds[0] ?? "");
  const maxStep = Math.max(0, stepCountsBySlideId[slideId] ?? 0);
  return {
    deckRevision,
    visibleSlideIds,
    stepCountsBySlideId,
    slideId,
    step: 0,
    maxStep,
    mode,
    blackout: false,
    motionPaused: false,
    stillTimeMs: mode === "exportStill" ? 1500 : null,
  };
}

/** Pure deterministic state machine shared across Focus preview, Speaker Console, and export still phases. */
export function reduceMotionState(state: MotionState, action: MotionAction): MotionState {
  switch (action.type) {
    case "next": {
      if (state.visibleSlideIds.length === 0) return state;
      if (state.step < state.maxStep) {
        return { ...state, step: state.step + 1 };
      }
      const idx = state.visibleSlideIds.indexOf(state.slideId);
      if (idx < 0 || idx >= state.visibleSlideIds.length - 1) return state;
      const nextId = state.visibleSlideIds[idx + 1]!;
      const nextMax = Math.max(0, state.stepCountsBySlideId[nextId] ?? 0);
      return { ...state, slideId: nextId, step: 0, maxStep: nextMax };
    }

    case "prev": {
      if (state.visibleSlideIds.length === 0) return state;
      if (state.step > 0) {
        return { ...state, step: state.step - 1 };
      }
      const idx = state.visibleSlideIds.indexOf(state.slideId);
      if (idx <= 0) return state;
      const prevId = state.visibleSlideIds[idx - 1]!;
      const prevMax = Math.max(0, state.stepCountsBySlideId[prevId] ?? 0);
      return { ...state, slideId: prevId, step: prevMax, maxStep: prevMax };
    }

    case "jump": {
      if (!state.visibleSlideIds.includes(action.slideId)) return state;
      const targetMax = Math.max(0, state.stepCountsBySlideId[action.slideId] ?? 0);
      const targetStep = Math.max(0, Math.min(targetMax, action.step ?? 0));
      return { ...state, slideId: action.slideId, step: targetStep, maxStep: targetMax };
    }

    case "toggleBlackout": {
      const next = typeof action.on === "boolean" ? action.on : !state.blackout;
      return next === state.blackout ? state : { ...state, blackout: next };
    }

    case "toggleMotionPaused": {
      const next = typeof action.paused === "boolean" ? action.paused : !state.motionPaused;
      return next === state.motionPaused ? state : { ...state, motionPaused: next };
    }

    case "setMode": {
      const stillTimeMs = action.stillTimeMs !== undefined
        ? action.stillTimeMs
        : (action.mode === "exportStill" ? (state.stillTimeMs ?? 1500) : null);
      return { ...state, mode: action.mode, stillTimeMs };
    }
  }
}
