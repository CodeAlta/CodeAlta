import type { ReactNode } from "react";

/** One live React portal mounted inside a CodeMirror 6 widget DOM container. */
export type WidgetPortalEntry = Readonly<{
  id: string;
  container: HTMLElement;
  render: () => ReactNode;
}>;

/**
 * Lightweight store bridging imperative CodeMirror `WidgetType` DOM containers into React's
 * component tree via `createPortal` + `useSyncExternalStore`, so widgets inherit all React contexts
 * (Blueprint, images, links, charts, theme) without creating detached React roots.
 */
export class WidgetPortalRegistry {
  private readonly entries = new Map<string, WidgetPortalEntry>();
  private readonly listeners = new Set<() => void>();
  private readonly flushers = new Set<() => void>();
  private cached: readonly WidgetPortalEntry[] = [];
  private dirty = false;

  mount(id: string, container: HTMLElement, render: () => ReactNode): void {
    this.entries.set(id, { id, container, render });
    this.emit();
  }

  unmount(id: string): void {
    if (this.entries.delete(id)) {
      this.emit();
    }
  }

  registerFlusher(fn: () => void): () => void {
    this.flushers.add(fn);
    return () => {
      this.flushers.delete(fn);
    };
  }

  flushAll(): void {
    for (const fn of [...this.flushers]) {
      fn();
    }
  }

  clear(): void {
    this.flushers.clear();
    if (this.entries.size > 0) {
      this.entries.clear();
      this.emit();
    }
  }

  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => {
      this.listeners.delete(listener);
    };
  };

  snapshot = (): readonly WidgetPortalEntry[] => {
    if (this.dirty) {
      this.cached = [...this.entries.values()];
      this.dirty = false;
    }
    return this.cached;
  };

  private emit(): void {
    this.dirty = true;
    for (const listener of this.listeners) {
      listener();
    }
  }
}
