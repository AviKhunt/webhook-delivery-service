using Hookline.Core.Validation;

namespace Hookline.UnitTests.Validation;

public sealed class InputRulesTests
{
    [Theory]
    [InlineData("order.created", true)]
    [InlineData("invoice.line_item.v2", true)]
    [InlineData("ping", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("order..created", false)]
    [InlineData(".created", false)]
    [InlineData("order created", false)]
    [InlineData("order.created\n", false)]
    public void IsEventType_AcceptsDottedIdentifiers(string? value, bool expected) =>
        Assert.Equal(expected, InputRules.IsEventType(value));

    [Fact]
    public void IsEventType_RejectsOverlongNames() =>
        Assert.False(InputRules.IsEventType(new string('a', InputRules.MaxEventTypeLength + 1)));
}
