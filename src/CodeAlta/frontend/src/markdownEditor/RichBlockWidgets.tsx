import { useContext, useEffect, useMemo, useState, useSyncExternalStore } from "react";
import { Button, Tooltip } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { highlightCode } from "../codeHighlight";
import { diagramAppearance, diagrams } from "../diagrams";
import { frontMatterEntries } from "../markdown";
import { MarkdownChartDataContext, MarkdownContent, MarkdownImagesContext, MarkdownLinkScopeContext } from "../MarkdownContent";
import { markdownHrefKind } from "../markdownLinks";
import { equationKey } from "../markdownMath";
import { loadedMath, loadMath } from "../math";
import { appearanceKey, subscribeAppearance } from "../shellColors";
import { charts, vegaLiteAppearance, type ChartData } from "../vegaLite/vegaLite";
import type { GfmAlertInfo } from "./markdownParser";

/** Live-rendered Mermaid diagram widget (uses CodeAlta's Pele engine). Click to edit raw source. */
export function MermaidBlockWidget({
  code,
  readOnly,
  onEditSource,
}: Readonly<{
  code: string;
  readOnly: boolean;
  onEditSource: () => void;
}>) {
  const appearanceId = useSyncExternalStore(subscribeAppearance, appearanceKey);
  const [tick, setTick] = useState(0);
  const look = useMemo(() => diagramAppearance(780), [appearanceId]);
  const svg = diagrams.get(code, look);
  const refusal = diagrams.refusal(code, look);

  useEffect(() => {
    if (svg !== undefined) return;
    let active = true;
    void diagrams.draw(code, look).then(() => {
      if (active) setTick(v => v + 1);
    });
    return () => { active = false; };
  }, [code, look, svg, tick]);

  return (
    <div
      className="ca-md-block-widget ca-md-diagram-widget"
      role="region"
      aria-label="Mermaid diagram"
      onClick={() => { if (!readOnly) onEditSource(); }}
    >
      {!readOnly && (
        <div className="ca-md-block-widget-bar" onClick={e => e.stopPropagation()}>
          <Tooltip content="Edit Mermaid source">
            <Button size="small" minimal icon={<AppIcon name="code" size={12} />} text="Edit" onClick={onEditSource} />
          </Tooltip>
        </div>
      )}
      {svg ? (
        <div dangerouslySetInnerHTML={{ __html: svg }} />
      ) : refusal ? (
        <div>
          <pre style={{ margin: 0 }}>{code}</pre>
          <div className="ca-md-diagram-error">Mermaid error: {refusal}</div>
        </div>
      ) : svg === null ? (
        <pre style={{ margin: 0 }}>{code || "(empty mermaid diagram)"}</pre>
      ) : (
        <div className="ca-md-diagram-loading">Rendering diagram…</div>
      )}
    </div>
  );
}

/** Live-rendered Vega-Lite chart widget. Click to edit raw JSON spec. */
export function VegaLiteBlockWidget({
  code,
  readOnly,
  onEditSource,
}: Readonly<{
  code: string;
  readOnly: boolean;
  onEditSource: () => void;
}>) {
  const appearanceId = useSyncExternalStore(subscribeAppearance, appearanceKey);
  const scope = useContext(MarkdownLinkScopeContext);
  const readChartData = useContext(MarkdownChartDataContext);
  const [tick, setTick] = useState(0);

  const chartScope = scope && (scope.sessionId || scope.projectId) ? scope : null;
  const chartScopeKey = chartScope ? JSON.stringify([chartScope.sessionId ?? null, chartScope.projectId ?? null, chartScope.directory ?? null]) : null;
  const chartData = useMemo<ChartData | null>(() => readChartData && chartScope && chartScopeKey
    ? { key: chartScopeKey, read: path => readChartData(path, chartScope) }
    : null, [readChartData, chartScope, chartScopeKey]);

  const look = useMemo(() => vegaLiteAppearance(), [appearanceId]);
  const lookup = charts.lookup(code, look, chartData);
  const svg = lookup.svg;
  const refusal = lookup.refused;

  useEffect(() => {
    if (!lookup.pending) return;
    let active = true;
    void charts.draw(code, look, chartData).then(() => {
      if (active) setTick(v => v + 1);
    });
    return () => { active = false; };
  }, [code, look, chartData, lookup.pending, tick]);

  return (
    <div
      className="ca-md-block-widget ca-md-diagram-widget"
      role="region"
      aria-label="Vega-Lite chart"
      onClick={() => { if (!readOnly) onEditSource(); }}
    >
      {!readOnly && (
        <div className="ca-md-block-widget-bar" onClick={e => e.stopPropagation()}>
          <Tooltip content="Edit Vega-Lite spec">
            <Button size="small" minimal icon={<AppIcon name="code" size={12} />} text="Edit" onClick={onEditSource} />
          </Tooltip>
        </div>
      )}
      {svg ? (
        <div dangerouslySetInnerHTML={{ __html: svg }} />
      ) : refusal ? (
        <div>
          <pre style={{ margin: 0 }}>{code}</pre>
          <div className="ca-md-diagram-error">Chart error: {refusal}</div>
        </div>
      ) : (
        <div className="ca-md-diagram-loading">Rendering chart…</div>
      )}
    </div>
  );
}

/** Display math (`$$ ... $$`, `\[ ... \]`, or ```` ```math ````) widget rendered via KaTeX. Click to edit in the visual equation editor. */
export function MathBlockWidget({
  formula,
  readOnly,
  onEditSource,
  onEditEquation,
}: Readonly<{
  formula: string;
  readOnly: boolean;
  onEditSource: () => void;
  onEditEquation?: () => void;
}>) {
  const [tick, setTick] = useState(0);
  const mathLib = loadedMath();

  useEffect(() => {
    if (mathLib) return;
    let active = true;
    void loadMath().then(() => {
      if (active) setTick(v => v + 1);
    }, () => { /* fallback to source */ });
    return () => { active = false; };
  }, [mathLib, tick]);

  const renderedHtml = useMemo(() => {
    if (!mathLib) return null;
    return mathLib.formulas().render(formula, true);
  }, [mathLib, formula]);

  return (
    <div
      className="ca-md-block-widget ca-md-math-block-widget"
      role="region"
      aria-label="Math equation"
      onClick={() => {
        if (readOnly) return;
        if (onEditEquation) onEditEquation();
        else onEditSource();
      }}
    >
      {!readOnly && (
        <div className="ca-md-block-widget-bar" onClick={e => e.stopPropagation()}>
          {onEditEquation && (
            <Tooltip content={`Edit equation (${equationKey})`}>
              <Button size="small" minimal icon={<AppIcon name="sigma" size={12} />} text="Edit" onClick={onEditEquation} />
            </Tooltip>
          )}
          <Tooltip content="Edit LaTeX source">
            <Button size="small" minimal icon={<AppIcon name="code" size={12} />} text={onEditEquation ? "Source" : "Edit"} onClick={onEditSource} />
          </Tooltip>
        </div>
      )}
      {renderedHtml ? (
        <div dangerouslySetInnerHTML={{ __html: renderedHtml }} />
      ) : (
        <code className="cm-md-math-source">{formula}</code>
      )}
    </div>
  );
}

/** Syntax-highlighted fenced code block widget using CodeAlta's `highlightCode`. */
export function CodeBlockWidget({
  language,
  code,
  readOnly,
  onEditSource,
}: Readonly<{
  language: string;
  code: string;
  readOnly: boolean;
  onEditSource: () => void;
}>) {
  const [copied, setCopied] = useState(false);
  const highlighted = useMemo(() => (language ? highlightCode(code, language) : null), [code, language]);

  const copyCode = (e: React.MouseEvent) => {
    e.stopPropagation();
    void navigator.clipboard?.writeText(code).then(() => {
      setCopied(true);
      setTimeout(() => setCopied(false), 1500);
    }, () => undefined);
  };

  return (
    <div
      className="ca-md-block-widget ca-md-code-widget"
      onClick={() => { if (!readOnly) onEditSource(); }}
    >
      <div className="ca-md-code-widget-head" onClick={e => e.stopPropagation()}>
        <span>{language || "text"}</span>
        <span style={{ display: "inline-flex", gap: 4 }}>
          <Button
            size="small"
            minimal
            icon={<AppIcon name={copied ? "check" : "copy"} size={12} />}
            text={copied ? "Copied" : "Copy"}
            onClick={copyCode}
          />
          {!readOnly && (
            <Button
              size="small"
              minimal
              icon={<AppIcon name="edit" size={12} />}
              text="Edit"
              onClick={onEditSource}
            />
          )}
        </span>
      </div>
      <pre>
        {highlighted ? (
          <code className={`hljs language-${language}`} dangerouslySetInnerHTML={{ __html: highlighted }} />
        ) : (
          <code>{code}</code>
        )}
      </pre>
    </div>
  );
}

const ALERT_ICONS: Readonly<Record<GfmAlertInfo["kind"], "info" | "improvement" | "error" | "warning">> = {
  note: "info",
  tip: "improvement",
  important: "error",
  warning: "warning",
  caution: "error",
};

/** Rendered GFM alert callout (`> [!NOTE]`, `[!TIP]`, `[!WARNING]`, etc.). */
export function GfmAlertWidget({
  alert,
  readOnly,
  onEditSource,
}: Readonly<{
  alert: GfmAlertInfo;
  readOnly: boolean;
  onEditSource: () => void;
}>) {
  return (
    <div
      className="ca-md-block-widget ca-md-alert-widget"
      data-kind={alert.kind}
      role="note"
      onClick={() => { if (!readOnly) onEditSource(); }}
    >
      {!readOnly && (
        <div className="ca-md-block-widget-bar" onClick={e => e.stopPropagation()}>
          <Button size="small" minimal icon={<AppIcon name="edit" size={12} />} text="Edit" onClick={onEditSource} />
        </div>
      )}
      <div className="ca-md-alert-title">
        <AppIcon name={ALERT_ICONS[alert.kind]} size={14} />
        <span>{alert.label}</span>
      </div>
      <div className="ca-md-alert-body">
        <MarkdownContent source={alert.bodyMarkdown} document />
      </div>
    </div>
  );
}

/**
 * Leading YAML front matter rendered identically to CodeAlta's Preview (`.markdown-front-matter`
 * key-value table via `frontMatterEntries`). Click anywhere to reveal and edit the raw YAML source.
 */
export function FrontMatterWidget({
  body,
  readOnly,
  onEditSource,
}: Readonly<{
  body: string;
  readOnly: boolean;
  onEditSource: () => void;
}>) {
  const entries = useMemo(() => frontMatterEntries(body), [body]);
  const openEdit = () => {
    if (!readOnly) onEditSource();
  };

  return (
    <div
      className="ca-md-block-widget ca-md-frontmatter-host"
      role="button"
      tabIndex={readOnly ? -1 : 0}
      aria-label="YAML front matter"
      onClick={openEdit}
      onKeyDown={e => {
        if (!readOnly && (e.key === "Enter" || e.key === " ")) {
          e.preventDefault();
          onEditSource();
        }
      }}
    >
      {!readOnly && (
        <div className="ca-md-block-widget-bar" onClick={e => e.stopPropagation()}>
          <Tooltip content="Edit front matter YAML">
            <Button size="small" minimal icon={<AppIcon name="edit" size={12} />} text="Edit" onClick={onEditSource} />
          </Tooltip>
        </div>
      )}
      {entries && entries.length > 0 ? (
        <table className="markdown-front-matter">
          <tbody>
            {entries.map((entry, idx) => (
              <tr key={`${entry.key}:${idx}`}>
                <th scope="row">{entry.key}</th>
                <td>
                  {"text" in entry ? (
                    entry.text
                  ) : "yaml" in entry ? (
                    <pre><code className="language-yaml">{`${entry.yaml}\n`}</code></pre>
                  ) : (
                    <ul>
                      {entry.items.map((item, itemIdx) => (
                        <li key={itemIdx}>{item}</li>
                      ))}
                    </ul>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      ) : (
        <div className="markdown-front-matter">
          <pre><code className="language-yaml">{`${body}\n`}</code></pre>
        </div>
      )}
    </div>
  );
}

/** Local or web image widget resolved through CodeAlta's `MarkdownImagesContext` (block or inline). */
export function ImageBlockWidget({
  alt,
  src,
  title,
  attrBadge,
  inline = false,
  asSpan = false,
  readOnly,
  onEditSource,
}: Readonly<{
  alt: string;
  src: string;
  title?: string | null;
  attrBadge?: string | null;
  inline?: boolean;
  asSpan?: boolean;
  readOnly: boolean;
  onEditSource: () => void;
}>) {
  const images = useContext(MarkdownImagesContext);
  const scope = useContext(MarkdownLinkScopeContext);
  const kind = markdownHrefKind(src);
  const [resolvedUrl, setResolvedUrl] = useState<string | null>(() => {
    if (kind === "file" && images) return images.peek(src, scope)?.url ?? null;
    return null;
  });
  const [failed, setFailed] = useState(false);

  useEffect(() => {
    setFailed(false);
    if (kind === "file" && images) {
      const known = images.peek(src, scope);
      if (known !== undefined) {
        setResolvedUrl(known?.url ?? null);
        return;
      }
      setResolvedUrl(null);
      let active = true;
      void images.load(src, scope).then(img => {
        if (active) setResolvedUrl(img?.url ?? null);
      }, () => {
        if (active) setResolvedUrl(null);
      });
      return () => { active = false; };
    }
    setResolvedUrl(null);
  }, [src, kind, images, scope]);

  const tooltip = readOnly
    ? (title || alt || src)
    : `${title || alt || src} — Click to edit image link`;
  const handleClick = (event: React.MouseEvent) => {
    if (readOnly) return;
    event.preventDefault();
    event.stopPropagation();
    onEditSource();
  };

  if (inline) {
    return (
      <span
        className="ca-md-inline-image-widget"
        title={tooltip}
        onClick={handleClick}
      >
        {resolvedUrl && !failed ? (
          <img src={resolvedUrl} alt={alt} draggable={false} onError={() => setFailed(true)} />
        ) : (
          <span className="ca-md-inline-image-fallback">
            <AppIcon name="fileImage" size={12} /> {alt || src}
          </span>
        )}
      </span>
    );
  }

  const Tag = asSpan ? "span" : "div";
  return (
    <Tag
      className="ca-md-block-widget ca-md-image-widget"
      title={tooltip}
      onClick={handleClick}
    >
      {resolvedUrl && !failed ? (
        <img src={resolvedUrl} alt={alt} draggable={false} onError={() => setFailed(true)} />
      ) : (
        <span className="ca-md-image-caption">
          <AppIcon name="fileImage" size={13} /> {alt || src}
        </span>
      )}
      {resolvedUrl && !failed && (alt || attrBadge) && (
        <span className="ca-md-image-caption">
          {alt}
          {attrBadge && <code className="ca-md-image-attr-badge">{attrBadge}</code>}
        </span>
      )}
    </Tag>
  );
}

/** Strips active elements, event handlers, and external URLs from inline SVG markup and returns an isolated data-URI image. */
export function sanitizeInlineSvgToDataUri(raw: string): string | null {
  try {
    const parser = new DOMParser();
    const doc = parser.parseFromString(raw, "image/svg+xml");
    const svg = doc.documentElement;
    if (!svg || svg.localName.toLowerCase() !== "svg" || doc.querySelector("parsererror")) return null;
    if (!svg.getAttribute("xmlns")) {
      svg.setAttribute("xmlns", "http://www.w3.org/2000/svg");
    }
    const forbidden = new Set(["script", "foreignobject", "iframe", "object", "embed", "animate", "animatemotion", "animatetransform", "set", "style"]);
    const stripExternalCss = (value: string) => value
      .replace(/@import\b[^;]*;?/gi, "")
      .replace(/url\(\s*(['"]?)(?!#)[^)]*\1\s*\)/gi, "none");
    const walk = (el: Element) => {
      for (const child of Array.from(el.children)) {
        if (forbidden.has(child.localName.toLowerCase())) {
          child.remove();
        } else {
          walk(child);
        }
      }
      for (const attr of Array.from(el.attributes)) {
        const name = attr.name.toLowerCase();
        if (name.startsWith("on")) {
          el.removeAttribute(attr.name);
        } else if (name === "style") {
          el.setAttribute(attr.name, stripExternalCss(attr.value));
        } else if (name === "href" || name === "xlink:href" || name === "src") {
          if (!attr.value.trim().startsWith("#")) el.removeAttribute(attr.name);
        }
      }
    };
    walk(svg);
    const serialized = new XMLSerializer().serializeToString(svg);
    return `data:image/svg+xml;charset=utf-8,${encodeURIComponent(serialized)}`;
  } catch {
    return null;
  }
}

/** Extracts a concise, safe plain-text summary (one line per block element) from an HTML snippet. */
function extractHtmlPreviewLines(rawHtml: string): readonly { tag: string; summary: string }[] {
  try {
    const parser = new DOMParser();
    const doc = parser.parseFromString(`<body>${rawHtml}</body>`, "text/html");
    const items: { tag: string; summary: string }[] = [];
    for (const child of Array.from(doc.body.children)) {
      const tag = child.localName.toLowerCase();
      if (tag === "script" || tag === "style") continue;
      const cls = child.getAttribute("class")?.trim();
      const label = cls ? `<${tag}.${cls.split(/\s+/)[0]}>` : `<${tag}>`;
      const img = child.querySelector("img");
      const text = (child.textContent ?? "").replace(/\s+/g, " ").trim();
      const summary = text || (img ? `[image: ${img.getAttribute("alt") || img.getAttribute("src") || "img"}]` : label);
      items.push({ tag: label, summary: summary.length > 140 ? `${summary.slice(0, 139)}…` : summary });
    }
    return items.slice(0, 8);
  } catch {
    return [];
  }
}

/**
 * Clean, safe preview card for raw HTML / inline SVG blocks in Markdown documents (including Slides `deck.md`).
 * Renders sanitized inline SVGs visually and structured HTML blocks as readable summary cards with optional
 * syntax-highlighted HTML source inspection — clicking opens raw source editing in CodeMirror.
 */
export function HtmlBlockWidget({
  html,
  readOnly,
  onEditSource,
}: Readonly<{
  html: string;
  readOnly: boolean;
  onEditSource: () => void;
}>) {
  const [showSource, setShowSource] = useState(false);
  const trimmed = html.trim();
  const isSvg = /^<svg\b/i.test(trimmed);
  const safeSvgUri = useMemo(() => (isSvg ? sanitizeInlineSvgToDataUri(trimmed) : null), [isSvg, trimmed]);
  const summaryLines = useMemo(() => (!isSvg ? extractHtmlPreviewLines(trimmed) : []), [isSvg, trimmed]);
  const highlighted = useMemo(() => (showSource || (!safeSvgUri && summaryLines.length === 0) ? highlightCode(trimmed, "xml") : null), [showSource, safeSvgUri, summaryLines.length, trimmed]);

  return (
    <div
      className="ca-md-block-widget ca-md-html-widget"
      role="region"
      aria-label={isSvg ? "Inline SVG block" : "HTML block"}
      onClick={() => { if (!readOnly) onEditSource(); }}
    >
      <div className="ca-md-html-widget-head" onClick={e => e.stopPropagation()}>
        <span className="ca-md-html-widget-badge">{isSvg ? "SVG" : "HTML"}</span>
        <span className="ca-md-html-widget-actions">
          {(safeSvgUri || summaryLines.length > 0) && (
            <Button
              size="small"
              minimal
              icon={<AppIcon name={showSource ? "window" : "code"} size={12} />}
              text={showSource ? "Preview" : "Source"}
              onClick={() => setShowSource(s => !s)}
            />
          )}
          {!readOnly && (
            <Button
              size="small"
              minimal
              icon={<AppIcon name="edit" size={12} />}
              text="Edit"
              onClick={onEditSource}
            />
          )}
        </span>
      </div>

      {!showSource && safeSvgUri ? (
        <div className="ca-md-html-svg-preview">
          <img className="ca-md-html-svg-img" src={safeSvgUri} alt="Inline SVG preview" draggable={false} />
        </div>
      ) : !showSource && summaryLines.length > 0 ? (
        <div className="ca-md-html-summary">
          {summaryLines.map((item, idx) => (
            <div key={idx} className="ca-md-html-summary-row">
              <span className="ca-md-html-summary-tag">{item.tag}</span>
              <span className="ca-md-html-summary-text">{item.summary}</span>
            </div>
          ))}
        </div>
      ) : (
        <pre className="ca-md-html-source">
          {highlighted ? (
            <code className="hljs language-xml" dangerouslySetInnerHTML={{ __html: highlighted }} />
          ) : (
            <code>{trimmed}</code>
          )}
        </pre>
      )}
    </div>
  );
}
