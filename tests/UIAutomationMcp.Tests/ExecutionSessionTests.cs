using System.Diagnostics;
using System.Text.Json;
using UIAutomationMcp.CLI;
using UIAutomationMcp.ComInterop;
using UIAutomationMcp.Service;

namespace UIAutomationMcp.Tests;

public sealed class IsolatedDesktopFactAttribute : FactAttribute
{
    public IsolatedDesktopFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("UIACHECK_ISOLATED_DESKTOP") != "1")
        {
            Skip = "Run this UI Automation test on its isolated desktop.";
        }
        else if (!DesktopAvailability.IsAvailable)
        {
            Skip = DesktopAvailability.SkipReason;
        }
    }
}

public sealed class ExecutionSessionTests
{
    [IsolatedDesktopFact]
    public async Task RunUsesFreshObservationsAndCompletesWithLiveTargets()
    {
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "bench", "runloop-fixture.ps1")))
        {
            repository = repository.Parent;
        }

        var fixturePath = Path.Combine(
            repository?.FullName ?? throw new InvalidOperationException("Could not locate the UI Automation repository."),
            "bench",
            "runloop-fixture.ps1");
        var temp = Path.Combine(Path.GetTempPath(), $"uiamcp-session-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        Process? fixture = null;
        Task<string>? fixtureError = null;

        try
        {
            fixture = StartFixture(fixturePath, temp);
            fixtureError = fixture.StandardError.ReadToEndAsync();
            var line = await fixture.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
            while (line?.StartsWith("WARNING:", StringComparison.Ordinal) == true)
            {
                line = await fixture.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
            }

            Assert.NotNull(line);
            Assert.StartsWith("HWND=", line, StringComparison.Ordinal);
            var handle = long.Parse(line!["HWND=".Length..], System.Globalization.CultureInfo.InvariantCulture);
            var service = new UiAutomationService();
            var plan = new[] { "enter the order number", "find the order", "show shipping details" };
            var settings = new RunLoop.Settings(
                "Look up order 7319 and show its shipping details",
                new Dictionary<string, string> { ["order"] = "7319" },
                Steps: plan);
            var decisionIndex = 0;

            var result = await RunLoop.RunAsync(
                new RunLoop.UiaDriver(service, handle),
                settings,
                (_, questions, _) =>
                {
                    var step = plan[decisionIndex++];
                    var label = step switch
                    {
                        "enter the order number" => "type into edit \"Order number\"",
                        "find the order" => "click button \"Find order\"",
                        _ => "click button \"Show shipping details\""
                    };
                    var answer = questions[0].Choices.Single(choice =>
                        choice.Value.StartsWith(label, StringComparison.Ordinal));
                    return Task.FromResult(new[] { new DecisionModelAnswer("test", answer.Key, 0.99, null, false) });
                },
                CancellationToken.None);

            Assert.Equal("completed", JsonSerializer.SerializeToElement(result).GetProperty("outcome").GetString());
            Assert.Equal(plan.Length, decisionIndex);
            var summaries = service.FindSummaries(new UiAutomationSearchRequest
            {
                WindowHandle = handle,
                Scope = "subtree",
                MaxResults = 64
            });
            Assert.Contains(summaries, item => item.Name == "Shipping details for 7319: shipped via DHL");
        }
        finally
        {
            try
            {
                if (fixture is not null)
                {
                    await File.WriteAllTextAsync(Path.Combine(temp, "runloop-fixture.stop"), string.Empty);
                    await fixture.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.Equal(0, fixture.ExitCode);
                    Assert.Equal(string.Empty, await fixtureError!);
                }
            }
            finally
            {
                fixture?.Dispose();
                if (Directory.Exists(temp))
                {
                    Directory.Delete(temp, recursive: true);
                }
            }
        }
    }

    private static Process StartFixture(string fixturePath, string temp)
    {
        var start = new ProcessStartInfo("powershell.exe")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-STA");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(fixturePath);
        start.Environment["TEMP"] = temp;
        start.Environment["TMP"] = temp;
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start the UI Automation fixture.");
    }
}
