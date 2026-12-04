using Cya2.Core.Utilities;
using Xunit;

namespace Cya2.Application.Tests;

public sealed class InternAccountUtilityTests
{
    [Fact]
    public void GetAccountSelectorDisplayName_FormatsInternNameByLastNameAndPreservesOrdinaryFundDisplay()
    {
        Assert.Equal("Doe, Jane (Intern)", InternAccountUtility.GetAccountSelectorDisplayName("Intern: Jane Doe"));
        Assert.Equal("Doe, Jane (Intern)", InternAccountUtility.GetAccountSelectorDisplayName("Intern: Doe, Jane"));
        Assert.Equal("Marcus (Intern)", InternAccountUtility.GetAccountSelectorDisplayName("Intern: Marcus"));
        Assert.Equal("General", InternAccountUtility.GetAccountSelectorDisplayName("General: Donations"));
    }

    [Theory]
    [InlineData("Intern: Jane Doe", "Doe, Jane (Intern)")]
    [InlineData("Intern: John Smith", "Smith, John (Intern)")]
    [InlineData("General: Donations", "General")]
    [InlineData("Operations", "Operations")]
    public void GetAccountSelectorDisplayName_ProvidesOverviewLabels(string fund, string expected)
    {
        Assert.Equal(expected, InternAccountUtility.GetAccountSelectorDisplayName(fund));
    }

    [Fact]
    public void GetAccountSelectorSortKey_UsesFormattedInternName()
    {
        Assert.Equal("Doe, Jane (Intern)", InternAccountUtility.GetAccountSelectorSortKey("Intern: Jane Doe"));
        Assert.Equal("General", InternAccountUtility.GetAccountSelectorSortKey("General: Donations"));
    }
}
