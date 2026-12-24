using System.Security.Cryptography;
using System.Text.Json;
using Axiom.Core.Workplace;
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
    public sealed record View(int Id, string Role, string? Html, string? Text, string Label, string? Status, string? Thinking, string ThinkingLabel, bool Working, bool Pinned = false, IReadOnlyList<string>? Pictures = null, WorkplaceCard? Card = null);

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
            .message.card.agent { margin: 10px 8px 0; padding: 2px 4px; } .message.card .header { font-size: 11px; font-weight: 600; color: {{theme.TextMuted}}; margin-bottom: 4px; }
            .message.card.notice, .message.card.warning, .message.card.error, .message.card.system { text-align: left; font-size: 12.5px; margin: 10px 8px 0; padding: 9px 14px; border: 1px solid {{theme.Border}}; border-radius: 10px; color: {{theme.TextSecondary}}; }
            .message.card.error { border-color: {{theme.Danger}}; } .message.card.agent .actions { opacity: 0; } .message.card.agent:hover .actions, .message.card.agent:focus-within .actions { opacity: 1; }
            .divider { display: flex; align-items: center; gap: 12px; margin: 16px 8px; font-size: 11.5px; color: {{theme.TextMuted}}; } .divider::before, .divider::after { content: ''; flex: 1; border-top: 1px solid {{theme.Border}}; } .divider .status { margin: 0; font-size: 11.5px; }
            details.steps { margin: 2px 0 8px; font-size: 12.5px; color: {{theme.TextSecondary}}; } details.steps summary { cursor: pointer; color: {{theme.TextMuted}}; padding: 3px 0; }
            .step { display: flex; align-items: flex-start; gap: 9px; padding: 3px 0 3px 4px; overflow-wrap: anywhere; } .step > svg { flex: none; width: 14px; height: 14px; margin-top: 2px; fill: none; stroke: {{theme.TextMuted}}; stroke-width: 1.2; stroke-linecap: round; stroke-linejoin: round; }
            .step details { flex: 1; } .step details div { white-space: pre-wrap; margin: 4px 0; padding-left: 10px; border-left: 2px solid {{theme.Border}}; cursor: text; } .step button { padding: 0 4px; font-size: 12.5px; text-align: left; }
            .added { color: {{theme.Success}}; margin-left: 7px; } .removed { color: {{theme.Danger}}; margin-left: 5px; } .reason { color: {{theme.Danger}}; }
            .plan { margin: 4px 0 10px; padding: 9px 13px; border: 1px solid {{theme.Border}}; border-radius: 10px; font-size: 12.5px; } .plan .title { font-size: 11px; font-weight: 600; color: {{theme.TextMuted}}; margin-bottom: 5px; }
            .plan .item { display: flex; gap: 8px; padding: 2px 0; color: {{theme.TextSecondary}}; } .plan .done { color: {{theme.TextMuted}}; } .plan .now { font-weight: 600; color: {{theme.Text}}; } .plan .item span { width: 12px; flex: none; text-align: center; }
            .viewed { margin: 6px 0; font-size: 11.5px; color: {{theme.TextMuted}}; } .viewed div { display: flex; flex-wrap: wrap; gap: 6px; margin-top: 4px; } .viewed button { padding: 0; } .viewed img { display: block; max-width: 160px; max-height: 110px; border: 1px solid {{theme.Border}}; border-radius: 7px; }
            .changes { margin: 8px 0 4px; border: 1px solid {{theme.Border}}; border-radius: 10px; background: {{theme.Surface}}; font-size: 12.5px; } .changes .top { display: flex; align-items: center; gap: 4px; padding: 7px 8px 7px 13px; } .changes .top b { font-weight: 600; } .changes .top button { padding: 4px 9px; font-size: 11.5px; }
            .changes .space { flex: 1; } .changes .file { display: flex; gap: 4px; padding: 5px 13px; border-top: 1px solid {{theme.Border}}; } .changes .file .name { flex: 1; text-align: left; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; } .changes .muted { color: {{theme.TextMuted}}; } .changes .more { width: 100%; padding: 6px; border-top: 1px solid {{theme.Border}}; border-radius: 0 0 10px 10px; font-size: 11.5px; }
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
          const list = document.getElementById('list'), nodes = new Map(), opened = new Set(), folds = new Map();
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
            rewind: 'M2.8,8 A5.2,5.2 0 1 0 4.3,4.3 M3.8,1.6 L3.8,4.6 L6.8,4.6',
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

          // ── Workplace cards ──
          // Whether a list is open is the reader's choice, so it survives every redraw of the card.
          const fold = (key, open, name, summary, spoken) => {
            const box = make('details', name), head = make('summary', '', summary); if (spoken) head.setAttribute('aria-label', spoken); box.open = folds.has(key) ? folds.get(key) : open;
            head.onclick = () => folds.set(key, !box.open); box.append(head); return box;
          };
          const icon = path => {
            const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg'), line = document.createElementNS('http://www.w3.org/2000/svg', 'path');
            svg.setAttribute('viewBox', '0 0 16 16'); svg.setAttribute('aria-hidden', 'true'); line.setAttribute('d', path); svg.append(line); return svg;
          };
          function drawSteps(id, steps) {
            const box = fold(steps.key, steps.open, 'steps', steps.summary, 'Steps the model took: ' + steps.summary);
            for (const row of steps.rows) {
              const line = make('div', 'step'); line.append(icon(row.icon));
              if (row.detail) { const detail = fold(steps.key + '/' + row.detail.slice(0, 200), false, '', row.text, 'Thinking process; open to read it'); detail.append(make('div', '', row.detail)); line.append(detail); }
              else {
                const text = make('div');
                if (row.picture) { const open = make('button', '', row.text); open.title = 'Open the picture'; open.onclick = () => post({ type: 'picture', id, source: row.picture }); text.append(open); }
                else text.append(row.text);
                if (row.added) text.append(make('span', 'added', row.added), make('span', 'removed', row.removed));
                if (row.reason) text.append(make('span', 'reason', ' — ' + row.reason));
                line.append(text);
              }
              box.append(line);
            }
            return box;
          }
          function drawPlan(plan) {
            const box = make('div', 'plan'); box.append(make('div', 'title', plan.title));
            for (const item of plan.items) { const line = make('div', 'item' + (item.mark === '✓' ? ' done' : item.mark === '▸' ? ' now' : '')); line.append(make('span', '', item.mark), make('div', '', item.text)); box.append(line); }
            return box;
          }
          function drawChanges(id, changes) {
            const box = make('div', 'changes'), top = make('div', 'top'); top.title = changes.scope;
            top.append(make('b', '', changes.title), make('span', changes.added.startsWith('+') ? 'added' : 'muted', changes.added), make('span', 'removed', changes.removed), make('span', 'space'));
            if (changes.canUndo) { const undo = make('button', '', 'Undo ↶'); undo.title = 'Undo these changes'; undo.onclick = () => post({ type: 'undo', id }); top.append(undo); }
            const review = make('button', '', 'View changes'); review.onclick = () => post({ type: 'review', id }); top.append(review); box.append(top);
            const rows = changes.files.map((file, index) => {
              const line = make('div', 'file'), name = make('button', 'name', file.path); name.onclick = () => post({ type: 'file', id, index }); name.title = file.kind + ' · ' + file.path;
              line.append(name); if (file.added) line.append(make('span', 'added', file.added), make('span', 'removed', file.removed)); else line.append(make('span', 'muted', file.description));
              box.append(line); return line;
            });
            if (rows.length > 3) {
              const more = make('button', 'more'), key = 'files-' + id, show = () => {
                const all = folds.get(key) === true; rows.forEach((row, i) => row.style.display = all || i < 3 ? '' : 'none');
                more.textContent = all ? 'Show fewer files  ⌃' : `Show ${rows.length - 3} more file${rows.length === 4 ? '' : 's'}  ⌄`;
              };
              more.onclick = () => { folds.set(key, folds.get(key) !== true); show(); }; show(); box.append(more);
            }
            return box;
          }
          function drawViewed(id, viewed) {
            const box = make('div', 'viewed', viewed.length === 1 ? 'Viewed an image' : `Viewed ${viewed.length} images`), row = make('div');
            viewed.forEach((source, index) => { const open = make('button'), picture = make('img'); picture.src = source; picture.alt = 'Screenshot'; open.title = 'Open the picture'; open.onclick = () => post({ type: 'viewed', id, index }); open.append(picture); row.append(open); });
            box.append(row); return box;
          }
          function drawCardActions(message) {
            const actions = make('div', 'actions'), user = message.role === 'user';
            if (message.label) actions.append(make('span', '', message.label));
            actions.append(make('span', '', message.card.time));
            if (user) {
              const rewind = action(message.id, 'rewind', 'Rewind to before this message'), rect = () => rewind.getBoundingClientRect();
              rewind.onclick = event => { event.stopPropagation(); openMenu([['Restore files and conversation', 'FilesAndConversation'], ['Restore conversation only', 'ConversationOnly'], ['Restore files only', 'FilesOnly']]
                .map(([label, scope]) => [label, '', () => post({ type: 'rewind', id: message.id, scope })]), rect().left, rect().bottom + 4); };
              actions.append(rewind);
            }
            actions.append(action(message.id, 'copy', 'Copy')); return actions;
          }
          // A running card changes twice a second. Only the parts that differ are drawn again, so a selection or an open list elsewhere in it stays.
          function drawCard(message) {
            let node = nodes.get(message.id);
            if (!node) { node = make('article'); nodes.set(message.id, node); list.append(node); }
            const card = message.card, want = [], add = (name, value, build) => want.push({ key: name + JSON.stringify(value), build });
            node.className = 'message card ' + message.role;
            if (message.role === 'compaction') add('divider', [message.text, card.compacting], () => { const line = make('div', 'divider'); line.append(make('span', card.compacting ? 'status' : '', message.text)); return line; });
            if (card.header) add('header', card.header, () => make('div', 'header', card.header));
            if (message.thinking) add('thinking', [message.thinking, message.thinkingLabel], () => { const box = fold('thinking-' + message.id, false, 'thinking', message.thinkingLabel); box.append(make('div', '', message.thinking)); return box; });
            if (message.status) add('status', message.status, () => make('div', 'status', message.status));
            if (message.role === 'user') add('user', [message.text, message.pictures], () => {
              const bubble = make('div', 'bubble');
              if (message.pictures?.length) { const row = make('div', 'pictures'); for (const source of message.pictures) { const picture = make('img'); picture.src = source; picture.alt = 'Attached picture'; row.append(picture); } bubble.append(row); }
              bubble.append(make('div', 'plain', message.text)); return bubble;
            });
            for (const part of card.parts) {
              if (part.steps) add('steps', part.steps, () => drawSteps(message.id, part.steps));
              else if (part.plan) add('plan', part.plan, () => drawPlan(part.plan));
              else add('html', part.html, () => { const rich = make('div', 'rich'); rich.innerHTML = part.html; finishRich(rich); return rich; });
            }
            if (card.viewed.length) add('viewed', card.viewed, () => drawViewed(message.id, card.viewed));
            if (card.changes) add('changes', card.changes, () => drawChanges(message.id, card.changes));
            if ((message.role === 'user' || message.role === 'agent') && !message.status) add('actions', message.label, () => drawCardActions(message));
            const have = node.parts || [];
            want.forEach((part, i) => {
              if (have[i]?.key === part.key) { part.node = have[i].node; return; }
              part.node = part.build(); if (have[i]) have[i].node.replaceWith(part.node); else node.append(part.node);
            });
            have.slice(want.length).forEach(part => part.node.remove());
            node.parts = want;
          }

          function draw(message) {
            if (message.card) return drawCard(message);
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
          const openMenu = (items, x, y) => {
            closeMenu();
            menu = make('div'); menu.id = 'menu'; menu.setAttribute('role', 'menu');
            for (const [label, keys, run] of items) {
              const item = make('button', '', label); item.setAttribute('role', 'menuitem');
              if (keys) item.append(make('span', '', mac ? keys.replace(/(.)$/, '⌘$1') : 'Ctrl+' + keys.replace('⇧', 'Shift+')));
              item.onclick = () => { closeMenu(); run(); }; menu.append(item);
            }
            document.body.append(menu);
            menu.style.left = Math.max(4, Math.min(x, innerWidth - menu.offsetWidth - 8)) + 'px'; menu.style.top = Math.max(4, Math.min(y, innerHeight - menu.offsetHeight - 8)) + 'px';
          };
          document.addEventListener('contextmenu', event => {
            event.preventDefault(); const article = event.target.closest?.('article');
            const text = String(getSelection()).trim(), entry = (type, label, keys, id) => [label, keys, () => post(text ? { type: type + 'Text', text } : { type, id })];
            for (const [id, node] of nodes) if (node === article)
              return openMenu([entry('copy', 'Copy', 'C', id), entry('attach', 'Attach selection as context', '⇧L', id)], event.clientX, event.clientY);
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
