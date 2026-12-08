using Waymark.Modules.Code.Search;

namespace Waymark.Tests.Code;

public sealed class TestPathsTests
{
    [Theory]
    [InlineData("tests/Unit/OrderTests.cs")]
    [InlineData("src/test/java/com/acme/OrderTest.java")]
    [InlineData("Waymark.Tests/A.cs")]
    [InlineData("src/App.Test/A.cs")]
    [InlineData("src/integrationTest/java/A.java")]
    [InlineData("app/src/androidTest/java/A.java")]
    [InlineData("src/functionalTest/java/A.java")]
    [InlineData("src/it/java/A.java")]
    public void TestFoldersAreTests(string path) => Assert.True(TestPaths.IsTest(path));

    [Theory]
    [InlineData("src/main/java/A.java")]
    [InlineData("src/main/java/it/A.java")]
    [InlineData("tests.md")]
    [InlineData("src/Testing/A.cs")]
    [InlineData("it/A.java")]
    public void OtherFoldersAreNot(string path) => Assert.False(TestPaths.IsTest(path));
}
