import { useEffect, useState } from "react";
import { Button, InputGroup, Tag } from "@blueprintjs/core";
import { html, InspectorHeader, PropertyPanel, PropertyRow, PropertySection, useAlta, useArtifactAction } from "codealta";

export default function ChecklistEditor() {
  const alta = useAlta();
  const [state, setState] = useState(null);
  const [items, setItems] = useState([]);
  const [filter, setFilter] = useState("all");
  const [newTitle, setNewTitle] = useState("");
  const [busy, setBusy] = useState(false);

  // Expose the `checklist.filter` live view action to agents (`alta artifact view do <ref> checklist.filter`).
  useArtifactAction("checklist.filter", raw => {
    const status = raw && typeof raw === "object" ? raw.status : undefined;
    if (status !== "all" && status !== "open" && status !== "done") {
      throw new Error("status must be 'all', 'open', or 'done'.");
    }
    setFilter(status);
    return { filter: status };
  });

  useEffect(() => {
    let active = true;
    const load = async () => {
      const current = await alta.rpc.invoke("artifact.state");
      if (!active) return;
      setState(current);
      const res = await alta.rpc.invoke("artifact.operate", { operation: "list-items", expectedRevision: current.revision });
      if (active && res?.output?.items) setItems(res.output.items);
    };
    void load();
    let unsubscribe = null;
    void alta.rpc.subscribe("artifact.state", next => {
      if (!active) return;
      setState(next);
      void alta.rpc.invoke("artifact.operate", { operation: "list-items", expectedRevision: next.revision })
        .then(res => { if (active && res?.output?.items) setItems(res.output.items); })
        .catch(() => undefined);
    }).then(stop => {
      if (!active) stop();
      else unsubscribe = stop;
    });
    return () => { active = false; unsubscribe?.(); };
  }, [alta]);

  const addItem = async () => {
    if (!state || !newTitle.trim() || busy) return;
    setBusy(true);
    try {
      await alta.rpc.invoke("artifact.operate", {
        operation: "add-item",
        input: { title: newTitle.trim(), done: false },
        expectedRevision: state.revision,
      });
      setNewTitle("");
    } finally {
      setBusy(false);
    }
  };

  const visible = items.filter(item => filter === "all" || (filter === "done" ? item.done : !item.done));

  return html`<${PropertyPanel}>
    <${InspectorHeader} title="Checklist" subtitle=${`${items.length} items`} />
    <${PropertySection} title="Filter">
      <${PropertyRow} label="Show">
        <div style=${{ display: "flex", gap: "6px" }}>
          ${["all", "open", "done"].map(kind => html`
            <${Button} key=${kind} size="small" active=${filter === kind} onClick=${() => setFilter(kind)}>${kind}<//>
          `)}
        </div>
      <//>
    <//>
    <${PropertySection} title="Add item">
      <div style=${{ display: "flex", gap: "6px" }}>
        <${InputGroup} value=${newTitle} placeholder="New checklist item…" onValueChange=${setNewTitle} fill />
        <${Button} intent="primary" loading=${busy} onClick=${addItem}>Add<//>
      </div>
    <//>
    <${PropertySection} title="Items">
      ${visible.map(item => html`
        <${PropertyRow} key=${item.id} label=${item.title}>
          <${Tag} minimal intent=${item.done ? "success" : "primary"}>${item.done ? "Done" : "Open"}<//>
        <//>
      `)}
    <//>
  <//>`;
}
