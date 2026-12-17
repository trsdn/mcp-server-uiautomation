using System.Globalization;

namespace UIAutomationMcp.Tests;

public sealed class CliInputTests
{
    [Fact]
    public void BooleanFlagsDoNotSwallowFollowingPositionalArguments()
    {
        var input = new CliInput(["--focused", "set-value", "hello", "--match-case", "extra"]);

        Assert.True(input.HasFlag("--focused"));
        Assert.True(input.HasFlag("--match-case"));
        Assert.Equal(["set-value", "hello", "extra"], input.GetPositionals());
    }

    [Fact]
    public void SupportsEqualsSyntaxForOptionsAndBooleanFlags()
    {
        var input = new CliInput(["--name=Calculator", "--try=false", "--cache=true"]);

        Assert.Equal("Calculator", input.GetOption("--name"));
        Assert.False(input.HasFlag("--try"));
        Assert.True(input.HasFlag("--cache"));
    }

    [Fact]
    public void CloudConsentFlagDoesNotConsumeFollowingOptions()
    {
        var input = new CliInput(["--allow-cloud", "--goal", "click save"]);

        Assert.True(input.HasFlag("--allow-cloud"));
        Assert.Equal("click save", input.GetOption("--goal"));
    }

    [Fact]
    public void ParseInvariantDoubleWorksUnderCommaDecimalCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal(45.5d, CliInput.ParseInvariantDouble("45.5"));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void ContainsHelpFlagStopsAtOptionTerminator()
    {
        Assert.True(CliInput.ContainsHelpFlag(["inspect", "--help"]));
        Assert.False(CliInput.ContainsHelpFlag(["action", "set-value", "--", "--help"]));
    }

    [Fact]
    public void BatchObjectArgsBecomeOptionsAndCommandWordsBecomePositionals()
    {
        var entry = UIAutomationMcp.CLI.BatchRunner.ParseCommands(
            """{"command":"action set-value","args":{"name":"Search","value":"hello","max-results":3,"summary":true,"cache":false,"handle":null}}""")
            .Single();

        var (command, arguments) = UIAutomationMcp.CLI.BatchRunner.ToInvocation(entry);
        var input = new CliInput(arguments);

        Assert.Equal("action", command);
        Assert.Equal(["set-value"], input.GetPositionals());
        Assert.Equal("Search", input.GetOption("--name"));
        Assert.Equal("hello", input.GetOption("--value"));
        Assert.Equal("3", input.GetOption("--max-results"));
        Assert.True(input.HasFlag("--summary"));
        Assert.False(input.HasFlag("--cache"));
        Assert.Null(input.GetOption("--handle"));
    }

    [Fact]
    public void BatchAcceptsArraysOfEntriesWithRawTokenArgs()
    {
        var entries = UIAutomationMcp.CLI.BatchRunner.ParseCommands(
            """[{"command":"find","args":["--automation-id","StartButton","--summary"]},{"command":"desktop"}]""");

        var (command, arguments) = UIAutomationMcp.CLI.BatchRunner.ToInvocation(entries[0]);

        Assert.Equal(2, entries.Count);
        Assert.Equal("find", command);
        Assert.Equal(["--automation-id", "StartButton", "--summary"], arguments);
        Assert.Empty(UIAutomationMcp.CLI.BatchRunner.ToInvocation(entries[1]).Arguments);
    }

    [Theory]
    [InlineData("batch")]
    [InlineData("--version")]
    [InlineData("help")]
    public void BatchRefusesCommandsThatCannotRunAsAnEntry(string command)
    {
        var entry = UIAutomationMcp.CLI.BatchRunner.ParseCommands($$"""{"command":"{{command}}"}""").Single();

        Assert.Throws<ArgumentException>(() => UIAutomationMcp.CLI.BatchRunner.ToInvocation(entry));
    }
}
