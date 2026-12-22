using System;
using System.Collections.Generic;
using System.Linq;

namespace Malx_AI
{
    internal sealed record CustomSkillDraft(
        string Name,
        string Description,
        string Instructions,
        string ActivationTerms,
        string DeliverableFormat);

    /// <summary>The wording and order of the Skills and Plugins flyouts, shared by every screen that shows them.</summary>
    internal static class CapabilityPanelText
    {
        public const string CustomSkillIntro =
            "Instruction-based Skills are stored locally and become available to every model and mode. Custom executable scripts are intentionally not accepted here.";
        public const string CustomSkillIncomplete = "Enter a name and instructions for the Skill.";

        public static readonly IReadOnlyList<(string Label, string Format)> Deliveries =
        [
            ("A written answer in chat", SkillDeliverableFormats.None),
            ("A rendered page in Project Canvas (HTML)", SkillDeliverableFormats.Html),
            ("A vector graphic in Project Canvas (SVG)", SkillDeliverableFormats.Svg),
            ("A formatted document in Project Canvas (Markdown)", SkillDeliverableFormats.Markdown),
        ];

        public static IEnumerable<AxiomSkillDefinition> Order(IEnumerable<AxiomSkillDefinition> skills) => skills
            .OrderByDescending(item => item.IsAttached)
            .ThenByDescending(item => item.IsBuiltIn)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase);

        public static IEnumerable<AxiomPluginDefinition> Order(IEnumerable<AxiomPluginDefinition> plugins) => plugins
            .OrderByDescending(item => item.IsAttached)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase);

        public static string SkillKind(AxiomSkillDefinition skill) =>
            skill.IsBuiltIn ? "Built in · activates when relevant" : "Custom · instruction-based";

        /// <summary>The one line that tells the user where a Skill's output actually lands.</summary>
        public static string DescribeDelivery(AxiomSkillDefinition skill)
        {
            if (!skill.RendersToCanvas)
                return "Answers in chat";

            string shape = skill.SmallModelFormat switch
            {
                SkillSmallModelFormats.Outline => "slide deck",
                SkillSmallModelFormats.Chart => "charted report",
                _ => "document"
            };
            return $"Renders a {shape} in Project Canvas";
        }

        public static string PluginMetadata(AxiomPluginDefinition plugin)
        {
            string availability = string.Equals(plugin.Id, AxiomCapabilityRegistry.ConnectedAppsPluginId, StringComparison.OrdinalIgnoreCase)
                ? "Cloud/Hybrid · configured connectors only"
                : "Axiom native · no separate install";
            return plugin.CapabilityLabel + " · " + availability;
        }

        public static string Tooltip(params string[] lines) => string.Join("\n", lines.Where(line => !string.IsNullOrWhiteSpace(line)));

        public static string Summary(int attached, string none) => attached == 0 ? none : $"{attached} attached globally";

        public static string Created(AxiomSkillDefinition created) => created.RendersToCanvas
            ? $"Created and attached custom Skill: {created.Name}. It renders in Project Canvas."
            : $"Created and attached custom Skill: {created.Name}.";
    }
}
