using AccountManager.Core.Accounts;
using Xunit;

namespace AccountManager.Core.Tests;

public class PlanNamesTests
{
    [Theory]
    [InlineData("self_serve_business_prolite", "TeamPro")]
    [InlineData("self_serve_business_premium", "TeamPro")]
    [InlineData("SELF_SERVE_BUSINESS_PRO", "TeamPro")]
    [InlineData("self_serve_business", "Team")]
    [InlineData("self_serve_business_standard", "Team")]
    [InlineData("business", "Team")]
    [InlineData("team", "Team")]
    [InlineData("plus", "Plus")]
    [InlineData("pro", "Pro")]
    [InlineData("free", "Free")]
    [InlineData("go", "Go")]
    [InlineData("enterprise", "Enterprise")]
    [InlineData("edu", "Edu")]
    [InlineData("Unknown_Plan", "Unknown_Plan")]
    [InlineData(null, "—")]
    [InlineData(" ", "—")]
    public void PlanTypesGetShortNames(string? plan, string expected)
        => Assert.Equal(expected, PlanNames.Display(plan));
}
