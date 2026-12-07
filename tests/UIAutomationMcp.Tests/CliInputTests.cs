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
}
