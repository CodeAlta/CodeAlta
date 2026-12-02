using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace CodeAlta.Artifacts;

/// <summary>
/// The page a Markdown file of an artifact is shown as: a document of the host that carries the text and renders it
/// with the libraries the host gives the pages (<see cref="ArtifactContent.LibraryPrefix"/>). The text is rendered as a
/// document, not as a program: what it holds of HTML is sanitized. Where a library is missing, the text shows as it is
/// written.
/// </summary>
public static partial class ArtifactMarkdownPage
{
    /// <summary>The largest Markdown file that is shown as a page: a larger one is given as the text it is.</summary>
    public const int MaximumBytes = 4 * 1024 * 1024;

    /// <summary>Tells whether a file is a Markdown text, by its name.</summary>
    /// <param name="path">The path or the name of the file.</param>
    /// <returns><see langword="true"/> for <c>.md</c> and <c>.markdown</c>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public static bool IsMarkdown(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var extension = Path.GetExtension(path);
        return extension.Equals(".md", StringComparison.OrdinalIgnoreCase) || extension.Equals(".markdown", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Tells whether a request for a file asks to show it: a browser that goes to an address says it takes a page
    /// (<c>Accept: text/html</c>), and a script that reads a file does not. A page that reads its own Markdown gets
    /// the text.
    /// </summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="accept">The <c>Accept</c> header of the request; null when it has none.</param>
    /// <returns><see langword="true"/> when the file is a Markdown text and the request is one to show a page.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public static bool IsShown(string path, string? accept)
        => IsMarkdown(path) && accept is not null && accept.Contains("text/html", StringComparison.OrdinalIgnoreCase);

    /// <summary>Builds the page that shows a Markdown text.</summary>
    /// <param name="markdown">The bytes of the file, in UTF-8.</param>
    /// <param name="title">The title of the page.</param>
    /// <param name="libraries">The path of the libraries of the host from the root of the server, as <c>/v/&lt;token&gt;/_codealta/host/</c> (<see cref="ArtifactContent.HostLibraryPrefix"/>).</param>
    /// <returns>The document, in UTF-8.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="title"/> or <paramref name="libraries"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="libraries"/> is not such a path, or the text is larger than <see cref="MaximumBytes"/>.</exception>
    public static byte[] Build(ReadOnlySpan<byte> markdown, string title, string libraries)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(libraries);
        if (markdown.Length > MaximumBytes) throw new ArgumentException($"A Markdown file is shown as a page up to {MaximumBytes / (1024 * 1024)} MiB.", nameof(markdown));
        if (!LibrariesPath().IsMatch(libraries)) throw new ArgumentException("The path of the libraries is a path from the root of the server that ends with a slash.", nameof(libraries));
        if (markdown.StartsWith(Encoding.UTF8.Preamble)) markdown = markdown[Encoding.UTF8.Preamble.Length..];
        // The text is in the document, as text: it shows without a script, and the script reads it from there. The
        // title and the text are put at their places, and are not read again: nothing they hold is taken for a place.
        var page = Template.Replace("{{lib}}", libraries, StringComparison.Ordinal);
        var (titleAt, textAt) = (page.IndexOf(TitlePlace, StringComparison.Ordinal), page.IndexOf(TextPlace, StringComparison.Ordinal));
        var document = new StringBuilder(page.Length + title.Length + markdown.Length + markdown.Length / 8)
            .Append(page, 0, titleAt).Append(WebUtility.HtmlEncode(title))
            .Append(page, titleAt + TitlePlace.Length, textAt - titleAt - TitlePlace.Length).Append(WebUtility.HtmlEncode(Encoding.UTF8.GetString(markdown)))
            .Append(page, textAt + TextPlace.Length, page.Length - textAt - TextPlace.Length);
        return Encoding.UTF8.GetBytes(document.ToString());
    }

    private const string TitlePlace = "{{title}}", TextPlace = "{{text}}";

    [GeneratedRegex(@"^/([A-Za-z0-9_-]+/)*$", RegexOptions.CultureInvariant)]
    private static partial Regex LibrariesPath();

    // A `pre` drops the line break that follows its opening, so one is written there. The lines end as they do in a
    // page, however this file is checked out.
    private static readonly string Template = """
        <!doctype html>
        <html>
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>{{title}}</title>
        <link rel="stylesheet" href="{{lib}}katex@0/katex.min.css">
        <link rel="stylesheet" href="{{lib}}highlight.js@11/github.min.css" id="code-light">
        <link rel="stylesheet" href="{{lib}}highlight.js@11/github-dark.min.css" id="code-dark" disabled>
        <style>
        :root { color-scheme: light dark; --text: #1f2328; --soft: #59636e; --page: #ffffff; --line: #d1d9e0; --block: #f6f8fa; --link: #0969da; }
        @media (prefers-color-scheme: dark) { :root { --text: #f0f6fc; --soft: #9198a1; --page: #0d1117; --line: #3d444d; --block: #151b23; --link: #4493f8; } }
        :root[data-codealta-theme="light"] { color-scheme: light; --text: #1f2328; --soft: #59636e; --page: #ffffff; --line: #d1d9e0; --block: #f6f8fa; --link: #0969da; }
        :root[data-codealta-theme="dark"] { color-scheme: dark; --text: #f0f6fc; --soft: #9198a1; --page: #0d1117; --line: #3d444d; --block: #151b23; --link: #4493f8; }
        body { margin: 0; background: var(--page); color: var(--text); font: 16px/1.6 system-ui, -apple-system, "Segoe UI", sans-serif; }
        main { box-sizing: border-box; max-width: 54rem; margin: 0 auto; padding: 2rem 1.5rem 4rem; overflow-wrap: break-word; }
        main > pre#source { white-space: pre-wrap; font: 14px/1.5 ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; margin: 0; }
        h1, h2, h3, h4, h5, h6 { line-height: 1.25; margin: 1.6em 0 0.6em; }
        h1, h2 { padding-bottom: 0.3em; border-bottom: 1px solid var(--line); }
        main > :first-child { margin-top: 0; }
        a { color: var(--link); }
        img, video, svg { max-width: 100%; }
        code { font: 0.875em ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; background: var(--block); padding: 0.15em 0.35em; border-radius: 4px; }
        pre { background: var(--block); padding: 1rem; border-radius: 6px; overflow: auto; line-height: 1.45; }
        pre code { background: none; padding: 0; font-size: 0.875rem; }
        blockquote { margin: 0; padding: 0 1em; color: var(--soft); border-left: 0.25em solid var(--line); }
        table { border-collapse: collapse; display: block; max-width: 100%; overflow: auto; }
        th, td { border: 1px solid var(--line); padding: 0.4em 0.8em; }
        th { background: var(--block); }
        hr { border: 0; border-top: 1px solid var(--line); margin: 2em 0; }
        .math[data-display="1"] { display: block; text-align: center; margin: 1em 0; overflow-x: auto; }
        </style>
        <script src="{{lib}}markdown-it@15/markdown-it.min.js"></script>
        <script src="{{lib}}dompurify@3/purify.min.js"></script>
        <script src="{{lib}}highlight.js@11/highlight.min.js"></script>
        <script src="{{lib}}katex@0/katex.min.js"></script>
        </head>
        <body>
        <main id="page"><pre id="source">
        {{text}}</pre></main>
        <script>
        (() => {
          const page = document.getElementById("page"), source = document.getElementById("source");
          // The colors of the code follow the theme of the window, and the one of the system where no window says it.
          const themed = () => {
            const dark = (document.documentElement.dataset.codealtaTheme ?? (matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light")) === "dark";
            document.getElementById("code-light").disabled = dark;
            document.getElementById("code-dark").disabled = !dark;
          };
          themed();
          new MutationObserver(themed).observe(document.documentElement, { attributes: true, attributeFilter: ["data-codealta-theme"] });
          matchMedia("(prefers-color-scheme: dark)").addEventListener("change", themed);
          // Without the libraries of the host, the text stays as it is written.
          if (typeof markdownit !== "function" || typeof DOMPurify === "undefined") return;
          const highlight = (code, language) => {
            try {
              if (typeof hljs !== "undefined" && language && hljs.getLanguage(language)) return hljs.highlight(code, { language, ignoreIllegals: true }).value;
            } catch { /* The code shows without colors. */ }
            return "";
          };
          const markdown = markdownit({ html: true, linkify: true, highlight });
          if (typeof katex !== "undefined") {
            // A formula is kept from the rules of the text ($a_b$ is no emphasis), and drawn once the page is made.
            markdown.inline.ruler.after("escape", "math", (state, silent) => {
              const text = state.src, start = state.pos;
              if (text.charCodeAt(start) !== 36) return false;
              const display = text.charCodeAt(start + 1) === 36, mark = display ? 2 : 1;
              let end = start + mark;
              for (;;) {
                end = text.indexOf(display ? "$$" : "$", end);
                if (end < 0 || end + mark > state.posMax) return false;
                // An escaped mark ends nothing: one that an odd number of backslashes precedes.
                let escapes = 0;
                while (text.charCodeAt(end - 1 - escapes) === 92) escapes++;
                if (escapes % 2 === 0) break;
                end++;
              }
              const formula = text.slice(start + mark, end);
              // "$5 and $6" is no formula: one starts and ends on what is no space, and no digit follows it.
              if (!formula.trim() || (!display && (/^\s|\s$/.test(formula) || /[0-9]/.test(text.charAt(end + 1))))) return false;
              if (!silent) Object.assign(state.push("math", "", 0), { content: formula, meta: display });
              state.pos = end + mark;
              return true;
            });
            markdown.renderer.rules.math = (tokens, index) =>
              `<span class="math" data-display="${tokens[index].meta ? 1 : 0}">${markdown.utils.escapeHtml(tokens[index].content)}</span>`;
          }

          // A document, not a page of its own: no script, and no style sheet that would restyle everything around the text.
          const rendered = DOMPurify.sanitize(markdown.render(source.textContent), { FORBID_TAGS: ["style"] });
          page.innerHTML = rendered;
          for (const math of page.querySelectorAll("span.math")) {
            try {
              katex.render(math.textContent, math, { displayMode: math.dataset.display === "1", throwOnError: false });
            } catch { /* The formula shows as it is written. */ }
          }
        })();
        </script>
        </body>
        </html>

        """.ReplaceLineEndings("\n");
}
