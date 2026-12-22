using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Malx_AI
{
    /// <summary>The parts of running model-written Python that do not depend on how it is run.</summary>
    internal static class PythonSandboxCode
    {
        internal const string Prelude = """
import math
import json
import re
import statistics
import decimal
import fractions
import datetime
import itertools
import collections
import pathlib
import csv
import random

def axiom_print_json(value):
    print(json.dumps(value, indent=2, ensure_ascii=False, default=str))

def axiom_preview_csv(path, limit=5):
    rows = []
    with open(path, newline='', encoding='utf-8') as f:
        reader = csv.reader(f)
        for idx, row in enumerate(reader):
            rows.append(row)
            if idx + 1 >= limit:
                break
    return rows

def axiom_read_text(path):
    return pathlib.Path(path).read_text(encoding='utf-8')

def axiom_write_text(path, content):
    pathlib.Path(path).write_text(str(content), encoding='utf-8')
    return path

def axiom_now_iso():
    return datetime.datetime.utcnow().isoformat() + 'Z'
""";

        internal static readonly Regex SandboxPythonCodeBlockRegex = new(@"```(?:python)?\s*(?<code>[\s\S]*?)```", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        internal static readonly Regex PythonResultLineRegex = new(@"^(?<label>[^:=]+?)\s*[:=]\s*(?<value>-?\d+(?:\.\d+)?(?:[eE][\+\-]?\d+)?(?:\s*[%A-Za-z/]+)?)$", RegexOptions.Compiled);

        internal static readonly Regex PythonNameErrorRegex = new(@"NameError:\s*name\s+'(?<name>[A-Za-z_][A-Za-z0-9_]*)'\s+is\s+not\s+defined", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        internal static readonly Regex NumericOnlyLineRegex = new(@"^(?<value>-?\d+(?:\.\d+)?(?:[eE][\+\-]?\d+)?)$", RegexOptions.Compiled);

        internal static readonly Regex NumericWithOptionalLabelRegex = new(@"^(?:(?<label>[^:=]+?)\s*[:=]\s*)?(?<value>-?\d+(?:\.\d+)?(?:[eE][\+\-]?\d+)?)(?<suffix>\s*[%A-Za-z/]+)?$", RegexOptions.Compiled);

        internal static readonly string[] SandboxUnitWords =
        [
            "kilometers", "km", "meters", "miles", "kilograms", "kg", "pounds", "grams", "liters", "gallons",
            "seconds", "minutes", "hours", "degrees", "percent", "dollars", "euros", "watts", "volts", "amps",
            "newtons", "joules"
        ];

        internal static string ExtractExplicitPythonCode(string message)
        {
            var match = SandboxPythonCodeBlockRegex.Match(message ?? string.Empty);
            return match.Success ? match.Groups["code"].Value.Trim() : string.Empty;
        }

        internal static string AppendUnitToNumericOutput(string output, string originalUserMessage)
        {
            output = ArtifactRenderService.RemoveChartOutputLines(output);
            if (string.IsNullOrWhiteSpace(output) || string.IsNullOrWhiteSpace(originalUserMessage))
                return output;

            string unit = ExtractRelevantUnit(originalUserMessage);
            if (string.IsNullOrWhiteSpace(unit))
                return output;

            string canonicalUnit = CanonicalizeUnit(unit);
            var transformed = new List<string>();
            foreach (string rawLine in output.Split(['\r', '\n'], StringSplitOptions.None))
            {
                string line = rawLine.Trim();
                if (string.IsNullOrWhiteSpace(line))
                {
                    transformed.Add(rawLine);
                    continue;
                }

                Match simpleMatch = NumericOnlyLineRegex.Match(line);
                if (simpleMatch.Success)
                {
                    transformed.Add(line + " " + canonicalUnit);
                    continue;
                }

                Match labeledMatch = NumericWithOptionalLabelRegex.Match(line);
                if (labeledMatch.Success && string.IsNullOrWhiteSpace(labeledMatch.Groups["suffix"].Value))
                {
                    string prefix = string.IsNullOrWhiteSpace(labeledMatch.Groups["label"].Value)
                        ? string.Empty
                        : labeledMatch.Groups["label"].Value.Trim() + ": ";
                    transformed.Add(prefix + labeledMatch.Groups["value"].Value + " " + canonicalUnit);
                    continue;
                }

                transformed.Add(rawLine);
            }

            return string.Join("\n", transformed);
        }

        internal static string ExtractRelevantUnit(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return string.Empty;

            string lower = message.ToLowerInvariant();
            foreach (string unit in SandboxUnitWords)
            {
                if (Regex.IsMatch(lower, $@"\b{Regex.Escape(unit)}\b", RegexOptions.IgnoreCase))
                    return unit;
            }

            return string.Empty;
        }

        internal static string CanonicalizeUnit(string unit)
        {
            string lower = unit?.Trim().ToLowerInvariant() ?? string.Empty;
            return lower switch
            {
                "kilometers" => "km",
                "meters" => "m",
                "kilograms" => "kg",
                "percent" => "%",
                "seconds" => "s",
                "minutes" => "min",
                "hours" => "hr",
                _ => lower
            };
        }

        internal static string FormatPythonResultBlock(string output)
        {
            output = ArtifactRenderService.RemoveChartOutputLines(output);
            if (string.IsNullOrWhiteSpace(output))
                return string.Empty;

            var lines = new List<string>();
            foreach (string rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (line.Length == 0)
                    continue;

                var match = PythonResultLineRegex.Match(line);
                lines.Add(match.Success
                    ? $"- {match.Groups["label"].Value.Trim()}: {match.Groups["value"].Value.Trim()}"
                    : $"- {line}");
            }

            return lines.Count == 0 ? string.Empty : "[[PYTHON RESULT]]\n" + string.Join("\n", lines) + "\n[[END PYTHON RESULT]]";
        }

        internal static string BuildStructuredSandboxCorrectionPrompt(string code, PythonExecutionResult result, string originalUserMessage)
        {
            string errorType = string.IsNullOrWhiteSpace(result.ErrorType) ? "PythonError" : result.ErrorType.Trim();
            string errorLine = (result.Output ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? result.Output;

            return "Original code:\n```python\n" + code.Trim() + "\n```\n"
                + "User request: " + (string.IsNullOrWhiteSpace(originalUserMessage) ? "(not provided)" : originalUserMessage.Trim()) + "\n"
                + "Error: " + errorType + ": " + errorLine.Trim() + "\n"
                + "Return one full corrected Python script, not a partial diff.\n"
                + "Keep the original behavior, but make the code runnable in a fresh Python 3 environment.\n"
                + "Declare or assign every referenced identifier before use.\n"
                + "Never leave placeholders like name, x, y, data, value, result, args, or user_name undefined.\n"
                + "If the script greets a user or prints a person-specific message, read the value using input() before use.\n"
                + "Preserve existing variable names when valid, but replace undefined placeholder names with explicit assignments or input() where appropriate.\n"
                + "Output only a single corrected Python code block with no explanation.";
        }

        internal static string TryAutoRepairUndefinedPlaceholderPython(string code, PythonExecutionResult result)
        {
            if (string.IsNullOrWhiteSpace(code) || result == null || string.IsNullOrWhiteSpace(result.Output))
                return string.Empty;

            Match match = PythonNameErrorRegex.Match(result.Output);
            if (!match.Success)
                return string.Empty;

            string variableName = match.Groups["name"].Value.Trim();
            if (string.IsNullOrWhiteSpace(variableName))
                return string.Empty;

            string lower = variableName.ToLowerInvariant();
            string assignment = lower switch
            {
                "name" or "user_name" or "username" => $"{variableName} = input(\"Enter your name: \")",
                "message" or "text" => $"{variableName} = input(\"Enter {variableName.Replace('_', ' ')}: \")",
                "x" or "y" or "z" or "value" or "amount" or "number" or "count" => $"{variableName} = float(input(\"Enter {variableName}: \") )",
                _ => string.Empty
            };

            if (string.IsNullOrWhiteSpace(assignment))
                return string.Empty;

            if (Regex.IsMatch(code, $@"(?m)^\s*{Regex.Escape(variableName)}\s*=", RegexOptions.IgnoreCase))
                return string.Empty;

            var lines = code.Replace("\r\n", "\n").Split('\n').ToList();
            int insertIndex = 0;
            while (insertIndex < lines.Count)
            {
                string trimmed = lines[insertIndex].Trim();
                if (trimmed.StartsWith("import ", StringComparison.OrdinalIgnoreCase)
                    || trimmed.StartsWith("from ", StringComparison.OrdinalIgnoreCase)
                    || trimmed.StartsWith("#", StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(trimmed))
                {
                    insertIndex++;
                    continue;
                }

                break;
            }

            lines.Insert(insertIndex, assignment);
            return string.Join("\n", lines);
        }

        /// <summary>
        /// Runs a model's code and, when it fails, repairs it once: first a known placeholder mistake, then by asking the
        /// model for a corrected script.
        /// </summary>
        internal static async Task<PythonCodeExecutionOutcome> ExecuteAndRepairAsync(string code, string originalUserMessage,
            Func<string, Task<PythonExecutionResult>> execute, Func<string, Task<string>> correct, Func<string, Task> log)
        {
            PythonCodeExecutionOutcome Succeeded(string ran, PythonExecutionResult result) => new()
            {
                Code = ran,
                ExecutionResult = FormatPythonResultBlock(AppendUnitToNumericOutput(result.Output, originalUserMessage)),
                WasCorrected = !string.Equals(ran.Trim(), code.Trim(), StringComparison.Ordinal)
            };
            PythonCodeExecutionOutcome TimedOut() => new() { Code = code, ExecutionResult = "[[PYTHON TIMEOUT]]" };
            PythonCodeExecutionOutcome Failed(string error) => new() { Code = code, ExecutionResult = $"[[PYTHON ERROR]]{error}[[END PYTHON ERROR]]" };

            PythonExecutionResult first = await execute(code);
            if (first.Success)
            {
                await log($"Initial execution succeeded. Duration:{first.Duration.TotalMilliseconds:F0}ms");
                return Succeeded(code, first);
            }
            if (first.TimedOut)
            {
                await log("Initial execution timed out.");
                return TimedOut();
            }
            await log($"Initial execution failed. Type:{first.ErrorType}\nMessage:{first.Output}");

            string heuristicCode = TryAutoRepairUndefinedPlaceholderPython(code, first);
            if (!string.IsNullOrWhiteSpace(heuristicCode))
            {
                PythonExecutionResult heuristicResult = await execute(heuristicCode);
                if (heuristicResult.Success)
                {
                    await log($"Heuristic repair succeeded. Duration:{heuristicResult.Duration.TotalMilliseconds:F0}ms");
                    return Succeeded(heuristicCode, heuristicResult);
                }
            }

            string corrected = await correct(BuildStructuredSandboxCorrectionPrompt(code, first, originalUserMessage));
            string correctedCode = ExtractExplicitPythonCode(corrected);
            if (string.IsNullOrWhiteSpace(correctedCode))
                correctedCode = corrected.Trim();
            if (string.IsNullOrWhiteSpace(correctedCode))
                return Failed(first.Output);

            PythonExecutionResult second = await execute(correctedCode);
            if (second.Success)
            {
                await log($"Retry execution succeeded. Duration:{second.Duration.TotalMilliseconds:F0}ms");
                return Succeeded(correctedCode, second);
            }
            if (second.TimedOut)
            {
                await log("Retry execution timed out.");
                return TimedOut();
            }
            await log($"Retry execution failed. Type:{second.ErrorType}\nMessage:{second.Output}");
            return Failed(second.Output);
        }
    }

    internal sealed class PythonCodeExecutionOutcome
    {
        public string Code { get; init; } = string.Empty;
        public string ExecutionResult { get; init; } = string.Empty;
        public bool WasCorrected { get; init; }
    }

    /// <summary>Replaces input() calls, which have nobody to answer them, with sample values.</summary>
    internal sealed class PythonInputSanitizer
    {
        private static readonly Regex InputExpressionRegex = new("(?<expr>(?:(?<cast>int|float|str)\\s*\\(\\s*)?input\\s*\\([^\\r\\n]*?\\)\\s*\\)?)", RegexOptions.Compiled);
        private static readonly Regex InputAssignmentLineRegex = new("(?m)^(?<indent>\\s*)(?:(?<var>[A-Za-z_][A-Za-z0-9_]*)\\s*=\\s*)?(?<expr>(?:(?<cast>int|float|str)\\s*\\(\\s*)?input\\s*\\([^\\r\\n]*?\\)\\s*\\)?)(?<comment>\\s*#.*)?(?<newline>\\r?\\n|$)", RegexOptions.Compiled);
        private static readonly Regex PreambleAssignmentRegex = new(@"^(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=", RegexOptions.Compiled);

        public int Count { get; private set; }
        public List<string> Details { get; private set; } = new();

        public string Sanitize(string rawPythonCode)
        {
            Count = 0;
            Details = new List<string>();

            if (string.IsNullOrWhiteSpace(rawPythonCode))
                return rawPythonCode;

            var declaredVariables = ExtractDeclaredVariablesFromPreamble(rawPythonCode);
            string sanitized = InputAssignmentLineRegex.Replace(rawPythonCode, match => ReplaceWholeInputLine(match, declaredVariables));
            sanitized = InputExpressionRegex.Replace(sanitized, match => ReplaceResidualInputExpression(match, sanitized, declaredVariables));

            if (Count > 0)
            {
                sanitized = sanitized.TrimStart();
                sanitized = "# Values below were substituted automatically for sandbox execution.\n" + sanitized;
            }

            return sanitized;
        }

        private HashSet<string> ExtractDeclaredVariablesFromPreamble(string rawPythonCode)
        {
            var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in rawPythonCode.Replace("\r\n", "\n").Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line))
                    break;

                Match match = PreambleAssignmentRegex.Match(line.Trim());
                if (match.Success)
                    declared.Add(match.Groups["name"].Value);
            }

            return declared;
        }

        private string ReplaceWholeInputLine(Match match, HashSet<string> declaredVariables)
        {
            string variableName = match.Groups["var"].Value;
            string cast = match.Groups["cast"].Value;
            string newline = match.Groups["newline"].Value;
            string comment = match.Groups["comment"].Value;

            if (!string.IsNullOrWhiteSpace(variableName) && declaredVariables.Contains(variableName))
            {
                RecordSandboxInputSubstitution(variableName, "removed line because seeded variable already exists");
                return newline;
            }

            string defaultLiteral = GetInputDefaultLiteral(variableName);
            string replacement = ApplyPythonCast(defaultLiteral, cast);
            string detailVariable = string.IsNullOrWhiteSpace(variableName) ? "(unassigned)" : variableName;
            RecordSandboxInputSubstitution(detailVariable, $"replaced input() with {replacement}");

            string indent = match.Groups["indent"].Value;
            string assignmentPrefix = string.IsNullOrWhiteSpace(variableName) ? string.Empty : $"{variableName} = ";
            string commentSuffix = string.IsNullOrWhiteSpace(comment) ? string.Empty : comment.TrimEnd();
            return $"{indent}{assignmentPrefix}{replacement}{commentSuffix}{newline}";
        }

        private string ReplaceResidualInputExpression(Match match, string sanitizedCode, HashSet<string> declaredVariables)
        {
            string cast = match.Groups["cast"].Value;
            string variableName = TryExtractAssignedVariableName(sanitizedCode, match.Index);

            if (!string.IsNullOrWhiteSpace(variableName) && declaredVariables.Contains(variableName))
            {
                RecordSandboxInputSubstitution(variableName, "replaced residual input() with seeded variable reference");
                return variableName;
            }

            string defaultLiteral = GetInputDefaultLiteral(variableName);
            string replacement = ApplyPythonCast(defaultLiteral, cast);
            string detailVariable = string.IsNullOrWhiteSpace(variableName) ? "(unassigned)" : variableName;
            RecordSandboxInputSubstitution(detailVariable, $"replaced residual input() with {replacement}");
            return replacement;
        }

        private string TryExtractAssignedVariableName(string code, int matchIndex)
        {
            int lineStart = code.LastIndexOf('\n', Math.Max(0, matchIndex - 1));
            lineStart = lineStart < 0 ? 0 : lineStart + 1;
            int prefixLength = Math.Max(0, matchIndex - lineStart);
            string prefix = code.Substring(lineStart, prefixLength);
            Match assignmentMatch = Regex.Match(prefix, @"(?<var>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?:(?:int|float|str)\s*\(\s*)?$", RegexOptions.RightToLeft);
            return assignmentMatch.Success ? assignmentMatch.Groups["var"].Value : string.Empty;
        }

        private string GetInputDefaultLiteral(string variableName)
        {
            string lower = variableName?.ToLowerInvariant() ?? string.Empty;
            if (lower.Contains("name") || lower.Contains("user"))
                return "\"test_user\"";
            if (lower.Contains("email"))
                return "\"user@example.com\"";
            if (lower.Contains("path") || lower.Contains("file"))
                return "\"sample.txt\"";
            if (lower.Contains("hours") || lower.Contains("time") || lower.Contains("duration"))
                return "\"1\"";
            if (lower.Contains("amount") || lower.Contains("quantity") || lower.Contains("count") || lower.Contains("sold"))
                return "\"10\"";
            if (lower.Contains("cost") || lower.Contains("price") || lower.Contains("rate"))
                return "\"1.0\"";
            return "\"0\"";
        }

        private string ApplyPythonCast(string defaultLiteral, string cast)
        {
            return cast switch
            {
                "int" => $"int({defaultLiteral})",
                "float" => $"float({defaultLiteral})",
                "str" => $"str({defaultLiteral})",
                _ => defaultLiteral
            };
        }

        private void RecordSandboxInputSubstitution(string variableName, string action)
        {
            Count++;
            Details.Add($"{variableName}: {action}");
        }
    }

    public sealed class PythonExecutionResult
    {
        public bool Success { get; private set; }
        public string Output { get; private set; } = string.Empty;
        public TimeSpan Duration { get; private set; }
        public string SanitizedCode { get; private set; } = string.Empty;
        public string ErrorType { get; private set; } = string.Empty;
        public int InputSubstitutionCount { get; private set; }
        public bool TimedOut { get; private set; }

        public static PythonExecutionResult Ok(string output, TimeSpan duration, string sanitizedCode, int inputSubstitutionCount) =>
            new PythonExecutionResult
            {
                Success = true,
                Output = output ?? string.Empty,
                Duration = duration,
                SanitizedCode = sanitizedCode ?? string.Empty,
                InputSubstitutionCount = inputSubstitutionCount
            };

        public static PythonExecutionResult Fail(string error, TimeSpan duration, string sanitizedCode = "", int inputSubstitutionCount = 0, bool timedOut = false, string errorType = "") =>
            new PythonExecutionResult
            {
                Success = false,
                Output = error ?? "Python execution failed.",
                Duration = duration,
                SanitizedCode = sanitizedCode ?? string.Empty,
                ErrorType = errorType ?? string.Empty,
                InputSubstitutionCount = inputSubstitutionCount,
                TimedOut = timedOut
            };
    }
}
