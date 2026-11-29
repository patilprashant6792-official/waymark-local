using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Waymark.Core.Security;

namespace Waymark.Host.Edge;

/// <summary>Stored fields encrypted with ASP.NET Data Protection, like the ngrok authtoken; one purpose for all of them.</summary>
public sealed class DataProtectionFieldProtector(IDataProtectionProvider protection, ILogger<DataProtectionFieldProtector> logger) : IFieldProtector
{
    private const string Purpose = "Waymark.StoredFields.v1";

    private readonly IDataProtector _protector = protection.CreateProtector(Purpose);

    public string Protect(string plaintext) => _protector.Protect(plaintext);

    public string? Unprotect(string protectedText)
    {
        try
        {
            return _protector.Unprotect(protectedText);
        }
        catch (CryptographicException ex)
        {
            logger.LogWarning(ex, "A stored field cannot be decrypted (the key ring changed); it is treated as missing.");
            return null;
        }
    }
}
