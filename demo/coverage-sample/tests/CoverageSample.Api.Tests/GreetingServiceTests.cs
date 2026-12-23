using CoverageSample.Api;
using Xunit;

namespace CoverageSample.Api.Tests;

public sealed class GreetingServiceTests
{
    private readonly GreetingService _service = new();

    [Theory]
    [InlineData("Alice", "Hello, Alice!")]
    [InlineData("  Bob  ", "Hello, Bob!")]
    public void Greet_ReturnsExpectedMessage(string name, string expected)
    {
        Assert.Equal(expected, _service.Greet(name));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Greet_UsesWorldForMissingName(string? name)
    {
        Assert.Equal("Hello, world!", _service.Greet(name));
    }
}
