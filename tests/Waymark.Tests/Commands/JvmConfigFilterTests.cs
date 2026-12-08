using Waymark.Modules.Commands.Recipes;

namespace Waymark.Tests.Commands;

/// <summary>Only options that size or tune the JVM survive .mvn/jvm.config; anything that loads code is dropped and listed.</summary>
public sealed class JvmConfigFilterTests
{
    [Theory]
    [InlineData("-Xmx2g")]
    [InlineData("-Xms512m")]
    [InlineData("-Xss4m")]
    [InlineData("-XX:+UseG1GC")]
    [InlineData("-XX:+UseParallelGC")]
    [InlineData("-XX:MaxMetaspaceSize=512m")]
    [InlineData("-XX:ReservedCodeCacheSize=240m")]
    [InlineData("-XX:TieredStopAtLevel=1")]
    [InlineData("--add-opens=java.base/java.lang=ALL-UNNAMED")]
    [InlineData("--add-exports=jdk.compiler/com.sun.tools.javac.api=ALL-UNNAMED")]
    [InlineData("-Dfile.encoding=UTF-8")]
    [InlineData("-Duser.timezone=UTC")]
    public void KeptForms(string token)
    {
        var (kept, dropped) = JvmConfigFilter.Filter([token]);

        Assert.Equal([token], kept);
        Assert.Empty(dropped);
    }

    [Theory]
    [InlineData("-javaagent:/tmp/agent.jar")]
    [InlineData("-agentlib:jdwp=transport=dt_socket,server=y")]
    [InlineData("-agentpath:/tmp/lib.so")]
    [InlineData("-Xbootclasspath/a:/tmp/x.jar")]
    [InlineData("-Xrunjdwp:transport=dt_socket")]
    [InlineData("-Xdebug")]
    [InlineData("-XX:OnError=sh -c x")]
    [InlineData("-XX:OnOutOfMemoryError=kill")]
    [InlineData("-Djava.system.class.loader=evil.Loader")]
    [InlineData("-Djava.ext.dirs=/tmp")]
    [InlineData("-Djava.endorsed.dirs=/tmp")]
    [InlineData("-Dmaven.ext.class.path=/tmp/x.jar")]
    [InlineData("-Dname=$(whoami)")]
    [InlineData("-XX:+UnlockDiagnosticVMOptions")]
    [InlineData("-cp")]
    public void DroppedForms(string token)
    {
        var (kept, dropped) = JvmConfigFilter.Filter([token]);

        Assert.Empty(kept);
        Assert.Equal([token], dropped);
    }

    [Fact]
    public void TheTwoTokenAddOpensFormIsKeptWhole()
    {
        var (kept, _) = JvmConfigFilter.Filter(["--add-opens", "java.base/java.util=ALL-UNNAMED"]);

        Assert.Equal(["--add-opens", "java.base/java.util=ALL-UNNAMED"], kept);
    }

    [Fact]
    public void AnAddOpensWithABadValueIsDropped()
    {
        var (kept, dropped) = JvmConfigFilter.Filter(["--add-opens", "$(rm -rf)"]);

        Assert.Empty(kept);
        Assert.Equal(["--add-opens"], dropped);
    }

    [Fact]
    public void OrderIsKept()
    {
        var (kept, dropped) = JvmConfigFilter.Filter(["-Xmx1g", "-javaagent:a.jar", "-Da=b", "-agentlib:x", "-XX:+UseZGC"]);

        Assert.Equal(["-Xmx1g", "-Da=b", "-XX:+UseZGC"], kept);
        Assert.Equal(["-javaagent:a.jar", "-agentlib:x"], dropped);
    }
}
