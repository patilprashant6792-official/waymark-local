namespace Waymark.Core.Security;

/// <summary>
/// The record of secrets Waymark found in output that was about to go to Claude, as it was kept before tool calls carried it themselves: audit rows (category Config)
/// with this action, the tool in the target and the kinds and counts in the arguments, never a value. Tool calls now keep this on their own row
/// (RedactedCount, RedactedKinds); these rows are only read, until they age out of the audit period.
/// </summary>
public static class ExposureLedger
{
    public const string Action = "exposure.redacted";
}
