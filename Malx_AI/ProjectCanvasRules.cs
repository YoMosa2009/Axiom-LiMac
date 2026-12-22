using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Malx_AI.Mcp;

namespace Malx_AI
{
    /// <summary>
    /// The Project Canvas rules of Normal Chat that need no window, shared by the Windows app and the Linux and macOS
    /// app: when a message asks for the canvas, what the model is told, which artifact a reply holds, and when a repair
    /// is taken. Pure.
    /// </summary>
    internal static class ProjectCanvasRules
    {
        public const string MentionHandle = "ProjectCanvas";
        private const string MentionId = "axiom-project-canvas";
        public const int FollowUpSourceCharacterLimit = 80_000;

        public static McpConnectorInfo MentionOption() => new()
        {
            Id = MentionId,
            Handle = MentionHandle,
            DisplayName = "Project Canvas",
            Description = "Render the completed response as an artifact in Normal Chat.",
            Kind = McpConnectorKind.GitHub,
            LogoGlyph = "\u25C7",
            IsConnected = true,
            AccountLabel = "Artifact rendering \u00B7 all models"
        };

        public static bool MentionMatches(string? query)
        {
            string normalized = (query ?? string.Empty).Trim();
            return normalized.Length == 0
                || MentionHandle.Contains(normalized, StringComparison.OrdinalIgnoreCase)
                || "Project Canvas".Contains(normalized, StringComparison.OrdinalIgnoreCase)
                || "artifact".Contains(normalized, StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsRequested(string? userMessage)
        {
            if (string.IsNullOrWhiteSpace(userMessage))
                return false;

            return McpMentionHelper.GetCompleteMentionHandles(
                    userMessage,
                    new[] { MentionHandle })
                .Count > 0
                // "create a SVG bar graph", "make a PDF report": the user should not have to know
                // the @ProjectCanvas handle (owner logs, 2026-12-08: two such turns never rendered).
                || NormalChatToolHarness.LooksLikeCanvasRequest(userMessage);
        }

        /// <summary>On a follow-up, the current artifact's source, so the model edits the real thing.</summary>
        public static void AppendCurrentArtifact(StringBuilder block, string? source)
        {
            if (source == null)
                return;
            if (source.Length > FollowUpSourceCharacterLimit)
                source = source[..FollowUpSourceCharacterLimit] + "\n<!-- [Axiom] source truncated -->";
            block.AppendLine("[CURRENT PROJECT CANVAS ARTIFACT]");
            block.AppendLine("This is the artifact currently open in Project Canvas, which you made earlier. The user's message refers to it. "
                + "Fix or change it as asked, check the script for errors (for example a variable declared twice), and return the COMPLETE updated artifact, not a diff.");
            block.AppendLine(source);
            block.AppendLine("[/CURRENT PROJECT CANVAS ARTIFACT]");
        }

        /// <summary>What a turn that renders in the canvas tells the model, or nothing.</summary>
        public static string BuildInstruction(SkillCanvasDirective? directive, bool genericCanvasTurn, string canvasContext,
            LocalModelCapabilityProfile? capability = null)
        {
            if (directive != null)
            {
                // A Skill's own contract is more specific than the generic canvas prompt, and the
                // two stacked would contradict each other for small models.
                string skillInstruction = directive.BuildSystemInstruction(
                    "Normal Chat",
                    LocalModelCapabilityProfile.ResolveCanvasTier(capability));
                return string.IsNullOrEmpty(canvasContext) ? skillInstruction : skillInstruction + "\n" + canvasContext;
            }

            if (!genericCanvasTurn)
                return string.Empty;

            return """
[PROJECT CANVAS MODE]
This turn asks for a visual or document deliverable that Axiom shows in Project Canvas. Produce a concrete renderable artifact, not only an explanation. Return the complete artifact source in the final answer so Axiom can route it to Project Canvas. Prefer one self-contained HTML document with inline CSS and JavaScript for interactive, animated, calculated, or stateful work; standalone SVG is suitable for static vector work; Markdown is suitable for a formatted document. Do not use external URLs, CDNs, fonts, scripts, stylesheets, images, or libraries because the canvas is offline. Make the artifact responsive to its container and avoid fixed viewport or page widths. Before the artifact, write one or two short, natural sentences to the user saying what you made; Axiom shows them in the chat while the artifact opens in Project Canvas, so do not describe it at length or repeat it. Calculator, Python, and Java sandbox tools are optional accuracy aids: use them only when they materially help with math, data, validation, or code execution. Do not claim a tool was used unless its result is present. Skip extended step-by-step deliberation before answering: do not silently draft or rewrite the artifact in a hidden reasoning pass first. Go straight to writing the complete artifact as your visible answer.
""" + "\n" + ArtifactLibraries.PromptNote + """

[/PROJECT CANVAS MODE]
""" + (string.IsNullOrEmpty(canvasContext) ? string.Empty : "\n" + canvasContext);
        }

        /// <summary>The artifact in a reply: a named file, a page, or one composed from a Skill's small-model format.</summary>
        public static ArtifactRenderInfo DetectArtifact(string responseText, SkillCanvasDirective? directive, out bool composedFromOutline)
        {
            composedFromOutline = false;
            ArtifactRenderInfo artifact = ArtifactRenderService.DetectForNormalChat(responseText);
            if (CanvasFileArtifact.TryParse(responseText, null, out CanvasFile? namedFile) && namedFile != null)
            {
                artifact = CanvasFileArtifact.ToArtifact(namedFile);
            }
            else if (directive != null && (!artifact.SupportsPreview || artifact.Kind == ArtifactKind.Document)
                && SkillArtifactComposer.TryCompose(directive.SmallModelFormat, responseText, out string composedHtml))
            {
                artifact = ArtifactRenderService.DetectForNormalChat(composedHtml);
                composedFromOutline = true;
            }
            return artifact;
        }

        public static bool IsCheckableArtifact(ArtifactRenderInfo artifact) =>
            artifact.Kind is ArtifactKind.Html or ArtifactKind.Svg or ArtifactKind.InteractiveJavaScript;

        /// <summary>The fixed source in a repair reply, or null when it holds no artifact of the same kind.</summary>
        public static string? RepairedSource(string? reply, bool isSvg)
        {
            ArtifactRenderInfo fixedArtifact = ArtifactRenderService.DetectForNormalChat(reply ?? string.Empty);
            bool sameKind = isSvg
                ? fixedArtifact.Kind == ArtifactKind.Svg
                : fixedArtifact.Kind is ArtifactKind.Html or ArtifactKind.InteractiveJavaScript;
            return sameKind ? fixedArtifact.RawSource : null;
        }

        /// <summary>Whether a repair of a page that failed when it ran replaces it: not a fragment, no new source problems.</summary>
        public static bool IsUsableRuntimeRepair(string original, string? repaired, IReadOnlyList<string> sourceProblems, bool isSvg) =>
            !string.IsNullOrWhiteSpace(repaired)
            && repaired.Length >= original.Length * 0.5
            && ArtifactPreflight.Check(repaired, isSvg).Count <= sourceProblems.Count;

        /// <summary>The reply with its artifact swapped for the repaired one, lead-in kept.</summary>
        public static string ReplaceArtifactSource(string responseText, ArtifactRenderInfo original, string repairedSource)
        {
            if (!string.IsNullOrEmpty(original.RawSource) && responseText.Contains(original.RawSource, StringComparison.Ordinal))
                return responseText.Replace(original.RawSource, repairedSource, StringComparison.Ordinal);

            string lead = ArtifactRenderService.ExtractCanvasConversationalText(responseText, original.Kind).Trim();
            string fence = original.Kind == ArtifactKind.Svg ? "svg" : "html";
            return (lead.Length > 0 ? lead + "\n\n" : string.Empty) + "```" + fence + "\n" + repairedSource + "\n```";
        }
    }
}
