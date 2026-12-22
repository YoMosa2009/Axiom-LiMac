using Malx_AI;
using Xunit;

namespace Axiom.Core.Tests;

public sealed class ModelHealthTests
{
    [Fact]
    public void TheMenuNameAndTooltipSayWhenAModelIsDownOrFailing()
    {
        var down = new OpenRouterModelHealth(true, 0, 5, 40, false, "TestProvider");
        var shaky = down with { Uptime5Minutes = 60, Uptime30Minutes = 70 };
        var fine = down with { Uptime5Minutes = 99, Uptime30Minutes = 99 };

        Assert.Equal("Edios 1.5 · down", down.Mark("Edios 1.5"));
        Assert.Equal("Edios 1.5 · unstable", shaky.Mark("Edios 1.5"));
        Assert.Equal("Edios 1.5", fine.Mark("Edios 1.5"));
        Assert.Equal("Tip\nNot answering right now: TestProvider answered 5% of requests in the last 30 minutes (0% in the last 5).", down.MarkTooltip("Tip"));
        Assert.Equal("Tip", fine.MarkTooltip("Tip"));
    }
}
