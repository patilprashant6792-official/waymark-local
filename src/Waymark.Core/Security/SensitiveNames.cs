namespace Waymark.Core.Security;

/// <summary>Whether a setting's name says its value is a credential: DB_PASSWORD, aws_secret_access_key, //registry/:_authToken, client-key-data.</summary>
public static class SensitiveNames
{
    // Ignoring case and the separators - _ . and space.
    private static readonly string[] Contained =
    [
        "password", "passwd", "passphrase", "secret", "token", "apikey", "accesskey", "privatekey", "clientkey", "keydata", "authkey",
        "credential", "connectionstring", "sharedaccess", "signingkey", "masterkey", "encryptionkey", "accountkey",
    ];

    private static readonly string[] Endings = ["pwd", "pass", "pat"];

    private static readonly HashSet<string> Whole = new(StringComparer.Ordinal) { "auth", "key", "sig", "signature", "pat" };

    public static bool IsSensitive(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var folded = Fold(name);
        if (folded.Length == 0)
        {
            return false;
        }

        if (Whole.Contains(folded))
        {
            return true;
        }

        foreach (var word in Contained)
        {
            if (folded.Contains(word, StringComparison.Ordinal))
            {
                return true;
            }
        }

        foreach (var ending in Endings)
        {
            if (folded.EndsWith(ending, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string Fold(string name)
    {
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (c is '-' or '_' or '.' or ' ')
            {
                continue;
            }

            builder.Append(char.ToLowerInvariant(c));
        }

        return builder.ToString();
    }
}
