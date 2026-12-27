using System.Globalization;
using System.Reflection;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Load;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;
using Xunit;

namespace MeshAdapter.Sdk.Tests.Nodes.Load;

/// <summary>
///     AB#9580: .NET 11 converts a double to decimal exactly (0.1 becomes 0.1000000000000000055...). A stored decimal
///     still equals the double written from it, and an amount shown from a double still rounds as before.
/// </summary>
public class DecimalDoubleComparisonTests
{
    [Theory]
    [InlineData("1.23")]
    [InlineData("0.1")]
    [InlineData("2.675")]
    public void AttributeValueComparer_StoredDecimalEqualsTheDoubleWrittenFromIt(string text)
    {
        var stored = decimal.Parse(text, CultureInfo.InvariantCulture);
        var written = double.Parse(text, CultureInfo.InvariantCulture);

        Assert.True(AttributeValueComparer.AreEqual(stored, written));
        Assert.True(AttributeValueComparer.AreEqual(written, stored));
        Assert.False(AttributeValueComparer.AreEqual(stored, written + 0.5));
    }

    [Theory]
    [InlineData(2.675, "2.675")]
    [InlineData(128.4, "128.4")]
    [InlineData(0.125, "0.125")]
    public void FormatMoney_ADouble_RoundsLikeItsDecimalText(double raw, string text)
    {
        var format = typeof(NotificationPlaceholderResolver).GetMethod("FormatMoney",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var expected = decimal.Parse(text, CultureInfo.InvariantCulture)
            .ToString("N2", NotificationPlaceholderCatalog.Culture);

        Assert.Equal(expected, (string)format.Invoke(null, [raw])!);
    }
}
