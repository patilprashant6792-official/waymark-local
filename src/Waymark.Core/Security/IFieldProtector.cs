namespace Waymark.Core.Security;

/// <summary>
/// Encrypts a value before it is stored, with the key ring of this computer's account (DPAPI on Windows, a master key in the login Keychain on
/// macOS), so a copied database or backup opens nothing elsewhere. Used for stored text that must be read back exactly (a terminal's command
/// and its approval, which may hold a secret Claude was given), where hiding it would break starting the command again.
/// </summary>
public interface IFieldProtector
{
    string Protect(string plaintext);

    /// <summary>Null when the value cannot be decrypted (the key ring changed or was deleted).</summary>
    string? Unprotect(string protectedText);
}
