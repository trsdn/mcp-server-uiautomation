using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace UIAutomationMcp.CLI;

internal sealed class DecisionModelClient
{
    private const string CopilotUserAgent = "GitHubCopilotChat/0.48.1";

    // The background service keeps this client for hours; recycling pooled connections picks up DNS changes.
    private static readonly HttpClient SharedHttpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };
    private static readonly string UiamcpUserAgent =
        $"uiamcp/{typeof(DecisionModelClient).Assembly.GetName().Version?.ToString(3) ?? "1.0.0"}";

    private readonly DecisionEndpoint endpoint;
    private readonly HttpClient httpClient;
    private readonly Func<string, string?> environment;
    private readonly GitHubTokenCache gitHubTokens;
    private Task<string?>? credentials;

    public DecisionModelClient(
        DecisionEndpoint endpoint,
        HttpClient? httpClient = null,
        Func<string, string?>? environment = null,
        GitHubTokenCache? gitHubTokens = null)
    {
        this.endpoint = endpoint;
        this.httpClient = httpClient ?? SharedHttpClient;
        this.environment = environment ?? Environment.GetEnvironmentVariable;
        this.gitHubTokens = gitHubTokens ?? GitHubTokenCache.Shared;
    }

    /// <summary>
    /// Starts resolving the bearer token in the background, so that spawning the GitHub CLI
    /// overlaps the UI Automation search instead of following it. Failures surface on the
    /// request that needs the token.
    /// </summary>
    public void PrefetchCredentials(CancellationToken cancellationToken = default) =>
        credentials ??= Task.Run(() => GetTokenAsync(cancellationToken), cancellationToken);

    public async Task<DecisionModelAnswer> ChooseAsync(
        string context,
        string instructions,
        IReadOnlyDictionary<string, string> choices,
        CancellationToken cancellationToken = default)
    {
        var answers = await ChooseManyAsync(context, [new DecisionQuestion("decision", instructions, choices)], cancellationToken);
        return answers[0];
    }

    public async Task<DecisionModelAnswer[]> ChooseManyAsync(
        string context,
        IReadOnlyList<DecisionQuestion> questions,
        CancellationToken cancellationToken = default)
    {
        var body = endpoint.Format == DecisionConfiguration.DecisionsFormat
            ? JsonSerializer.Serialize(new
            {
                model = endpoint.Model,
                input = context,
                questions = questions.Select(q => new
                {
                    type = "choice",
                    name = q.Name,
                    instructions = q.Instructions,
                    choices = q.Choices.Select(choice => new { value = choice.Key, description = choice.Value })
                })
            })
            : JsonSerializer.Serialize(new
            {
                model = endpoint.Model,
                state = context,
                questions = questions.ToDictionary(q => q.Name,
                    q => new { type = "choice", instructions = q.Instructions, criteria = q.Choices })
            });

        using var document = await SendAsync(body, cancellationToken);
        var answers = questions.Select(q => ParseChoiceResponse(document.RootElement, endpoint.Model, q.Choices, q.Name)).ToArray();
        // Usage belongs to the request; report it once, on the first answer.
        if (answers.Length > 0 && ReadUsage(document.RootElement) is { } usage)
            answers[0] = answers[0] with { InputTokens = usage.Input, OutputTokens = usage.Output };
        return answers;
    }

    public async Task<DecisionModelAnswer> VerifyAsync(
        string context,
        string instructions,
        CancellationToken cancellationToken = default)
    {
        var body = endpoint.Format == DecisionConfiguration.DecisionsFormat
            ? JsonSerializer.Serialize(new
            {
                model = endpoint.Model,
                input = context,
                questions = new[]
                {
                    new { type = "predicate", name = "verified", instructions }
                }
            })
            : JsonSerializer.Serialize(new
            {
                model = endpoint.Model,
                state = context,
                questions = new Dictionary<string, object>
                {
                    ["verified"] = new { type = "noul", instructions }
                }
            });

        using var document = await SendAsync(body, cancellationToken);
        return ParsePredicateResponse(document.RootElement, endpoint.Model);
    }

    internal static (int Input, int Output)? ReadUsage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("usage", out var usage)
            || usage.ValueKind != JsonValueKind.Object)
            return null;
        static int Read(JsonElement usage, string a, string b) =>
            usage.TryGetProperty(a, out var v) && v.TryGetInt32(out var n) ? n
            : usage.TryGetProperty(b, out v) && v.TryGetInt32(out n) ? n : 0;
        return (Read(usage, "input_tokens", "prompt_tokens"), Read(usage, "output_tokens", "completion_tokens"));
    }

    internal static DecisionModelAnswer ParseChoiceResponse(
        JsonElement root,
        string model,
        IReadOnlyDictionary<string, string> choices,
        string name = "decision")
    {
        var answer = FindAnswer(root, name);
        if (answer is null
            || !TryGetString(answer.Value, "choice", out var choice)
            || !choices.ContainsKey(choice))
        {
            return new DecisionModelAnswer(model, null, null, null, true);
        }

        // Microsoft Decision 1.1 reports `confidence` as the margin between the two best
        // options, so the chosen option's own probability is the comparable score.
        var probabilities = ReadProbabilities(answer.Value);
        if (!probabilities.TryGetValue(choice, out var confidence)
            && !TryGetNumber(answer.Value, "confidence", out confidence))
        {
            return new DecisionModelAnswer(model, null, null, null, true);
        }

        return confidence is < 0 or > 1
            ? new DecisionModelAnswer(model, null, null, null, true)
            : new DecisionModelAnswer(model, choice, confidence, probabilities, false);
    }

    internal static DecisionModelAnswer ParsePredicateResponse(JsonElement root, string model)
    {
        var answer = FindAnswer(root, "verified");
        if (answer is null
            || (!TryGetNumber(answer.Value, "probability", out var probability)
                && !TryGetNumber(answer.Value, "noul", out probability))
            || probability is < 0 or > 1)
        {
            return new DecisionModelAnswer(model, null, null, null, true);
        }

        return new DecisionModelAnswer(model, probability >= 0.5 ? "true" : "false", probability, null, false);
    }

    internal static string BuildChoiceContext<T>(
        string goal,
        IReadOnlyList<T> candidates,
        Func<T, string> describe)
    {
        var builder = new StringBuilder();
        builder.AppendLine("Goal:");
        builder.AppendLine(goal);
        builder.AppendLine();
        builder.AppendLine("Candidate elements:");
        foreach (var candidate in candidates)
        {
            builder.AppendLine(describe(candidate));
        }

        return builder.ToString();
    }

    private async Task<JsonDocument> SendAsync(string body, CancellationToken cancellationToken)
    {
        var token = await (credentials ??= GetTokenAsync(cancellationToken)).WaitAsync(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.Url);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (endpoint.IsCopilot)
        {
            request.Headers.TryAddWithoutValidation("User-Agent", CopilotUserAgent);
            request.Headers.TryAddWithoutValidation("Editor-Version", "vscode/1.132.0");
            request.Headers.TryAddWithoutValidation("Editor-Plugin-Version", "copilot-chat/0.48.1");
            request.Headers.TryAddWithoutValidation("Openai-Intent", "conversation-panel");
            request.Headers.TryAddWithoutValidation("Copilot-Integration-Id", "vscode-chat");
        }
        else
        {
            request.Headers.TryAddWithoutValidation("User-Agent", UiamcpUserAgent);
        }

        request.Content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized && token is not null && endpoint.Auth == "gh")
            {
                gitHubTokens.Invalidate(endpoint.Account, token);
            }

            // A 4xx body explains what the endpoint rejected (for example an oversized request); keep it short.
            var detail = (int)response.StatusCode is >= 400 and < 500 and not 401 and not 403
                ? await response.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            detail = detail.Length > 300 ? detail[..300] : detail;
            throw new HttpRequestException(
                $"Decision model request to {endpoint.Url.Host} failed with HTTP {(int)response.StatusCode}." +
                (detail.Length > 0 ? $" {detail}" : string.Empty),
                null,
                response.StatusCode);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private async Task<string?> GetTokenAsync(CancellationToken cancellationToken)
    {
        if (endpoint.Auth == "none")
        {
            return null;
        }

        if (endpoint.Auth.StartsWith("env:", StringComparison.Ordinal))
        {
            var variable = endpoint.Auth["env:".Length..];
            var value = environment(variable);
            return string.IsNullOrWhiteSpace(value)
                ? throw new InvalidOperationException(
                    $"Environment variable {variable} is not set; it must hold the bearer token for the decision endpoint.")
                : value.Trim();
        }

        return await gitHubTokens.GetAsync(endpoint.Account, cancellationToken);
    }

    internal static async Task<string> FetchGitHubTokenAsync(string? account, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "gh",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("auth");
        startInfo.ArgumentList.Add("token");
        if (!string.IsNullOrWhiteSpace(account))
        {
            startInfo.ArgumentList.Add("--user");
            startInfo.ArgumentList.Add(account);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start GitHub CLI to retrieve an authentication token.");
        using var registration = cancellationToken.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        });

        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Timed out while retrieving a GitHub CLI authentication token.");
        }

        var token = (await outputTask).Trim();
        _ = await errorTask;
        if (process.ExitCode != 0 || token.Length == 0)
        {
            throw new InvalidOperationException("Could not retrieve a GitHub Copilot token. Sign in with `gh auth login` first.");
        }

        return token;
    }

    private static JsonElement? FindAnswer(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("answers", out var answers))
        {
            return null;
        }

        if (answers.ValueKind == JsonValueKind.Array)
        {
            JsonElement? match = null;
            foreach (var answer in answers.EnumerateArray())
            {
                if (TryGetString(answer, "name", out var answerName)
                    && answerName.Equals(name, StringComparison.Ordinal))
                {
                    if (match.HasValue) return null;
                    match = answer;
                }
            }

            return match;
        }

        if (answers.ValueKind != JsonValueKind.Object) return null;
        var matches = answers.EnumerateObject().Where(p => p.NameEquals(name)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Value : null;
    }

    private static bool TryGetString(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(propertyName, out var property)
            || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString() ?? string.Empty;
        return value.Length > 0;
    }

    private static bool TryGetNumber(JsonElement element, string propertyName, out double value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetDouble(out value)
            && double.IsFinite(value);
    }

    private static Dictionary<string, double> ReadProbabilities(JsonElement answer)
    {
        if (!answer.TryGetProperty("probabilities", out var probabilities))
        {
            return new Dictionary<string, double>();
        }

        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        if (probabilities.ValueKind == JsonValueKind.Array)
        {
            foreach (var probability in probabilities.EnumerateArray())
            {
                if (TryGetString(probability, "value", out var value)
                    && TryGetNumber(probability, "probability", out var score))
                {
                    result[value] = score;
                }
            }
        }
        else if (probabilities.ValueKind == JsonValueKind.Object)
        {
            foreach (var probability in probabilities.EnumerateObject())
            {
                if (probability.Value.ValueKind == JsonValueKind.Number
                    && probability.Value.TryGetDouble(out var score)
                    && double.IsFinite(score))
                {
                    result[probability.Name] = score;
                }
            }
        }

        return result;
    }
}

internal sealed record DecisionQuestion(string Name, string Instructions, IReadOnlyDictionary<string, string> Choices);

internal sealed record DecisionModelAnswer(
    string Model,
    string? Value,
    double? Confidence,
    IReadOnlyDictionary<string, double>? Probabilities,
    bool Refused)
{
    public int? InputTokens { get; init; }

    public int? OutputTokens { get; init; }
}

/// <summary>
/// Shares one GitHub CLI token lookup per account, so a batch of decision commands, or a run of
/// commands served by the background service, spawns <c>gh</c> once. Tokens live in memory only.
/// A cached token is dropped after <see cref="DefaultLifetime"/>, when the GitHub CLI's
/// <c>hosts.yml</c> changes (<c>gh auth login</c>, <c>logout</c> or <c>switch</c>), when the lookup
/// failed, or when the endpoint rejected it, so the next request asks <c>gh</c> again.
/// </summary>
internal sealed class GitHubTokenCache(
    Func<string?, CancellationToken, Task<string>> fetch,
    TimeSpan? lifetime = null,
    TimeProvider? time = null,
    Func<string?>? configurationStamp = null)
{
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(10);

    private readonly Dictionary<string, Lookup> lookups = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan lifetime = lifetime ?? DefaultLifetime;
    private readonly TimeProvider time = time ?? TimeProvider.System;

    public static GitHubTokenCache Shared { get; } = new(
        DecisionModelClient.FetchGitHubTokenAsync,
        configurationStamp: ReadGitHubCliStamp);

    public async Task<string> GetAsync(string? account, CancellationToken cancellationToken)
    {
        var key = account ?? string.Empty;
        var stamp = configurationStamp?.Invoke();
        var now = time.GetUtcNow();
        Lookup lookup;
        lock (lookups)
        {
            if (!lookups.TryGetValue(key, out lookup!)
                || now - lookup.Started >= lifetime
                || !string.Equals(lookup.Stamp, stamp, StringComparison.Ordinal))
            {
                // The shared lookup must not be cancelled by whichever caller happened to start it.
                lookup = new Lookup(Task.Run(() => fetch(account, CancellationToken.None)), now, stamp);
                lookups[key] = lookup;
            }
        }

        try
        {
            return await lookup.Token.WaitAsync(cancellationToken);
        }
        catch when (lookup.Token.IsFaulted || lookup.Token.IsCanceled)
        {
            Remove(key, lookup);
            throw;
        }
    }

    public void Invalidate(string? account, string rejectedToken)
    {
        var key = account ?? string.Empty;
        lock (lookups)
        {
            if (lookups.TryGetValue(key, out var lookup)
                && lookup.Token.IsCompletedSuccessfully
                && lookup.Token.Result == rejectedToken)
            {
                lookups.Remove(key);
            }
        }
    }

    private void Remove(string key, Lookup lookup)
    {
        lock (lookups)
        {
            if (lookups.TryGetValue(key, out var current) && ReferenceEquals(current, lookup))
            {
                lookups.Remove(key);
            }
        }
    }

    /// <summary>
    /// Identifies the GitHub CLI's account file, which <c>gh</c> rewrites on login, logout and
    /// account switch. It lives in <c>GH_CONFIG_DIR</c>, else <c>XDG_CONFIG_HOME\gh</c>, else
    /// <c>%APPDATA%\GitHub CLI</c>.
    /// </summary>
    internal static string? ReadGitHubCliStamp()
    {
        try
        {
            var configured = Environment.GetEnvironmentVariable("GH_CONFIG_DIR");
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            var appData = Environment.GetEnvironmentVariable("APPDATA");
            var directory = !string.IsNullOrWhiteSpace(configured)
                ? configured
                : !string.IsNullOrWhiteSpace(xdg)
                    ? Path.Combine(xdg, "gh")
                    : !string.IsNullOrWhiteSpace(appData)
                        ? Path.Combine(appData, "GitHub CLI")
                        : null;
            if (directory is null)
            {
                return null;
            }

            var hosts = new FileInfo(Path.Combine(directory, "hosts.yml"));
            return hosts.Exists ? $"{hosts.LastWriteTimeUtc.Ticks}:{hosts.Length}" : "missing";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private sealed record Lookup(Task<string> Token, DateTimeOffset Started, string? Stamp);
}
