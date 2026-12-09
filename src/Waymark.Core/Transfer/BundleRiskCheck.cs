using System.Globalization;
using Waymark.Core.Security;

namespace Waymark.Core.Transfer;

/// <summary>
/// Thrown when a bundle's text looks like it holds a secret or a redaction marker and the owner has not yet agreed to go on.
/// It carries the kinds and counts the check found, never a value, so the admin UI can ask and the audit can record what was accepted.
/// </summary>
public sealed class BundleSecretsFoundException(IReadOnlyList<RedactionFinding> findings, string message) : Exception(message)
{
    /// <summary>What the check found: kinds and counts only.</summary>
    public IReadOnlyList<RedactionFinding> Findings { get; } = findings;

    /// <summary>The findings in one line for the confirmation, e.g. "connection-secret ×2, generic-api-key ×1".</summary>
    public string Summary => BundleRiskCheck.Describe(Findings);
}

/// <summary>
/// The decision behind exporting or reading a bundle whose text looks like it holds a secret. Bundles move only through the admin UI (no MCP tool reaches them),
/// so the owner may go on after confirming; without that the check refuses, as before. The decision is pure so it can be tested without the stores.
/// </summary>
public static class BundleRiskCheck
{
    /// <summary>Message of the export refusal, shown when the owner has not confirmed yet.</summary>
    public const string ExportMessage = "Some text in this export looks like it holds a secret or a redaction marker. The file can still be saved after you confirm; it will hold that text as it is.";

    /// <summary>Message of the import refusal, shown when the owner has not confirmed yet.</summary>
    public const string ImportMessage = "The file looks like it holds a secret or a redaction marker. It can still be read after you confirm.";

    /// <summary>
    /// Throws <see cref="BundleSecretsFoundException"/> when there are findings and the owner has not confirmed.
    /// Returns the text to add to the audit entry: empty when nothing was found, otherwise what the owner accepted (kinds and counts).
    /// </summary>
    public static string Enforce(IReadOnlyList<RedactionFinding> findings, bool ownerConfirmed, string refusal)
    {
        ArgumentNullException.ThrowIfNull(findings);
        if (Total(findings) == 0)
        {
            return string.Empty;
        }

        if (!ownerConfirmed)
        {
            throw new BundleSecretsFoundException(findings, refusal);
        }

        return string.Create(CultureInfo.InvariantCulture, $"; the owner confirmed {Total(findings)} possible secret(s): {Describe(findings)}");
    }

    /// <summary>How many findings there are in all.</summary>
    public static int Total(IReadOnlyList<RedactionFinding> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        return findings.Where(finding => finding.Count > 0).Sum(finding => finding.Count);
    }

    /// <summary>The findings as "kind ×count" in the order found, without values.</summary>
    public static string Describe(IReadOnlyList<RedactionFinding> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        return string.Join(", ", findings
            .Where(finding => finding.Count > 0)
            .Select(finding => string.Create(CultureInfo.InvariantCulture, $"{finding.Kind} ×{finding.Count}")));
    }
}
