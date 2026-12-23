using System.Net;
using System.Text.RegularExpressions;
using Malx_AI;
using static Malx_AI.PythonSandboxCode;

namespace Axiom.Core.Local;

internal sealed record SandboxPreparation(
    bool IsEligible, string SystemPromptInjection, string CalculatorContext, string CalculatorSignal, string PythonPreamble, string ExplicitPythonCode);

/// <summary>
/// The Python sandbox half of a local turn. The local side of PrepareSandboxContext and
/// AppendPythonExecutionResultsToAssistantMessageAsync in MainWindow.ToolAgents.cs of the Windows app.
/// </summary>
internal static class LocalSandbox
{
    private const int EligibilityThreshold = 4;

    private static readonly string[] QuantityPhrases = ["how much", "how many", "total", "difference between", "percentage of"];

    private static readonly string[] DomainWords =
    [
        "velocity", "momentum", "interest", "probability", "frequency", "resistance", "acceleration",
        "distance", "area", "volume", "force", "energy", "power", "voltage", "current"
    ];

    private static readonly string[] DynamicInputIntentPhrases =
    [
        "user inputs", "user enters", "ask the user", "prompt for", "takes input", "asks for"
    ];

    private static readonly Regex ExpressionRegex = new(@"\d+(?:\.\d+)?\s*[\+\-\*/\^]\s*\d+(?:\.\d+)?", RegexOptions.Compiled);
    private static readonly Regex NumberWithUnitRegex = new(@"(?<label>[A-Za-z][A-Za-z0-9_-]*)?\s*(?<number>-?\d+(?:\.\d+)?)\s*(?<unit>kilometers|km|meters|miles|kilograms|kg|pounds|grams|liters|gallons|seconds|minutes|hours|degrees|percent|dollars|euros|watts|volts|amps|newtons|joules)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DigitLetterMultiplicationRegex = new(@"(?<digit>\d)(?<letter>[A-Za-z])", RegexOptions.Compiled);
    private static readonly Regex CaretExponentRegex = new(@"(?<left>[A-Za-z0-9_\)\.]+)\s*\^\s*(?<right>[A-Za-z0-9_\(\.]+)", RegexOptions.Compiled);
    private static readonly Regex SqrtRegex = new(@"\bsqrt\s*(?=\(|[A-Za-z0-9])", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PiRegex = new(@"\bpi\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static SandboxPreparation Prepare(string userMessage)
    {
        bool eligible = Score(userMessage) >= EligibilityThreshold;
        if (!eligible)
            return new SandboxPreparation(false, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);

        bool userInput = !string.IsNullOrWhiteSpace(userMessage)
            && DynamicInputIntentPhrases.Any(userMessage.ToLowerInvariant().Contains);
        if (!CalculatorToolAgent.TryBuildContext(userMessage, out string calculator, out string signal))
            (calculator, signal) = (string.Empty, string.Empty);
        List<(string Name, string Display, string Assignment)> seeds = ExtractSeeds(userMessage, userInput);
        string injection = BuildInjection(seeds.Select(seed => $"{seed.Name}={seed.Display}").ToList(), userInput);
        string note = BuildNormalizedExpressionNote(userMessage);
        if (note.Length > 0)
            injection += "\n" + note;
        return new SandboxPreparation(true, injection, calculator, signal,
            string.Join("\n", seeds.Select(seed => seed.Assignment)), ExtractExplicitPythonCode(userMessage));
    }

    private static int Score(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return 0;

        int score = ExpressionRegex.Matches(message).Count * 3;
        string lower = message.ToLowerInvariant();
        foreach (string unit in SandboxUnitWords)
            score += Regex.Matches(lower, $@"\b{Regex.Escape(unit)}\b").Count * 2;
        foreach (string phrase in QuantityPhrases)
            score += Regex.Matches(lower, Regex.Escape(phrase)).Count * 2;
        foreach (string word in DomainWords)
            score += Regex.Matches(lower, $@"\b{Regex.Escape(word)}\b").Count;
        if (message.Contains("```", StringComparison.Ordinal))
            score += 4;
        return score;
    }

    private static List<(string Name, string Display, string Assignment)> ExtractSeeds(string message, bool skipDynamicInputs)
    {
        var seeds = new List<(string, string, string)>();
        var nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in NumberWithUnitRegex.Matches(message))
        {
            string number = match.Groups["number"].Value;
            if (string.IsNullOrWhiteSpace(number))
                continue;

            string unit = match.Groups["unit"].Value.Trim();
            string label = match.Groups["label"].Value.Trim();
            if (skipDynamicInputs && string.IsNullOrWhiteSpace(unit) && IsLikelyDynamicInputLabel(label))
                continue;

            string name = BuildVariableName(label, unit, seeds.Count + 1);
            if (nameCounts.TryGetValue(name, out int count))
            {
                count++;
                nameCounts[name] = count;
                name = $"{name}_{count}";
            }
            else
            {
                nameCounts[name] = 1;
            }

            if (!double.TryParse(number, out _))
                continue;
            bool percent = unit.Equals("percent", StringComparison.OrdinalIgnoreCase);
            seeds.Add((name,
                percent ? $"{number}%" : string.IsNullOrWhiteSpace(unit) ? number : $"{number} {unit}",
                percent ? $"{name} = {number} / 100.0" : $"{name} = {number}"));
        }
        return seeds;
    }

    private static bool IsLikelyDynamicInputLabel(string label)
    {
        if (string.IsNullOrWhiteSpace(label))
            return true;

        string lower = label.ToLowerInvariant();
        string[] dynamicHints = ["user", "input", "enter", "prompt", "value", "number", "amount", "quantity", "count", "hours", "time", "duration", "cost", "price", "rate", "sold"];
        return dynamicHints.Any(lower.Contains);
    }

    private static string BuildVariableName(string label, string unit, int fallbackIndex)
    {
        string candidate = string.IsNullOrWhiteSpace(label) ? unit : label;
        candidate = Regex.Replace(candidate.ToLowerInvariant(), @"[^a-z0-9]+", "_").Trim('_');
        if (string.IsNullOrWhiteSpace(candidate))
            candidate = $"value_{fallbackIndex}";
        if (char.IsDigit(candidate[0]))
            candidate = "value_" + candidate;

        return candidate switch
        {
            "invest" => "invest_amount",
            "at" when unit.Equals("percent", StringComparison.OrdinalIgnoreCase) => "rate",
            _ => candidate
        };
    }

    private static string BuildInjection(IReadOnlyList<string> declared, bool userInputIntentDetected)
    {
        var lines = new List<string>
        {
            "[PYTHON SANDBOX] A Python 3 execution environment is available and will run automatically.",
            "Do not perform arithmetic or calculations in prose.",
            "Write one clean executable Python script that computes the answer.",
            "Print each intermediate result with a descriptive label before computing the next step.",
            "For each calculation step, print the step name, the formula used, and the result on separate lines in this format: Step: [name], Formula: [expression], Result: [value]",
            "The verified output of that script will be shown as the final result.",
            "Do not use input() in your code. All variable values will be pre-declared in the environment and are already available by name."
        };
        if (userInputIntentDetected)
            lines.Add("The sandbox will substitute placeholder values for user input variables to verify the code runs correctly, and the actual program will accept real input when the user runs it outside the sandbox.");
        if (declared.Count > 0)
            lines.Add("Declared variables: " + string.Join(", ", declared));
        return string.Join("\n", lines);
    }

    private static string BuildNormalizedExpressionNote(string message)
    {
        string normalized = Regex.Replace(message, @"\bone\s+half\b", "0.5", RegexOptions.IgnoreCase);
        normalized = Regex.Replace(normalized, @"\bone\s+over\s+two\b", "1/2", RegexOptions.IgnoreCase);
        normalized = DigitLetterMultiplicationRegex.Replace(normalized, "${digit}*${letter}");
        normalized = CaretExponentRegex.Replace(normalized, "${left}**${right}");
        normalized = SqrtRegex.Replace(normalized, "math.sqrt");
        normalized = PiRegex.Replace(normalized, "math.pi").Trim();
        return normalized.Length == 0 || normalized == message.Trim() ? string.Empty : "Normalized math expression: " + normalized;
    }

    /// <summary>The script as the sandbox gets it, with the values taken from the question in front.</summary>
    public static string WithPreamble(string preamble, string code) =>
        string.IsNullOrWhiteSpace(preamble) ? code : preamble.TrimEnd() + "\n\n" + code;

    /// <summary>
    /// Runs every code block of a reply, which repairs one that fails. <paramref name="execute"/> runs one block, with its
    /// one repair. The result goes under the block when the question was a calculation, not when it asked for a program.
    /// </summary>
    public static async Task<string> AppendResultsAsync(string answer, bool showResults, Func<string, Task<PythonCodeExecutionOutcome>> execute)
    {
        if (string.IsNullOrWhiteSpace(answer))
            return answer;

        MatchCollection matches = SandboxPythonCodeBlockRegex.Matches(answer);
        string updated = answer;
        for (int i = matches.Count - 1; i >= 0; i--)
        {
            Match match = matches[i];
            string code = match.Groups["code"].Value.Trim();
            if (string.IsNullOrWhiteSpace(code) || IsOtherLanguage(match.Value))
                continue;

            PythonCodeExecutionOutcome outcome = await execute(code);
            string codeBlock = match.Value;
            if (outcome.WasCorrected && !string.IsNullOrWhiteSpace(outcome.Code))
            {
                codeBlock = "```python\n" + outcome.Code.Trim() + "\n```";
                updated = updated.Remove(match.Index, match.Length).Insert(match.Index, codeBlock);
            }

            if (!showResults)
                continue;
            string result = outcome.ExecutionResult;
            string insertion = result.StartsWith("[[PYTHON TIMEOUT]]", StringComparison.OrdinalIgnoreCase)
                ? "<div class=\"sandbox-timeout-block\"><div class=\"sandbox-timeout-label\">Sandbox Timeout</div><div class=\"sandbox-timeout-note\">The script took too long to execute.</div></div>"
                : result.StartsWith("[[PYTHON ERROR]]", StringComparison.OrdinalIgnoreCase)
                    ? RenderError(result)
                    : RenderResult(result);
            if (!string.IsNullOrWhiteSpace(insertion))
                updated = updated.Insert(match.Index + codeBlock.Length, "\n" + insertion.TrimStart('\n'));
        }
        return updated;
    }

    /// <summary>
    /// True for a block fenced as something else than Python. The Windows app runs those too: they fail, and the model's
    /// "repair" can then take the place of a page or a config file.
    /// </summary>
    private static bool IsOtherLanguage(string block)
    {
        string language = block[3..].Split('\n', 2)[0].Trim();
        return language.Length > 0 && !Regex.IsMatch(language, @"^(python[0-9.]*|py)\b", RegexOptions.IgnoreCase) && Regex.IsMatch(language, @"^[\w+#.-]+$");
    }

    private static string RenderResult(string block)
    {
        if (string.IsNullOrWhiteSpace(block))
            return string.Empty;

        Match match = Regex.Match(block, @"\[\[PYTHON RESULT\]\]\s*(?<body>[\s\S]*?)\s*\[\[END PYTHON RESULT\]\]", RegexOptions.IgnoreCase);
        if (!match.Success)
            return block.Trim();

        string body = string.Join("\n", match.Groups["body"].Value
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim()));
        return $"\nComputed Result\n{body}";
    }

    private static string RenderError(string block)
    {
        string error = Regex.Replace(block, @"\[\[END PYTHON ERROR\]\]|\[\[PYTHON ERROR\]\]", string.Empty, RegexOptions.IgnoreCase).Trim();
        if (error.Length == 0)
            return string.Empty;
        string firstLine = error.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? error;
        return $"\nNote: Python execution error: {firstLine}";
    }
}
