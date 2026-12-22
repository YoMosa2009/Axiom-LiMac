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
    public sealed record View(int Id, string Role, string? Html, string? Text, string Label, string? Status, string? Thinking, string ThinkingLabel, bool Working, bool Pinned = false, IReadOnlyList<string>? Pictures = null);

    // The default encoder also escapes < > & and line separators, so the result is safe inside a script.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <param name="pictures">The message's pictures as data: addresses; the page loads nothing else.</param>
    public static View Describe(int id, ChatMessage message, IReadOnlyList<string>? pictures = null)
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
            message.IsThinkingTraceWorking, message.IsPinned, pictures);
    }

    public static string ResetScript(IEnumerable<View> messages) => $"axiom.reset({JsonSerializer.Serialize(messages, Json)})";
    public static string UpdateScript(IEnumerable<View> messages) => $"axiom.update({JsonSerializer.Serialize(messages, Json)})";
    /// <summary>Scrolls to a message found by the chat search and outlines it.</summary>
    public static string RevealScript(int id) => $"axiom.reveal({id})";
    /// <summary>The text selected in the page, as JSON.</summary>
    public const string SelectionScript = "String(getSelection())";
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
            ::-webkit-scrollbar { width: 10px; height: 8px; } ::-webkit-scrollbar, ::-webkit-scrollbar-track, ::-webkit-scrollbar-corner { background: {{theme.Background}}; } ::-webkit-scrollbar-thumb { background: {{theme.BorderStrong}}; border-radius: 5px; border: 2px solid {{theme.Background}}; }
            body { background: {{theme.Background}}; font-family: 'Geist', system-ui, sans-serif; cursor: default; }
            pre, code { font-family: 'Cascadia Code', ui-monospace, 'SF Mono', Menlo, 'DejaVu Sans Mono', 'Liberation Mono', monospace; }
            #list { max-width: 720px; margin: 0 auto; padding: 8px 32px 24px; }
            .message.user { display: flex; flex-direction: column; align-items: flex-end; margin: 14px 8px 0 80px; }
            .message.user .bubble { background: {{theme.Surface}}; border: 1px solid {{theme.Border}}; border-radius: 12px; padding: 10px 16px; }
            .message.assistant { margin: 4px 8px 0; padding: 6px 4px; }
            .message.system { text-align: center; color: {{theme.TextSecondary}}; padding: 6px 8px; }
            .message.context-summary { text-align: center; color: {{theme.TextSecondary}}; font-size: 11px; padding: 8px 6px; }
            .message.context-summary .bubble { background: transparent; border: none; max-width: 100%; margin: 0 auto; }
            .pictures { display: flex; flex-wrap: wrap; gap: 6px; margin-bottom: 6px; } .pictures img { max-width: 220px; max-height: 160px; border: 1px solid {{theme.Border}}; border-radius: 8px; }
            .plain { white-space: pre-wrap; cursor: text; } .rich { cursor: text; }
            .rich > :last-child { margin-bottom: 0; }
            .actions { display: flex; align-items: center; gap: 8px; min-height: 28px; margin-top: 4px; font-size: 10px; color: {{theme.TextMuted}}; }
            .message.user .actions { opacity: 0; } .message.user:hover .actions, .message.user:focus-within .actions { opacity: 1; }
            button { font-family: inherit; color: {{theme.TextSecondary}}; background: transparent; border: 0; border-radius: 7px; cursor: pointer; }
            button:hover { background: {{theme.SurfaceHover}}; color: {{theme.Text}}; } button:focus-visible { outline: 2px solid {{theme.Accent}}; }
            .actions button { width: 28px; height: 28px; padding: 6px; } .actions svg { display: block; width: 16px; height: 16px; fill: none; stroke: currentColor; stroke-width: 1.4; stroke-linecap: round; stroke-linejoin: round; }
            .actions button.on { color: {{theme.Accent}}; }
            .message.found .bubble, .message.found .rich { outline: 2px solid {{theme.Accent}}; outline-offset: 6px; border-radius: 8px; }
            #menu { position: fixed; z-index: 9; min-width: 250px; padding: 4px; background: {{theme.Surface}}; border: 1px solid {{theme.Border}}; border-radius: 8px; box-shadow: 0 6px 24px rgba(0,0,0,.35); }
            #menu button { display: flex; justify-content: space-between; gap: 24px; width: 100%; padding: 7px 10px; font-size: 13px; color: {{theme.Text}}; } #menu span { font-size: 11.5px; color: {{theme.TextMuted}}; }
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
          const mac = /Mac/.test(navigator.platform);
          const icons = {
            edit: 'M10.8,2.7 L13.3,5.2 L5.6,12.9 L2.6,13.4 L3.1,10.4 Z M9.2,4.3 L11.7,6.8',
            regenerate: 'M13.2,8 A5.2,5.2 0 1 1 11.7,4.3 M12.2,1.6 L12.2,4.6 L9.2,4.6',
            pin: 'M5.8,2.3 L10.2,2.3 M7,2.3 L7,6.4 L4.6,9 L11.4,9 L9,6.4 L9,2.3 M8,9 L8,13.8',
            branch: 'M3.6,3.4 A1.4,1.4 0 1 0 6.4,3.4 A1.4,1.4 0 1 0 3.6,3.4 Z M3.6,12.6 A1.4,1.4 0 1 0 6.4,12.6 A1.4,1.4 0 1 0 3.6,12.6 Z M9.6,4.6 A1.4,1.4 0 1 0 12.4,4.6 A1.4,1.4 0 1 0 9.6,4.6 Z M5,4.8 L5,11.2 M11,6 C11,9.2 5,8.4 5,11.2',
            copy: 'M5.6,5.6 L13.2,5.6 L13.2,13.4 L5.6,13.4 Z M2.8,10.4 L2.8,2.8 L10.4,2.8'
          };
          const action = (id, type, title) => {
            const button = make('button'); button.innerHTML = `<svg viewBox="0 0 16 16" aria-hidden="true"><path d="${icons[type]}"/></svg>`;
            button.title = title; button.setAttribute('aria-label', title); button.dataset.action = type; button.onclick = () => post({ type, id }); return button;
          };

          function finishRich(root) {
            for (const pre of root.querySelectorAll('pre')) {
              const code = pre.querySelector('code'), language = /language-([\w+#.-]+)/.exec(code?.className || '')?.[1] || 'code';
              const card = make('div', 'code'), head = make('header'), copy = make('button', '', 'Copy');
              copy.onclick = () => { post({ type: 'copyText', text: pre.textContent.replace(/\n$/, '') }); copy.textContent = 'Copied'; setTimeout(() => copy.textContent = 'Copy', 1500); };
              const toggle = make('button', '', 'Hide'), tools = make('div'); tools.append(toggle, copy);
              toggle.onclick = () => { pre.hidden = !pre.hidden; toggle.textContent = pre.hidden ? 'Show' : 'Hide'; };
              head.append(make('span', '', language), tools); pre.replaceWith(card); card.append(head, pre);
            }
            if (typeof renderMathInElement === 'function')
              renderMathInElement(root, { delimiters: [{ left: '$$', right: '$$', display: true }, { left: '\\[', right: '\\]', display: true }, { left: '$', right: '$', display: false }, { left: '\\(', right: '\\)', display: false }],
                ignoredTags: ['script', 'noscript', 'style', 'textarea', 'pre', 'code', 'option'], throwOnError: false, trust: false });
          }

          function draw(message) {
            let node = nodes.get(message.id);
            if (!node) { node = make('article'); nodes.set(message.id, node); list.append(node); }
            // A streaming reply only grows: replace its text alone, so a selection elsewhere survives.
            const plain = node.querySelector(':scope > .bubble > .plain');
            const key = JSON.stringify([message.html, message.status, message.thinking, message.working, message.label, message.pinned]);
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
            else {
              const text = make('div', 'plain', message.text), bubble = make('div', 'bubble');
              if (message.pictures?.length) {
                const row = make('div', 'pictures');
                for (const source of message.pictures) { const picture = make('img'); picture.src = source; picture.alt = 'Attached picture'; row.append(picture); }
                bubble.append(row);
              }
              bubble.append(text); node.append(bubble);
            }
            if (message.role !== 'system' && message.role !== 'context-summary' && !message.status) {
              const actions = make('div', 'actions'), user = message.role === 'user';
              if (message.label) actions.append(make('span', '', message.label));
              actions.append(user ? action(message.id, 'edit', 'Edit & Resend') : action(message.id, 'regenerate', 'Regenerate'));
              if (!user) { const pin = action(message.id, 'pin', message.pinned ? 'Pinned' : 'Pin'); pin.classList.toggle('on', message.pinned); actions.append(pin); }
              actions.append(action(message.id, 'branch', 'Branch from here'), action(message.id, 'copy', 'Copy')); node.append(actions);
            }
          }

          // A picture that finishes loading, or a message box that grows, must not leave the newest text out of sight.
          let following = true, height = innerHeight;
          addEventListener('scroll', () => { if (innerHeight === height) following = atBottom(); });
          new ResizeObserver(() => { height = innerHeight; if (following) toBottom(); }).observe(list);
          addEventListener('resize', () => { height = innerHeight; if (following) toBottom(); });

          window.axiom = {
            reset(messages) { nodes.clear(); opened.clear(); list.replaceChildren(); messages.forEach(draw); following = true; toBottom(); },
            update(messages) { const follow = atBottom(), added = messages.some(m => !nodes.has(m.id)); messages.forEach(draw); if (follow || added) { following = true; toBottom(); } },
            reveal(id) { following = false; for (const [key, node] of nodes) node.classList.toggle('found', key === id); nodes.get(id)?.scrollIntoView({ block: 'center' }); },
            remove(id) { nodes.get(id)?.remove(); nodes.delete(id); }
          };
          // Links never navigate this page: the app opens them in the default browser.
          document.addEventListener('click', event => { const link = event.target.closest?.('a'); if (link) { event.preventDefault(); post({ type: 'link', url: link.getAttribute('href') || '' }); } }, true);

          // The right-click menu on a message, in place of the web view's own.
          let menu = null;
          const closeMenu = () => { menu?.remove(); menu = null; };
          const openMenu = (id, x, y) => {
            closeMenu();
            const text = String(getSelection()).trim();
            menu = make('div'); menu.id = 'menu'; menu.setAttribute('role', 'menu');
            for (const [type, label, keys] of [['copy', 'Copy', 'C'], ['attach', 'Attach selection as context', '⇧L']]) {
              const item = make('button', '', label); item.setAttribute('role', 'menuitem');
              item.append(make('span', '', mac ? keys.replace(/(.)$/, '⌘$1') : 'Ctrl+' + keys.replace('⇧', 'Shift+')));
              item.onclick = () => { closeMenu(); post(text ? { type: type + 'Text', text } : { type, id }); }; menu.append(item);
            }
            document.body.append(menu);
            menu.style.left = Math.max(4, Math.min(x, innerWidth - menu.offsetWidth - 8)) + 'px'; menu.style.top = Math.max(4, Math.min(y, innerHeight - menu.offsetHeight - 8)) + 'px';
          };
          document.addEventListener('contextmenu', event => {
            event.preventDefault(); const article = event.target.closest?.('article');
            for (const [id, node] of nodes) if (node === article) return openMenu(id, event.clientX, event.clientY);
            closeMenu();
          });
          document.addEventListener('mousedown', event => { if (menu && !menu.contains(event.target)) closeMenu(); });
          addEventListener('scroll', closeMenu); addEventListener('blur', closeMenu);
          // The web view keeps the keys pressed inside it, so the app's own shortcuts are passed on.
          document.addEventListener('keydown', event => {
            if (event.key === 'Escape') closeMenu();
            if (!(mac ? event.metaKey : event.ctrlKey) || event.altKey) return;
            const key = event.key.toLowerCase(), text = String(getSelection()).trim();
            if (event.shiftKey && key === 'l') { event.preventDefault(); if (text) post({ type: 'attachText', text }); }
            else if (!event.shiftKey && 'nklb/'.includes(key)) { event.preventDefault(); post({ type: 'shortcut', key: key === '/' ? 'OemQuestion' : key.toUpperCase() }); }
          });
          post({ type: 'ready' });
        })();
        """;
}
