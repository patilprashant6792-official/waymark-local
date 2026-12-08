using Waymark.Languages.Java;

namespace Waymark.Tests.Code;

public sealed class JavaPackageNamesTests
{
    [Theory]
    [InlineData("src/main/java/com/acme/orders/Order.java", "com.acme.orders")]
    [InlineData("orders/src/test/java/com/acme/OrderTest.java", "com.acme")]
    [InlineData("src\\integrationTest\\java\\com\\acme\\It.java", "com.acme")]
    [InlineData("src/main/java/Root.java", "")]
    [InlineData("lib/com/acme/Order.java", "")]
    [InlineData("Order.java", "")]
    [InlineData("", "")]
    public void ThePackageComesFromTheFoldersBelowTheSourceSet(string path, string expected) =>
        Assert.Equal(expected, JavaPackageNames.FromPath(path));

    [Fact]
    public void NullIsRefused() => Assert.Throws<ArgumentNullException>(() => JavaPackageNames.FromPath(null!));
}
