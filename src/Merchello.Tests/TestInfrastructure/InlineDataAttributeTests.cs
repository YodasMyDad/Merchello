using Shouldly;
using Xunit;

namespace Merchello.Tests.TestInfrastructure;

public class InlineDataAttributeTests
{
    [Theory]
    [InlineData(14.4, "14.4")]
    [InlineData(0.002, "0.002")]
    [InlineData(-119.99, "-119.99")]
    [InlineData(1e-7, "0.0000001")]
    [InlineData(20.0, "20")]
    [InlineData(null, null)]
    public void DecimalParameter_GetsTheNumberAsWritten(decimal? value, string? written) =>
        (value?.ToString(System.Globalization.CultureInfo.InvariantCulture)).ShouldBe(written);

    [Theory]
    [InlineData(14.4)]
    public void OtherParameters_KeepTheirType(object value) => value.ShouldBeOfType<double>();

    [Theory]
    [InlineData(null)]
    public void OneNull_IsOneArgument(string? value) => value.ShouldBeNull();
}
