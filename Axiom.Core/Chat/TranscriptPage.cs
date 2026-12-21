using System.Security.Cryptography;
using System.Text.Json;
using Malx_AI;

namespace Axiom.Core.Chat;

/// <summary>
/// The page that shows a whole chat in one web view. The Windows app uses one web view per message; on Linux each one
/// is a native window drawn above the app, so many of them would cover menus and dialogs.
/// Message text comes from models and is untrusted: MessageHtmlRenderer sanitizes it, and the page's security policy
/// runs only this file's script and loads nothing from the network.
/// </summary>
public static class TranscriptPage
{
    /// <summary>One message as the page draws it.</summary>
    public sealed record View(int Id, string Role, string? Html, string? Text, string Label, string? Status, string? Thinking, string ThinkingLabel, bool Working);

    // The default encoder also escapes < > & and line separators, so the result is safe inside a script.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static View Describe(int id, ChatMessage message)
    {
        bool assistant = message.Role == "assistant";
        bool rich = assistant && !message.IsStreaming && !message.PreferPlainTextRendering;
        return new View(id, message.Role,
            rich ? MessageHtmlRenderer.BuildBody(message.RichRenderContent) : null,
            rich ? null : assistant ? message.DisplayFormattedContent : message.Content,
            assistant ? message.ModelLabel ?? string.Empty : string.Empty,
            message.ShouldShowGenerationStatus ? message.GenerationStatusText : null,
            assistant && message.ShouldShowThinkingTrace ? message.FormattedThinkingContent ?? string.Empty : null,
            message.ThinkingTraceSettledLabel,
            message.IsThinkingTraceWorking);
    }

    public static string ResetScript(IEnumerable<View> messages) => $"axiom.reset({JsonSerializer.Serialize(messages, Json)})";
    public static string UpdateScript(IEnumerable<View> messages) => $"axiom.update({JsonSerializer.Serialize(messages, Json)})";
    public static string RemoveScript(int id) => $"axiom.remove({id})";

    /// <summary>The empty page in the active theme. Build it again after a theme change.</summary>
    public static string Build(string assetFolder)
    {
        AppThemePalette theme = AppTheme.Current;
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        string katex = ReadScript(assetFolder, "katex.min.js") + "\n" + ReadScript(assetFolder, "auto-render.min.js");
        return $$"""
            <!DOCTYPE html>
            <html><head><meta charset="utf-8">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'nonce-{{nonce}}'; style-src 'unsafe-inline'; font-src data:; img-src data:; base-uri 'none'; form-action 'none'">
            <style>{{MessageHtmlRenderer.BuildStyles()}}</style>
            <style>
            html { overflow-y: auto; } html, body { overflow-x: hidden; }
            ::-webkit-scrollbar { width: 10px; height: 8px; } ::-webkit-scrollbar-thumb { background: {{theme.BorderStrong}}; border-radius: 5px; border: 2px solid {{theme.Background}}; }
            body { background: {{theme.Background}}; font-family: 'Geist', system-ui, sans-serif; cursor: default; }
            pre, code { font-family: 'Cascadia Code', ui-monospace, 'SF Mono', Menlo, 'DejaVu Sans Mono', 'Liberation Mono', monospace; }
            #list { max-width: 720px; margin: 0 auto; padding: 8px 32px 24px; }
            .message.user { display: flex; flex-direction: column; align-items: flex-end; margin: 14px 8px 0 80px; }
            .message.user .bubble { background: {{theme.Surface}}; border: 1px solid {{theme.Border}}; border-radius: 12px; padding: 10px 16px; }
            .message.assistant { margin: 4px 8px 0; padding: 6px 4px; }
            .message.system { text-align: center; color: {{theme.TextSecondary}}; padding: 6px 8px; }
            .plain { white-space: pre-wrap; cursor: text; } .rich { cursor: text; }
            .rich > :last-child { margin-bottom: 0; }
            .actions { display: flex; align-items: center; gap: 8px; min-height: 28px; margin-top: 4px; font-size: 10px; color: {{theme.TextMuted}}; }
            .message.user .actions { opacity: 0; } .message.user:hover .actions, .message.user:focus-within .actions { opacity: 1; }
            button { font-family: inherit; color: {{theme.TextSecondary}}; background: transparent; border: 0; border-radius: 7px; cursor: pointer; }
            button:hover { background: {{theme.SurfaceHover}}; color: {{theme.Text}}; } button:focus-visible { outline: 2px solid {{theme.Accent}}; }
            .actions button { width: 28px; height: 28px; padding: 6px; } .actions svg { display: block; width: 16px; height: 16px; fill: none; stroke: currentColor; stroke-width: 1.4; stroke-linecap: round; stroke-linejoin: round; }
            .status { font-size: 13px; font-weight: 600; margin-bottom: 8px; background: linear-gradient(90deg, {{theme.TextMuted}} 35%, {{theme.Text}} 50%, {{theme.TextMuted}} 65%) 0 0 / 300% 100%; -webkit-background-clip: text; background-clip: text; color: transparent; animation: shimmer 2s linear infinite; }
            @keyframes shimmer { from { background-position: 100% 0; } to { background-position: 0 0; } }
            @media (prefers-reduced-motion: reduce) { .status { animation: none; color: {{theme.TextMuted}}; } }
            details.thinking { margin: 0 0 8px; color: {{theme.TextSecondary}}; font-size: 13px; } details.thinking summary { cursor: pointer; color: {{theme.TextMuted}}; }
            details.thinking div { white-space: pre-wrap; margin: 6px 0 0 4px; padding-left: 12px; border-left: 2px solid {{theme.Border}}; cursor: text; }
            .code { border: 1px solid {{theme.Border}}; border-radius: 10px; margin: 4px 0 12px; overflow: hidden; background: {{theme.Surface}}; }
            .code header { display: flex; justify-content: space-between; align-items: center; padding: 6px 8px 6px 12px; font-size: 10px; font-weight: 600; color: {{theme.TextMuted}}; }
            .code header button { font-size: 10px; padding: 4px 8px; } .code pre { border: 0; border-radius: 0; margin: 0; }
            </style>
            <script nonce="{{nonce}}">{{katex}}</script>
            </head><body><main id="list" role="log" aria-label="Conversation"></main>
            <script nonce="{{nonce}}">{{Script}}</script></body></html>
            """;
    }

    private static string ReadScript(string folder, string name)
    {
        string path = Path.Combine(folder, "KaTeX", name);
        return File.Exists(path) ? File.ReadAllText(path).Replace("</script", "<\\/script", StringComparison.OrdinalIgnoreCase) : string.Empty;
    }

    private const string Script = """
        (() => {
          const list = document.getElementById('list'), nodes = new Map(), opened = new Set();
          const post = message => { const text = JSON.stringify(message); if (window.invokeCSharpAction) invokeCSharpAction(text); else setTimeout(() => post(message), 30); };
          const make = (tag, name, text) => { const node = document.createElement(tag); if (name) node.className = name; if (text != null) node.textContent = text; return node; };
          const atBottom = () => innerHeight + scrollY >= document.documentElement.scrollHeight - 48;
          const toBottom = () => scrollTo(0, document.documentElement.scrollHeight);
          const copyIcon = '<svg viewBox="0 0 16 16" aria-hidden="true"><path d="M5.6,5.6 L13.2,5.6 L13.2,13.4 L5.6,13.4 Z M2.8,10.4 L2.8,2.8 L10.4,2.8"/></svg>';

          function finishRich(root) {
            for (const pre of root.querySelectorAll('pre')) {
              const code = pre.querySelector('code'), language = /language-([\w+#.-]+)/.exec(code?.className || '')?.[1] || 'code';
              const card = make('div', 'code'), head = make('header'), copy = make('button', '', 'Copy');
              copy.onclick = () => { post({ type: 'copy', text: pre.textContent.replace(/\n$/, '') }); copy.textContent = 'Copied'; setTimeout(() => copy.textContent = 'Copy', 1500); };
              head.append(make('span', '', language), copy); pre.replaceWith(card); card.append(head, pre);
            }
            if (typeof renderMathInElement === 'function')
              renderMathInElement(root, { delimiters: [{ left: '$$', right: '$$', display: true }, { left: '\\[', right: '\\]', display: true }, { left: '$', right: '$', display: false }, { left: '\\(', right: '\\)', display: false }],
                ignoredTags: ['script', 'noscript', 'style', 'textarea', 'pre', 'code', 'option'], throwOnError: false, trust: false });
          }

          function draw(message) {
            let node = nodes.get(message.id);
            if (!node) { node = make('article'); nodes.set(message.id, node); list.append(node); }
            // A streaming reply only grows: replace its text alone, so a selection elsewhere survives.
            const plain = node.querySelector(':scope > .plain');
            const key = JSON.stringify([message.html, message.status, message.thinking, message.working, message.label]);
            if (plain && message.html == null && node.dataset.key === key) { plain.textContent = message.text; return; }
            node.dataset.key = key;
            node.className = 'message ' + message.role;
            node.replaceChildren();
            if (message.status) node.append(make('div', 'status', message.status));
            if (message.thinking) {
              const box = make('details', 'thinking'); box.open = opened.has(message.id);
              box.ontoggle = () => box.open ? opened.add(message.id) : opened.delete(message.id);
              box.append(make('summary', '', message.thinkingLabel), make('div', '', message.thinking)); node.append(box);
            }
            if (message.html != null) { const rich = make('div', 'rich'); rich.innerHTML = message.html; finishRich(rich); node.append(rich); }
            else node.append(make('div', 'plain bubble', message.text));
            if (message.role !== 'system' && !message.status) {
              const actions = make('div', 'actions'), copy = make('button'); copy.innerHTML = copyIcon; copy.title = 'Copy'; copy.setAttribute('aria-label', 'Copy');
              copy.onclick = () => post({ type: 'copyMessage', id: message.id });
              if (message.label) actions.append(make('span', '', message.label)); actions.append(copy); node.append(actions);
            }
          }

          window.axiom = {
            reset(messages) { nodes.clear(); opened.clear(); list.replaceChildren(); messages.forEach(draw); toBottom(); },
            update(messages) { const follow = atBottom(), added = messages.some(m => !nodes.has(m.id)); messages.forEach(draw); if (follow || added) toBottom(); },
            remove(id) { nodes.get(id)?.remove(); nodes.delete(id); }
          };
          // Links never navigate this page: the app opens them in the default browser.
          document.addEventListener('click', event => { const link = event.target.closest?.('a'); if (link) { event.preventDefault(); post({ type: 'link', url: link.getAttribute('href') || '' }); } }, true);
          post({ type: 'ready' });
        })();
        """;
}
