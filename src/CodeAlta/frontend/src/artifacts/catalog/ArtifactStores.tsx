import { Fragment, useEffect, useRef, useState, type ReactNode } from "react";
import { Button, InputGroup, Tag } from "@blueprintjs/core";
import { ActivitySpinner } from "../../ActivitySpinner";
import { AppIcon } from "../../AppIcon";
import { useShellLanguage } from "../../shellLanguage";
import { isFullPath, problemOf, recordsOf, storesOf, type CatalogAnswer, type CatalogStore } from "./catalogModel";

/** How asking the person for a folder or a file in the dialog of the system ended: its full path when `status` is `ok`. */
export type CatalogPick = Readonly<{ status: "ok" | "canceled" | "busy" | "unavailable" | "failed"; path: string | null }>;

/** What the stores of the catalog ask of the plugin: each is a command of `alta artifact`, run for the person. */
export type CatalogStoresApi = Readonly<{
  stores(): Promise<CatalogAnswer>;
  /**
   * Connects a place: a folder for a store of this computer; for a drive no place is named, and the person signs in
   * and chooses in a web browser, which the call waits for until `signal` ends it.
   */
  storeConnect(request: { store: string; location: string | null }, signal: AbortSignal): Promise<CatalogAnswer>;
  storeDisconnect(request: { store: string; location: string }): Promise<CatalogAnswer>;
  storeSignOut(store: string): Promise<CatalogAnswer>;
  /** Asks the person for a folder with the dialog of the system; absent where the catalog has none, and the person then writes its path. */
  pickFolder?(title: string): Promise<CatalogPick>;
}>;

// What a store says of itself is a sentence written for people and for agents: what it names between backquotes, a
// command or the name of a file, is drawn as code. Nothing else of it is read as markup.
function sentence(text: string): ReactNode {
  return text.split("`").map((part, index) => index % 2 === 1 ? <code key={index}>{part}</code> : <Fragment key={index}>{part}</Fragment>);
}

type Action = Readonly<{ store: string; kind: "connect" | "disconnect" | "signOut"; place?: string }>;

/**
 * The stores an artifact can be kept in as one file, with the places the person connected: a folder is connected to a
 * store of this computer, a drive is signed in to in a web browser, a place is forgotten, and a drive is signed out of.
 * What an agent cannot do, since only the person says what a store reaches.
 */
export function ArtifactStores({ api, visible }: { api: CatalogStoresApi; visible: boolean }) {
  const { t } = useShellLanguage();
  const [stores, setStores] = useState<readonly CatalogStore[] | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const [version, setVersion] = useState(0);
  // One change at a time: what it is, and what ends it when it waits for the person.
  const [action, setAction] = useState<Action | null>(null);
  const waiting = useRef<AbortController | null>(null);
  // What the last change of a store said: why it failed, or that nothing was chosen.
  const [said, setSaid] = useState<Readonly<{ store: string; text: string; detail?: string; failed: boolean }> | null>(null);
  // The folder the person writes for a store of this computer.
  const [draft, setDraft] = useState<Readonly<{ store: string; folder: string }> | null>(null);

  useEffect(() => {
    if (!visible) return;
    let current = true;
    void api.stores().then(answer => {
      if (!current) return;
      const failed = problemOf(answer);
      setProblem(failed);
      setStores(failed ? [] : storesOf(answer));
    }, () => { if (current) { setProblem("unavailable"); setStores([]); } });
    return () => { current = false; };
  }, [api, visible, version]);
  // A sign-in that waits ends with the catalog.
  useEffect(() => () => waiting.current?.abort(), []);

  const run = async (next: Action, call: (signal: AbortSignal) => Promise<CatalogAnswer>, failure: string) => {
    // (What runs is told by the ref, which a second click finds set before the page is drawn again.)
    if (waiting.current || action) return;
    const controller = new AbortController();
    waiting.current = controller;
    setAction(next); setSaid(null);
    try {
      const answer = await call(controller.signal);
      const failed = problemOf(answer);
      if (failed) setSaid({ store: next.store, text: failure, detail: failed, failed: true });
      else {
        // A drive whose person chose no place says so. (They may be signed in to it all the same.)
        const nothing = next.kind === "connect" && recordsOf(answer).some(record => record.type === "alta.artifact.store.connected" && record.connected === false);
        if (nothing) setSaid({ store: next.store, text: t("No place was chosen."), failed: false });
        if (next.kind === "connect") setDraft(null);
      }
    } catch {
      // The person ended the wait: that is no failure.
      if (!controller.signal.aborted) setSaid({ store: next.store, text: failure, failed: true });
    } finally {
      if (waiting.current === controller) waiting.current = null;
      setAction(null);
      setVersion(value => value + 1);
    }
  };
  const connect = (store: CatalogStore, location: string | null) =>
    void run({ store: store.id, kind: "connect" }, signal => api.storeConnect({ store: store.id, location }, signal), t("The place could not be connected."));
  const disconnect = (store: CatalogStore, place: string) =>
    void run({ store: store.id, kind: "disconnect", place }, () => api.storeDisconnect({ store: store.id, location: place }), t("The place could not be forgotten."));
  const signOut = (store: CatalogStore) => void run({ store: store.id, kind: "signOut" }, () => api.storeSignOut(store.id), t("The sign-out failed."));
  const doing = (store: CatalogStore, kind: Action["kind"]) => action?.store === store.id && action.kind === kind;
  // A folder of this computer is chosen in the dialog of the system and connected at once; where there is no dialog, its path is written.
  const [choosing, setChoosing] = useState(false);
  const connectFolder = async (store: CatalogStore) => {
    if (action || choosing) return;
    setSaid(null);
    if (!api.pickFolder) { setDraft({ store: store.id, folder: "" }); return; }
    setChoosing(true);
    let pick: CatalogPick;
    try { pick = await api.pickFolder(t("Choose a folder for the artifacts")); } catch { pick = { status: "failed", path: null }; } finally { setChoosing(false); }
    if (pick.status === "ok" && pick.path) connect(store, pick.path);
    else if (pick.status === "unavailable" || pick.status === "failed") setDraft({ store: store.id, folder: "" });
  };

  return <section className="artifact-catalog-stores" aria-label={t("Stores")}>
    <header>
      <p className="artifact-catalog-stores-about">{t("Where an artifact is kept as one file, to share it and to keep its revisions: a folder of this computer, or a drive. CodeAlta reaches only the places you connect.")}</p>
      <Button variant="minimal" icon={<AppIcon name="refresh" size={14} />} aria-label={t("Refresh")} title={t("Refresh")} onClick={() => setVersion(value => value + 1)} />
    </header>
    {problem && <p className="artifact-catalog-problem" role="alert">{t("The stores could not be read.")} <span>{problem}</span></p>}
    {stores === null ? <p className="artifact-catalog-empty" role="status" aria-label={t("Loading…")}><ActivitySpinner size={16} /></p> : <ul>
      {stores.map(store => <li key={store.id} className="artifact-catalog-store" data-store={store.id}>
        <div className="artifact-catalog-store-head">
          <AppIcon name={store.local ? "folder" : "cloud"} size={16} />
          <strong>{store.name}</strong>
          {store.account && <Tag minimal title={t("Signed in as {account}", { account: store.account })}>{store.account}</Tag>}
          <span className="artifact-catalog-store-actions">
            {store.local
              ? <Button size="small" disabled={!!action || choosing} onClick={() => void connectFolder(store)}>{t("Connect a folder…")}</Button>
              : store.canConnect && <Button size="small" disabled={!!action && !doing(store, "connect")} loading={doing(store, "connect")} onClick={() => connect(store, null)}>
                {store.ready ? t("Connect a place") : t("Sign in")}
              </Button>}
            {!store.local && store.signedIn && <Button size="small" variant="minimal" disabled={!!action} loading={doing(store, "signOut")} onClick={() => signOut(store)}>{t("Sign out")}</Button>}
          </span>
        </div>
        {store.description && <p className="artifact-catalog-store-description">{sentence(store.description)}</p>}
        {!store.ready && store.message && <p className="artifact-catalog-empty">{sentence(store.message)}</p>}
        {store.places.length > 0 && <ul className="artifact-catalog-places" aria-label={t("Connected places")}>
          {store.places.map(place => <li key={place.id} className="artifact-catalog-place" title={place.id}>
            <span>{store.local ? place.id : place.name}</span>
            {!place.permanent && <button type="button" disabled={!!action} aria-label={t("Forget the place {name}", { name: store.local ? place.id : place.name })} title={t("Forget this place. Nothing in it is removed.")}
              onClick={() => disconnect(store, place.id)}><AppIcon name="close" size={12} /></button>}
          </li>)}
        </ul>}
        {draft?.store === store.id && <form className="artifact-catalog-draft" onSubmit={event => { event.preventDefault(); if (isFullPath(draft.folder.trim())) connect(store, draft.folder.trim()); }}>
          <label>{t("Full path of the folder")}<InputGroup autoFocus className="artifact-catalog-store-folder" value={draft.folder} maxLength={1024} disabled={!!action}
            intent={draft.folder.trim() && !isFullPath(draft.folder.trim()) ? "danger" : "none"} aria-invalid={!!draft.folder.trim() && !isFullPath(draft.folder.trim())}
            onValueChange={folder => setDraft({ store: store.id, folder })} /></label>
          <Button type="submit" intent="primary" loading={doing(store, "connect")} disabled={!!action || !isFullPath(draft.folder.trim())}>{t("Connect")}</Button>
          <Button variant="minimal" disabled={!!action} onClick={() => setDraft(null)}>{t("Cancel")}</Button>
        </form>}
        {!store.local && doing(store, "connect") && <p className="artifact-catalog-store-waiting" role="status">
          {t("Continue in your web browser: CodeAlta waits for you there.")} <Button size="small" variant="minimal" onClick={() => waiting.current?.abort()}>{t("Cancel")}</Button>
        </p>}
        {said?.store === store.id && <p className={said.failed ? "artifact-catalog-problem" : "artifact-catalog-empty"} role={said.failed ? "alert" : "status"}>{said.text}{said.detail && <> <span>{sentence(said.detail)}</span></>}</p>}
      </li>)}
    </ul>}
  </section>;
}
