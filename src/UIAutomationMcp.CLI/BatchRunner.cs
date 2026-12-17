using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UIAutomationMcp.CLI;

/// <summary>
/// Runs several uiamcp commands in one process, so the .NET start-up, the GitHub CLI token
/// lookup and the TLS connection to a decision endpoint are paid once instead of per command.
/// </summary>
internal static class BatchRunner
{
    private static readonly JsonSerializerOptions EntryOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly HashSet<string> NonBatchableCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "batch",
        "help",
        "version"
    };

    public static async Task<int> RunAsync(
        CliInput input,
        Func<string, CliInput, Task<object?>> execute,
        JsonSerializerOptions resultOptions,
        CliContext context)
    {
        var entries = ParseCommands(await ReadInputAsync(input.GetOption("--input"), context));
        if (entries.Count == 0)
        {
            throw new ArgumentException("No commands provided to 'uiamcp batch'.");
        }

        var stopOnError = input.HasFlag("--stop-on-error");
        var lineOptions = new JsonSerializerOptions(resultOptions) { WriteIndented = false };
        var hasErrors = false;
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            var watch = Stopwatch.StartNew();
            var line = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["index"] = index,
                ["command"] = entry.Command
            };

            try
            {
                var (command, arguments) = ToInvocation(entry);
                var result = await execute(command, new CliInput(arguments));
                line["success"] = true;
                line["result"] = result;
            }
            catch (Exception ex)
            {
                hasErrors = true;
                line["success"] = false;
                line["error"] = ex.Message;
                line["errorType"] = ex.GetType().Name;
            }

            line["elapsedMs"] = watch.ElapsedMilliseconds;
            context.Out.WriteLine(JsonSerializer.Serialize(line, lineOptions));
            if (hasErrors && stopOnError)
            {
                break;
            }
        }

        return hasErrors ? 1 : 0;
    }

    internal static IReadOnlyList<BatchEntry> ParseCommands(string content)
    {
        var trimmed = content.Trim();
        if (trimmed.Length == 0)
        {
            return [];
        }

        try
        {
            if (trimmed[0] == '[')
            {
                return JsonSerializer.Deserialize<List<BatchEntry>>(trimmed, EntryOptions) ?? [];
            }

            var entries = new List<BatchEntry>();
            foreach (var rawLine in trimmed.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length > 0
                    && JsonSerializer.Deserialize<BatchEntry>(line, EntryOptions) is { } entry)
                {
                    entries.Add(entry);
                }
            }

            return entries;
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"Invalid batch JSON: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Turns an entry into a command name and CLI tokens. The command may carry positionals
    /// (<c>"action invoke"</c>, <c>"decision status"</c>); <c>args</c> is either an array of
    /// raw tokens or an object whose keys become options, with <c>true</c> meaning a bare flag
    /// and <c>false</c> or <c>null</c> leaving the option out.
    /// </summary>
    internal static (string Command, string[] Arguments) ToInvocation(BatchEntry entry)
    {
        var words = entry.Command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0)
        {
            throw new ArgumentException("Batch entry is missing 'command'.");
        }

        var command = words[0].ToLowerInvariant();
        if (NonBatchableCommands.Contains(command) || command.StartsWith('-'))
        {
            throw new ArgumentException($"'{words[0]}' cannot run inside a batch.");
        }

        var arguments = new List<string>(words.Skip(1));
        if (entry.Args is { } args)
        {
            switch (args.ValueKind)
            {
                case JsonValueKind.Array:
                    arguments.AddRange(args.EnumerateArray().Select(ToToken));
                    break;
                case JsonValueKind.Object:
                    foreach (var property in args.EnumerateObject())
                    {
                        var option = property.Name.StartsWith('-') ? property.Name : "--" + property.Name;
                        switch (property.Value.ValueKind)
                        {
                            case JsonValueKind.True:
                                arguments.Add(option);
                                break;
                            case JsonValueKind.False or JsonValueKind.Null:
                                break;
                            default:
                                arguments.Add(option);
                                arguments.Add(ToToken(property.Value));
                                break;
                        }
                    }

                    break;
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    break;
                default:
                    throw new ArgumentException("Batch 'args' must be an array of tokens or an object of options.");
            }
        }

        return (command, [.. arguments]);
    }

    private static string ToToken(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => bool.TrueString.ToLower(CultureInfo.InvariantCulture),
        JsonValueKind.False => bool.FalseString.ToLower(CultureInfo.InvariantCulture),
        _ => throw new ArgumentException($"Batch argument values must be strings, numbers or booleans, not {value.ValueKind}.")
    };

    /// <summary>
    /// Whether a batch with this <c>--input</c> value reads standard input. The background
    /// service client uses the same rule to decide whether to forward stdin.
    /// </summary>
    internal static bool ReadsStandardInput(string? inputFile, bool inputRedirected) =>
        (string.IsNullOrWhiteSpace(inputFile) || inputFile == "-")
        && (inputFile is not null || inputRedirected);

    private static async Task<string> ReadInputAsync(string? inputFile, CliContext context)
    {
        if (string.IsNullOrWhiteSpace(inputFile) || inputFile == "-")
        {
            if (!ReadsStandardInput(inputFile, context.IsInputRedirected))
            {
                throw new ArgumentException("Provide --input <file> or pipe a JSON array or NDJSON to stdin.");
            }

            return await context.In.ReadToEndAsync();
        }

        var fullPath = context.ResolvePath(inputFile);
        return File.Exists(fullPath)
            ? await File.ReadAllTextAsync(fullPath)
            : throw new ArgumentException($"Batch input file not found: '{fullPath}'.");
    }

    internal sealed class BatchEntry
    {
        [JsonPropertyName("command")]
        public string Command { get; init; } = string.Empty;

        [JsonPropertyName("args")]
        public JsonElement? Args { get; init; }
    }
}
