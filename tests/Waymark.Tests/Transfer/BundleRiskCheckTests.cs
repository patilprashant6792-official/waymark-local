using Waymark.Core.Security;
using Waymark.Core.Transfer;

namespace Waymark.Tests.Transfer;

public sealed class BundleRiskCheckTests
{
    private static readonly RedactionFinding Connection = new("connection-secret", 2);
    private static readonly RedactionFinding ApiKey = new("generic-api-key", 1);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NothingFoundPassesWithoutAuditText(bool confirmed)
    {
        var accepted = BundleRiskCheck.Enforce([], confirmed, BundleRiskCheck.ExportMessage);

        Assert.Equal(string.Empty, accepted);
    }

    [Fact]
    public void FindingsWithoutConfirmationAreRefusedWithKindsAndCounts()
    {
        var ex = Assert.Throws<BundleSecretsFoundException>(() => BundleRiskCheck.Enforce([Connection, ApiKey], ownerConfirmed: false, BundleRiskCheck.ExportMessage));

        Assert.Equal(BundleRiskCheck.ExportMessage, ex.Message);
        Assert.Equal([Connection, ApiKey], ex.Findings);
        Assert.Equal("connection-secret ×2, generic-api-key ×1", ex.Summary);
    }

    [Fact]
    public void TheImportRefusalCarriesItsOwnMessage()
    {
        var ex = Assert.Throws<BundleSecretsFoundException>(() => BundleRiskCheck.Enforce([ApiKey], ownerConfirmed: false, BundleRiskCheck.ImportMessage));

        Assert.Equal(BundleRiskCheck.ImportMessage, ex.Message);
    }

    [Fact]
    public void ConfirmedFindingsPassAndTheAuditTextSaysWhatWasAccepted()
    {
        var accepted = BundleRiskCheck.Enforce([Connection, ApiKey], ownerConfirmed: true, BundleRiskCheck.ExportMessage);

        Assert.Equal("; the owner confirmed 3 possible secret(s): connection-secret ×2, generic-api-key ×1", accepted);
    }

    [Fact]
    public void FindingsWithZeroCountAreIgnored()
    {
        RedactionFinding empty = new("url-credentials", 0);

        Assert.Equal(string.Empty, BundleRiskCheck.Enforce([empty], ownerConfirmed: false, BundleRiskCheck.ExportMessage));
        Assert.Equal(0, BundleRiskCheck.Total([empty]));
        Assert.Equal("generic-api-key ×1", BundleRiskCheck.Describe([empty, ApiKey]));
    }

    [Fact]
    public void TotalSumsEveryKind()
    {
        Assert.Equal(3, BundleRiskCheck.Total([Connection, ApiKey]));
        Assert.Equal(0, BundleRiskCheck.Total([]));
    }

    [Fact]
    public void DescribeKeepsTheOrderFoundAndIsEmptyForNoFindings()
    {
        Assert.Equal("generic-api-key ×1, connection-secret ×2", BundleRiskCheck.Describe([ApiKey, Connection]));
        Assert.Equal(string.Empty, BundleRiskCheck.Describe([]));
    }

    [Fact]
    public void NullFindingsAreAProgrammerError()
    {
        Assert.Throws<ArgumentNullException>(() => BundleRiskCheck.Enforce(null!, ownerConfirmed: true, BundleRiskCheck.ExportMessage));
        Assert.Throws<ArgumentNullException>(() => BundleRiskCheck.Total(null!));
        Assert.Throws<ArgumentNullException>(() => BundleRiskCheck.Describe(null!));
    }
}
